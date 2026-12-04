using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;

namespace StellarDrive.ServerThreadIntegration
{
    /// <summary>
    /// Conservative, main-thread network lookup caches.
    /// Dynamic simulation values are deliberately not cached.
    /// </summary>
    internal static class NetworkCache
    {
        private const string HarmonyOwner = "StellarDrive.ServerThreadIntegration";
        private const int MaxEntriesPerTracker = 65536;

        private static readonly BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static object _harmony;
        private static Type _harmonyType;
        private static Type _harmonyMethodType;
        private static MethodInfo _getHarmonyPatchInfo;
        private static int _dynamicTypeSequence;
        // Harmony does not accept DynamicMethod instances as patch references.
        // It accepts a static MethodInfo factory (MethodBase -> MethodInfo),
        // which can return the generated method for the corresponding target.
        private static readonly object DynamicPatchGate = new object();
        private static readonly Dictionary<MethodBase, MethodInfo> DynamicPrefixMethods = new Dictionary<MethodBase, MethodInfo>();
        private static readonly Dictionary<MethodBase, MethodInfo> DynamicPostfixMethods = new Dictionary<MethodBase, MethodInfo>();

        private static readonly ConditionalWeakTable<object, SocketLookupCache> SocketLookups = new ConditionalWeakTable<object, SocketLookupCache>();
        private static readonly ConditionalWeakTable<object, CableAdjacencyCache> CableAdjacency = new ConditionalWeakTable<object, CableAdjacencyCache>();
        private static readonly ConditionalWeakTable<object, FluidCapacityEntry> FluidCapacities = new ConditionalWeakTable<object, FluidCapacityEntry>();

        private static FieldInfo _entityPartSocketEntityId;
        private static FieldInfo _entityPartSocketPartSocket;
        private static FieldInfo _partSocketPartId;
        private static FieldInfo _partSocketSocketId;
        private static FieldInfo _partContextShipId;
        private static FieldInfo _partContextPartId;
        private static FieldInfo _connectionsCableIds;
        private static Func<object, object> _connectionsCableIdsGetter;
        private static FieldInfo _shipStateStatefulParts;
        private static FieldInfo _statefulPartState;
        private static PropertyInfo _fluidCapacityProperty;
        private static Type _fluidContainerStateInterface;
        private static Action<string> _logger;
        private static Type _fluidTrackerType;
        private static Type _powerTrackerType;
        private static int _serverThreadId;

        [ThreadStatic]
        private static bool _cableAdjacencyCacheHit;
        [ThreadStatic]
        private static bool _socketGroupCacheHit;

        private static long _fluidNetworkGeneration = 1;
        private static long _powerNetworkGeneration = 1;
        private static long _cableNetworkGeneration = 1;
        private static long _fluidCapacityGeneration = 1;
        private static long _socketLookupHits;
        private static long _socketLookupAttempts;
        private static long _socketLookupMisses;
        private static long _socketLookupStores;
        private static long _socketLookupOffThread;
        private static long _cableAdjacencyHits;
        private static long _fluidCapacityHits;
        private static long _invalidations;
        private static bool _installed;

        private sealed class SocketLookupCache
        {
            internal readonly Dictionary<SocketCacheKey, SocketLookupEntry> Entries = new Dictionary<SocketCacheKey, SocketLookupEntry>();
            internal long Generation;
        }

        private sealed class SocketLookupEntry
        {
            internal readonly long Generation;
            internal readonly object State;
            internal readonly bool Found;

            internal SocketLookupEntry(long generation, object state, bool found)
            {
                Generation = generation;
                State = state;
                Found = found;
            }
        }

        // Use full-width component keys instead of bit-packing IDs into arbitrary
        // 8/16/24-bit slices. This prevents collisions when a game update expands IDs.
        private struct SocketCacheKey : IEquatable<SocketCacheKey>
        {
            internal readonly long EntityId;
            internal readonly long PartId;
            internal readonly long SocketId;

            internal SocketCacheKey(long entityId, long partId, long socketId)
            {
                EntityId = entityId;
                PartId = partId;
                SocketId = socketId;
            }

            public bool Equals(SocketCacheKey other)
            {
                return EntityId == other.EntityId && PartId == other.PartId && SocketId == other.SocketId;
            }

            public override bool Equals(object obj)
            {
                return obj is SocketCacheKey && Equals((SocketCacheKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)(EntityId ^ (EntityId >> 32));
                    hash = (hash * 397) ^ (int)(PartId ^ (PartId >> 32));
                    return (hash * 397) ^ (int)(SocketId ^ (SocketId >> 32));
                }
            }
        }

        private struct PartContextCacheKey : IEquatable<PartContextCacheKey>
        {
            internal readonly long ShipId;
            internal readonly long PartId;

            internal PartContextCacheKey(long shipId, long partId)
            {
                ShipId = shipId;
                PartId = partId;
            }

            public bool Equals(PartContextCacheKey other)
            {
                return ShipId == other.ShipId && PartId == other.PartId;
            }

            public override bool Equals(object obj)
            {
                return obj is PartContextCacheKey && Equals((PartContextCacheKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((int)(ShipId ^ (ShipId >> 32)) * 397) ^ (int)(PartId ^ (PartId >> 32));
                }
            }
        }

        private sealed class CableAdjacencyCache
        {
            internal readonly Dictionary<PartContextCacheKey, CableAdjacencyEntry> Entries = new Dictionary<PartContextCacheKey, CableAdjacencyEntry>();
            internal long Generation;
        }

        private sealed class CableAdjacencyEntry
        {
            internal readonly long Generation;
            internal readonly uint[] CableIds;

            internal CableAdjacencyEntry(long generation, uint[] cableIds)
            {
                Generation = generation;
                CableIds = cableIds;
            }
        }

        private sealed class FluidCapacityEntry
        {
            internal readonly long Generation;
            internal readonly float Capacity;

            internal FluidCapacityEntry(long generation, float capacity)
            {
                Generation = generation;
                Capacity = capacity;
            }
        }

        internal static void BindServerThread()
        {
            Interlocked.CompareExchange(ref _serverThreadId, Thread.CurrentThread.ManagedThreadId, 0);
        }

        private static bool IsServerThread()
        {
            return Volatile.Read(ref _serverThreadId) == Thread.CurrentThread.ManagedThreadId;
        }

        private static long GetSocketGeneration(object tracker)
        {
            Type type = tracker == null ? null : tracker.GetType();
            if (type == _fluidTrackerType)
                return Interlocked.Read(ref _fluidNetworkGeneration);
            if (type == _powerTrackerType)
                return Interlocked.Read(ref _powerNetworkGeneration);
            return 0;
        }

        internal static void Install(Assembly shipsAssembly, object harmony, Type harmonyType, Type harmonyMethodType, MethodInfo getHarmonyPatchInfo, Action<string> logger)
        {
            if (_installed || shipsAssembly == null || harmony == null || harmonyType == null || harmonyMethodType == null)
                return;

            _harmony = harmony;
            _harmonyType = harmonyType;
            _harmonyMethodType = harmonyMethodType;
            _getHarmonyPatchInfo = getHarmonyPatchInfo;
            _logger = logger;

            try
            {
                Type interfaceAssemblyType = FindLoadedType("Ships.Interface.Model.Parts.Common.EntityPartSocket");
                Type partContextType = FindLoadedType("Ships.Interface.Model.Parts.PartContext");
                Type partSocketType = FindLoadedType("Ships.Interface.Model.Parts.PartSocket");
                Type shipStateType = FindLoadedType("Ships.Interface.Model.ShipState");
                Type statefulPartType = FindLoadedType("Ships.Interface.Model.Parts.StatefulPart");
                Type fluidContainerStateType = FindLoadedType("Ships.Interface.Model.Parts.StateTypes.IStatefulPartWithFluidContainer");
                Type connectionsTrackerType = shipsAssembly.GetType("Ships.Cables.ConnectionsTracker", false, false);
                Type connectionGroupMapType = shipsAssembly.GetType("Ships.Cables.ConnectionGroupMap", false, false);
                Type fluidTrackerType = shipsAssembly.GetType("Ships.Cables.Fluids.FluidsServerTracker", false, false);
                Type powerTrackerType = shipsAssembly.GetType("Ships.Cables.Power.PowerServerTracker", false, false);
                _fluidTrackerType = fluidTrackerType;
                _powerTrackerType = powerTrackerType;
                Type fluidGroupStateType = shipsAssembly.GetType("Ships.Cables.Fluids.FluidGroupServerState", false, false);
                Type partFluidContainerType = shipsAssembly.GetType("PartFluidContainer", false, false);
                Type connectionsServerTrackerType = shipsAssembly.GetType("Ships.Cables.ConnectionsServerTracker", false, false);
                Type cablesServerTrackerType = shipsAssembly.GetType("Ships.Cables.CablesServerTracker", false, false);

                ResolveKeyFields(interfaceAssemblyType, partContextType, partSocketType);
                _shipStateStatefulParts = FindField(shipStateType, "_statefulParts");
                _statefulPartState = FindField(statefulPartType, "State");
                _fluidContainerStateInterface = fluidContainerStateType;
                _fluidCapacityProperty = FindProperty(fluidContainerStateType, "FluidCapacity");
                if (connectionsTrackerType != null)
                {
                    _connectionsCableIds = FindField(connectionsTrackerType, "_cableIds");
                    _connectionsCableIdsGetter = CreateObjectFieldGetter(connectionsTrackerType, _connectionsCableIds);
                }

                bool requiredInvalidatorsFound;
                List<MethodBase> invalidators = BuildInvalidationTargets(connectionGroupMapType, connectionsTrackerType,
                    fluidTrackerType, powerTrackerType, connectionsServerTrackerType, cablesServerTrackerType, out requiredInvalidatorsFound);
                bool socketKeyFieldsReady = _entityPartSocketEntityId != null && _entityPartSocketPartSocket != null &&
                    _partSocketPartId != null && _partSocketSocketId != null;
                bool cableKeyFieldsReady = _partContextShipId != null && _partContextPartId != null;
                bool invalidationSafe = requiredInvalidatorsFound && socketKeyFieldsReady && cableKeyFieldsReady;

                if (invalidationSafe)
                {
                    for (int i = 0; i < invalidators.Count; i++)
                    {
                        if (HasForeignHarmonyPatches(invalidators[i]))
                        {
                            invalidationSafe = false;
                            Log("Network lookup caches disabled: a third-party Harmony patch is present on a topology invalidation hook (" + invalidators[i].DeclaringType.FullName + "." + invalidators[i].Name + ").");
                            break;
                        }
                    }
                }

                bool invalidatorsInstalled = false;
                if (invalidationSafe)
                {
                    MethodInfo invalidation = typeof(NetworkCache).GetMethod("InvalidateNetworkTopology", StaticFlags);
                    invalidatorsInstalled = invalidation != null;
                    for (int i = 0; invalidatorsInstalled && i < invalidators.Count; i++)
                    {
                        try
                        {
                            invalidatorsInstalled = ApplyPatch(invalidators[i], invalidation, invalidation);
                        }
                        catch
                        {
                            invalidatorsInstalled = false;
                        }
                    }
                }

                if (invalidationSafe && invalidatorsInstalled)
                {
                    InstallGroupLookupCache(fluidTrackerType, "fluid");
                    InstallGroupLookupCache(powerTrackerType, "power");
                    InstallCableAdjacencyCache(connectionsTrackerType);
                }
                else
                {
                    Log("Network topology lookup caches were not enabled because all mutation/invalidation paths could not be guarded safely.");
                }

                InstallFluidCapacityCache(fluidGroupStateType, partFluidContainerType, shipStateType);
                _installed = true;

                Log("Network cache installation complete. Fluid/power socket lookups=" +
                    (_groupLookupHooks > 0 ? "enabled" : "disabled") + ", connected-cable lookup=" +
                    (_cableAdjacencyHook ? "enabled" : "disabled") + ", part fluid-capacity cache=" +
                    (_fluidCapacityHook ? "enabled" : "disabled") + ". Dynamic fluid and power simulation values remain live.");
            }
            catch (Exception ex)
            {
                Log("Network cache installation failed safely; vanilla fluid and power simulation remains active. " + ex.GetBaseException().Message);
                _installed = true;
            }
        }

        private static int _groupLookupHooks;
        private static bool _cableAdjacencyHook;
        private static bool _fluidCapacityHook;

        private static void ResolveKeyFields(Type entityPartSocketType, Type partContextType, Type partSocketType)
        {
            if (entityPartSocketType != null)
            {
                _entityPartSocketEntityId = FindField(entityPartSocketType, "EntityId");
                _entityPartSocketPartSocket = FindField(entityPartSocketType, "Socket");
            }
            if (partSocketType != null)
            {
                _partSocketPartId = FindField(partSocketType, "PartId");
                _partSocketSocketId = FindField(partSocketType, "SocketId");
            }
            if (partContextType != null)
            {
                _partContextShipId = FindField(partContextType, "ShipId");
                _partContextPartId = FindField(partContextType, "PartId");
            }
        }

        private static List<MethodBase> BuildInvalidationTargets(Type groupMapType, Type connectionsTrackerType,
            Type fluidTrackerType, Type powerTrackerType, Type connectionsServerTrackerType, Type cablesServerTrackerType,
            out bool requiredTargetsFound)
        {
            List<MethodBase> targets = new List<MethodBase>();
            requiredTargetsFound = true;
            AddRequiredTarget(targets, groupMapType, "OnConnectionCreate", 1, ref requiredTargetsFound);
            AddRequiredTarget(targets, groupMapType, "OnConnectionUpdate", 2, ref requiredTargetsFound);
            AddRequiredTarget(targets, groupMapType, "OnConnectionDelete", 1, ref requiredTargetsFound);
            AddRequiredTarget(targets, groupMapType, "AddConnection", 1, ref requiredTargetsFound);
            AddRequiredTarget(targets, groupMapType, "DeleteConnection", 1, ref requiredTargetsFound);
            AddRequiredTarget(targets, groupMapType, "ProcessGroupSplit", 1, ref requiredTargetsFound);

            AddRequiredTarget(targets, connectionsTrackerType, "Setup", 1, ref requiredTargetsFound);
            AddRequiredTarget(targets, connectionsTrackerType, "OnShipStatefulPartAdded", 2, ref requiredTargetsFound);
            AddRequiredTarget(targets, connectionsTrackerType, "OnShipStatefulPartRemoved", 2, ref requiredTargetsFound);

            AddRequiredTarget(targets, fluidTrackerType, "MarkCableGroupToUpdate", 1, ref requiredTargetsFound);
            AddRequiredTarget(targets, powerTrackerType, "MarkCableGroupToUpdate", 1, ref requiredTargetsFound);
            AddRequiredTarget(targets, connectionsServerTrackerType, "OnAfterEnable", 0, ref requiredTargetsFound);
            AddRequiredTarget(targets, connectionsServerTrackerType, "OnAfterDisable", 0, ref requiredTargetsFound);

            // Cable lifecycle methods are additional safety nets, not the sole invalidation route.
            AddTargetOptional(targets, cablesServerTrackerType, "AddCable", 1);
            AddTargetOptional(targets, cablesServerTrackerType, "DeleteCable", 1);
            AddTargetOptional(targets, cablesServerTrackerType, "LoadCable", 2);
            return targets;
        }

        private static void AddRequiredTarget(List<MethodBase> targets, Type type, string name, int parameterCount, ref bool allFound)
        {
            MethodInfo method = FindMethod(type, name, parameterCount);
            if (method == null)
            {
                allFound = false;
                Log("Required topology invalidator was not found: " + (type == null ? "<missing type>" : type.FullName) + "." + name + ".");
            }
            else
                targets.Add(method);
        }

        private static void AddTargetOptional(List<MethodBase> targets, Type type, string name, int parameterCount)
        {
            MethodInfo method = FindMethod(type, name, parameterCount);
            if (method != null)
                targets.Add(method);
        }

        private static void InstallGroupLookupCache(Type trackerType, string kind)
        {
            if (trackerType == null)
                return;

            MethodInfo target = FindMethod(trackerType, "TryGetGroupFromSocket", 2);
            if (target == null || target.IsStatic || target.ReturnType != typeof(bool) || HasForeignHarmonyPatches(target))
            {
                Log(kind + " group lookup cache disabled: lookup method is missing, has an unexpected signature, or is patched by another mod.");
                return;
            }

            MethodInfo prefix = CreateTypedSocketGroupLookupPrefix(target);
            MethodInfo postfix = CreateTypedSocketGroupLookupPostfix(target);
            try
            {
                if (prefix != null && postfix != null && ApplyPatch(target, prefix, postfix))
                {
                    _groupLookupHooks++;
                    Log("Cached " + kind + " network group lookups by socket without Harmony __args arrays; topology mutations invalidate the cache.");
                }
            }
            catch (Exception ex)
            {
                Log(kind + " group lookup cache was not installed: " + ex.GetBaseException().Message);
            }
        }

        private static MethodInfo CreateTypedSocketGroupLookupPrefix(MethodInfo target)
        {
            try
            {
                ParameterInfo[] targetParameters = target.GetParameters();
                if (targetParameters.Length != 2 || !targetParameters[1].ParameterType.IsByRef ||
                    targetParameters[0].ParameterType.IsByRef || targetParameters[0].ParameterType.IsPointer)
                    return null;

                Type socketType = targetParameters[0].ParameterType;
                Type groupType = targetParameters[1].ParameterType.GetElementType();
                if (groupType == null || groupType.IsByRef || groupType.IsPointer || groupType.ContainsGenericParameters ||
                    _entityPartSocketEntityId == null || _entityPartSocketPartSocket == null ||
                    _partSocketPartId == null || _partSocketSocketId == null ||
                    !CanReadInstanceField(socketType, _entityPartSocketEntityId) ||
                    !CanReadInstanceField(socketType, _entityPartSocketPartSocket) ||
                    !CanReadInstanceField(_entityPartSocketPartSocket.FieldType, _partSocketPartId) ||
                    !CanReadInstanceField(_entityPartSocketPartSocket.FieldType, _partSocketSocketId) ||
                    !IsIntegralIdentifierField(_entityPartSocketEntityId) ||
                    !IsIntegralIdentifierField(_partSocketPartId) ||
                    !IsIntegralIdentifierField(_partSocketSocketId))
                    return null;

                int sequence = Interlocked.Increment(ref _dynamicTypeSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_SocketGroupPrefix_" + sequence, typeof(bool),
                    new[] { typeof(object), socketType, groupType.MakeByRefType(), typeof(bool).MakeByRefType() },
                    typeof(NetworkCache), true);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__0");
                method.DefineParameter(3, ParameterAttributes.None, "__1");
                method.DefineParameter(4, ParameterAttributes.None, "__result");

                MethodInfo bridge = typeof(NetworkCacheBridge).GetMethod("TryGetCachedSocketGroupLookupByKey", BindingFlags.Public | BindingFlags.Static);
                if (bridge == null)
                    return null;

                ILGenerator il = method.GetILGenerator();
                LocalBuilder entityId = il.DeclareLocal(typeof(long));
                LocalBuilder partId = il.DeclareLocal(typeof(long));
                LocalBuilder socketId = il.DeclareLocal(typeof(long));
                LocalBuilder state = il.DeclareLocal(typeof(object));
                LocalBuilder found = il.DeclareLocal(typeof(bool));
                Label runOriginal = il.DefineLabel();

                // A previous call may have thrown before its postfix ran. Reset the
                // per-thread hit flag before key generation so it cannot leak forward.
                MethodInfo resetHit = typeof(NetworkCache).GetMethod("SetSocketGroupCacheHit", StaticFlags);
                if (resetHit == null)
                    return null;
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, resetHit);
                EmitSocketKeyComponents(il, 1, socketType, entityId, partId, socketId, runOriginal);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, entityId);
                il.Emit(OpCodes.Ldloc, partId);
                il.Emit(OpCodes.Ldloc, socketId);
                il.Emit(OpCodes.Ldloca_S, state);
                il.Emit(OpCodes.Ldloca_S, found);
                il.Emit(OpCodes.Call, bridge);
                il.Emit(OpCodes.Brfalse, runOriginal);

                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, state);
                if (groupType.IsValueType)
                {
                    il.Emit(OpCodes.Unbox_Any, groupType);
                    il.Emit(OpCodes.Stobj, groupType);
                }
                else
                {
                    il.Emit(OpCodes.Castclass, groupType);
                    il.Emit(OpCodes.Stind_Ref);
                }
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldloc, found);
                il.Emit(OpCodes.Stind_I1);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(runOriginal);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                return method;
            }
            catch (Exception ex)
            {
                Log("Could not generate a typed socket-group prefix: " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static MethodInfo CreateTypedSocketGroupLookupPostfix(MethodInfo target)
        {
            try
            {
                ParameterInfo[] targetParameters = target.GetParameters();
                if (targetParameters.Length != 2 || !targetParameters[1].ParameterType.IsByRef)
                    return null;

                Type socketType = targetParameters[0].ParameterType;
                Type groupType = targetParameters[1].ParameterType.GetElementType();
                if (groupType == null || socketType.IsByRef || socketType.IsPointer ||
                    _entityPartSocketEntityId == null || _entityPartSocketPartSocket == null ||
                    _partSocketPartId == null || _partSocketSocketId == null ||
                    !CanReadInstanceField(socketType, _entityPartSocketEntityId) ||
                    !CanReadInstanceField(socketType, _entityPartSocketPartSocket) ||
                    !CanReadInstanceField(_entityPartSocketPartSocket.FieldType, _partSocketPartId) ||
                    !CanReadInstanceField(_entityPartSocketPartSocket.FieldType, _partSocketSocketId) ||
                    !IsIntegralIdentifierField(_entityPartSocketEntityId) ||
                    !IsIntegralIdentifierField(_partSocketPartId) ||
                    !IsIntegralIdentifierField(_partSocketSocketId))
                    return null;

                int sequence = Interlocked.Increment(ref _dynamicTypeSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_SocketGroupPostfix_" + sequence, typeof(void),
                    new[] { typeof(object), socketType, groupType.MakeByRefType(), typeof(bool) }, typeof(NetworkCache), true);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__0");
                method.DefineParameter(3, ParameterAttributes.None, "__1");
                method.DefineParameter(4, ParameterAttributes.None, "__result");

                MethodInfo bridge = typeof(NetworkCacheBridge).GetMethod("StoreSocketGroupLookupByKey", BindingFlags.Public | BindingFlags.Static);
                if (bridge == null)
                    return null;

                ILGenerator il = method.GetILGenerator();
                LocalBuilder entityId = il.DeclareLocal(typeof(long));
                LocalBuilder partId = il.DeclareLocal(typeof(long));
                LocalBuilder socketId = il.DeclareLocal(typeof(long));
                Label noSocketKey = il.DefineLabel();
                EmitSocketKeyComponents(il, 1, socketType, entityId, partId, socketId, noSocketKey);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, entityId);
                il.Emit(OpCodes.Ldloc, partId);
                il.Emit(OpCodes.Ldloc, socketId);
                il.Emit(OpCodes.Ldarg_2);
                if (groupType.IsValueType)
                {
                    il.Emit(OpCodes.Ldobj, groupType);
                    il.Emit(OpCodes.Box, groupType);
                }
                else
                    il.Emit(OpCodes.Ldind_Ref);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Call, bridge);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(noSocketKey);
                il.Emit(OpCodes.Ret);
                return method;
            }
            catch (Exception ex)
            {
                Log("Could not generate a typed socket-group postfix: " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static void EmitSocketKeyComponents(ILGenerator il, int argumentIndex, Type socketType,
            LocalBuilder entityId, LocalBuilder partId, LocalBuilder socketId, Label failure)
        {
            EmitLoadSocketArgument(il, argumentIndex, socketType, failure);
            il.Emit(OpCodes.Ldfld, _entityPartSocketEntityId);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stloc, entityId);

            LocalBuilder partSocketReference = null;
            if (_entityPartSocketPartSocket.FieldType.IsValueType)
            {
                EmitLoadSocketArgument(il, argumentIndex, socketType, failure);
                il.Emit(OpCodes.Ldflda, _entityPartSocketPartSocket);
            }
            else
            {
                partSocketReference = il.DeclareLocal(_entityPartSocketPartSocket.FieldType);
                EmitLoadSocketArgument(il, argumentIndex, socketType, failure);
                il.Emit(OpCodes.Ldfld, _entityPartSocketPartSocket);
                il.Emit(OpCodes.Stloc, partSocketReference);
                il.Emit(OpCodes.Ldloc, partSocketReference);
                il.Emit(OpCodes.Brfalse, failure);
                il.Emit(OpCodes.Ldloc, partSocketReference);
            }
            il.Emit(OpCodes.Ldfld, _partSocketPartId);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stloc, partId);

            if (_entityPartSocketPartSocket.FieldType.IsValueType)
            {
                EmitLoadSocketArgument(il, argumentIndex, socketType, failure);
                il.Emit(OpCodes.Ldflda, _entityPartSocketPartSocket);
            }
            else
                il.Emit(OpCodes.Ldloc, partSocketReference);
            il.Emit(OpCodes.Ldfld, _partSocketSocketId);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stloc, socketId);
        }

        private static void EmitLoadSocketArgument(ILGenerator il, int argumentIndex, Type socketType, Label failure)
        {
            if (socketType.IsValueType)
                il.Emit(OpCodes.Ldarga, (short)argumentIndex);
            else
            {
                il.Emit(OpCodes.Ldarg, argumentIndex);
                il.Emit(OpCodes.Brfalse, failure);
                il.Emit(OpCodes.Ldarg, argumentIndex);
            }
        }

        private static void InstallCableAdjacencyCache(Type connectionsTrackerType)
        {
            // The game's GetConnectedCableIds path returns a tracker-owned mutable list.
            // Replaying cached IDs by clearing/refilling that shared list can invalidate
            // an enumerator held by the game or another mod (especially during joins and
            // topology changes). Without a vendor-provided immutable result contract,
            // keep this lookup on the original game implementation.
            Log("Connected-cable adjacency cache disabled: it would mutate a game-owned shared result list and could invalidate active enumerators. Original lookup remains untouched.");
        }

        private static void InstallFluidCapacityCache(Type fluidGroupStateType, Type partFluidContainerType, Type shipStateType)
        {
            if (fluidGroupStateType == null || partFluidContainerType == null || shipStateType == null)
                return;

            MethodInfo rebuild = FindMethod(fluidGroupStateType, "RebuildFluidContainersState", 1);
            MethodInfo getter = FindMethod(partFluidContainerType, "get_MaxFluid", 0);
            MethodInfo setPartState = FindMethod(shipStateType, "SetPartState", 2);
            if (rebuild == null || rebuild.IsStatic || getter == null || getter.IsStatic || setPartState == null || setPartState.IsStatic ||
                _shipStateStatefulParts == null || _statefulPartState == null ||
                _fluidContainerStateInterface == null || _fluidCapacityProperty == null ||
                _fluidCapacityProperty.PropertyType != typeof(float) || getter.ReturnType != typeof(float) ||
                HasForeignHarmonyPatches(rebuild) || HasForeignHarmonyPatches(getter) || HasForeignHarmonyPatches(setPartState))
            {
                Log("Part fluid-capacity cache disabled: a required state/rebuild/getter hook is missing or patched by another mod.");
                return;
            }

            MethodInfo init = FindMethod(partFluidContainerType, "Init", 0);
            if (init == null || init.IsStatic || HasForeignHarmonyPatches(init))
            {
                Log("Part fluid-capacity cache disabled: PartFluidContainer.Init is missing or patched by another mod.");
                return;
            }

            MethodInfo invalidate = typeof(NetworkCache).GetMethod("InvalidateFluidCapacityPostfix", StaticFlags);
            MethodInfo invalidateInstance = typeof(NetworkCache).GetMethod("InvalidateFluidCapacityInstancePostfix", StaticFlags);
            MethodInfo stateChangePrefix = typeof(NetworkCache).GetMethod("ShipPartStateChangePrefix", StaticFlags);
            MethodInfo prefix = typeof(NetworkCache).GetMethod("PartFluidCapacityCachePrefix", StaticFlags);
            MethodInfo postfix = typeof(NetworkCache).GetMethod("PartFluidCapacityPostfix", StaticFlags);
            try
            {
                if (invalidate != null && invalidateInstance != null && stateChangePrefix != null && prefix != null && postfix != null &&
                    ApplyPatch(setPartState, stateChangePrefix, null) && ApplyPatch(rebuild, invalidate, invalidate) &&
                    ApplyPatch(init, invalidateInstance, invalidateInstance) && ApplyPatch(getter, prefix, postfix))
                {
                    _fluidCapacityHook = true;
                    Log("Cached PartFluidContainer.MaxFluid values. Capacity changes are invalidated before ShipState.SetPartState; group rebuild and container Init invalidate both before and after their work. Fluid quantities remain uncached.");
                }
            }
            catch (Exception ex)
            {
                Log("Part fluid-capacity cache was not installed: " + ex.GetBaseException().Message);
            }
        }

        private static MethodInfo CreateTypedCableAdjacencyPrefix(MethodInfo target)
        {
            try
            {
                Type resultType = target.ReturnType;
                ParameterInfo[] targetParameters = target.GetParameters();
                if (resultType.IsByRef || resultType.IsPointer || resultType.IsValueType || resultType.ContainsGenericParameters ||
                    targetParameters.Length != 1 || targetParameters[0].ParameterType.IsByRef ||
                    targetParameters[0].ParameterType.IsPointer || targetParameters[0].ParameterType.ContainsGenericParameters)
                    return null;

                Type contextType = targetParameters[0].ParameterType;
                int sequence = Interlocked.Increment(ref _dynamicTypeSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_CableAdjacencyPrefix_" + sequence, typeof(bool),
                    new[] { typeof(object), contextType, resultType.MakeByRefType() }, typeof(NetworkCache), true);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__0");
                method.DefineParameter(3, ParameterAttributes.None, "__result");

                MethodInfo bridge = typeof(NetworkCacheBridge).GetMethod("TryGetCachedConnectedCableIdsByKey", BindingFlags.Public | BindingFlags.Static);
                MethodInfo resetHit = typeof(NetworkCache).GetMethod("SetCableAdjacencyCacheHit", StaticFlags);
                if (bridge == null || resetHit == null || _partContextShipId == null || _partContextPartId == null ||
                    !CanReadInstanceField(contextType, _partContextShipId) || !CanReadInstanceField(contextType, _partContextPartId) ||
                    !IsIntegralIdentifierField(_partContextShipId) || !IsIntegralIdentifierField(_partContextPartId))
                    return null;

                ILGenerator il = method.GetILGenerator();
                LocalBuilder shipId = il.DeclareLocal(typeof(long));
                LocalBuilder partId = il.DeclareLocal(typeof(long));
                LocalBuilder result = il.DeclareLocal(typeof(object));
                Label runOriginal = il.DefineLabel();
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, resetHit);
                EmitPartContextKeyComponents(il, 1, contextType, shipId, partId, runOriginal);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, shipId);
                il.Emit(OpCodes.Ldloc, partId);
                il.Emit(OpCodes.Ldloca_S, result);
                il.Emit(OpCodes.Call, bridge);
                il.Emit(OpCodes.Brfalse, runOriginal);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, result);
                il.Emit(OpCodes.Castclass, resultType);
                il.Emit(OpCodes.Stind_Ref);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(runOriginal);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                return method;
            }
            catch (Exception ex)
            {
                Log("Could not generate the connected-cable cache prefix: " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static MethodInfo CreateTypedCableAdjacencyPostfix(MethodInfo target)
        {
            try
            {
                ParameterInfo[] targetParameters = target.GetParameters();
                Type resultType = target.ReturnType;
                if (targetParameters.Length != 1 || targetParameters[0].ParameterType.IsByRef ||
                    targetParameters[0].ParameterType.IsPointer || targetParameters[0].ParameterType.ContainsGenericParameters ||
                    resultType == typeof(void) || resultType.IsByRef || resultType.IsPointer ||
                    resultType.IsValueType || resultType.ContainsGenericParameters)
                    return null;

                Type contextType = targetParameters[0].ParameterType;
                int sequence = Interlocked.Increment(ref _dynamicTypeSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_CableAdjacencyPostfix_" + sequence, typeof(void),
                    new[] { typeof(object), contextType, resultType }, typeof(NetworkCache), true);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__0");
                method.DefineParameter(3, ParameterAttributes.None, "__result");

                MethodInfo bridge = typeof(NetworkCacheBridge).GetMethod("StoreConnectedCableIdsByKey", BindingFlags.Public | BindingFlags.Static);
                if (bridge == null || _partContextShipId == null || _partContextPartId == null ||
                    !CanReadInstanceField(contextType, _partContextShipId) || !CanReadInstanceField(contextType, _partContextPartId) ||
                    !IsIntegralIdentifierField(_partContextShipId) || !IsIntegralIdentifierField(_partContextPartId))
                    return null;

                ILGenerator il = method.GetILGenerator();
                LocalBuilder shipId = il.DeclareLocal(typeof(long));
                LocalBuilder partId = il.DeclareLocal(typeof(long));
                Label noContextKey = il.DefineLabel();
                EmitPartContextKeyComponents(il, 1, contextType, shipId, partId, noContextKey);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, shipId);
                il.Emit(OpCodes.Ldloc, partId);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Call, bridge);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(noContextKey);
                il.Emit(OpCodes.Ret);
                return method;
            }
            catch (Exception ex)
            {
                Log("Could not generate the connected-cable cache postfix: " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static bool IsIntegralIdentifierField(FieldInfo field)
        {
            if (field == null)
                return false;
            Type type = field.FieldType;
            if (type.IsEnum)
                type = Enum.GetUnderlyingType(type);
            TypeCode code = Type.GetTypeCode(type);
            return code == TypeCode.SByte || code == TypeCode.Byte ||
                code == TypeCode.Int16 || code == TypeCode.UInt16 ||
                code == TypeCode.Int32 || code == TypeCode.UInt32 ||
                code == TypeCode.Int64 || code == TypeCode.UInt64 || code == TypeCode.Char;
        }

        private static bool CanReadInstanceField(Type sourceType, FieldInfo field)
        {
            if (sourceType == null || field == null || field.IsStatic || field.DeclaringType == null)
                return false;
            if (sourceType.IsValueType)
                return sourceType == field.DeclaringType;
            return field.DeclaringType.IsAssignableFrom(sourceType);
        }

        private static void EmitPartContextKeyComponents(ILGenerator il, int argumentIndex, Type contextType,
            LocalBuilder shipId, LocalBuilder partId, Label failure)
        {
            if (contextType.IsValueType)
                il.Emit(OpCodes.Ldarga, (short)argumentIndex);
            else
            {
                il.Emit(OpCodes.Ldarg, argumentIndex);
                il.Emit(OpCodes.Brfalse, failure);
                il.Emit(OpCodes.Ldarg, argumentIndex);
            }

            il.Emit(OpCodes.Ldfld, _partContextShipId);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stloc, shipId);

            if (contextType.IsValueType)
                il.Emit(OpCodes.Ldarga, (short)argumentIndex);
            else
                il.Emit(OpCodes.Ldarg, argumentIndex);
            il.Emit(OpCodes.Ldfld, _partContextPartId);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stloc, partId);
        }

        internal static bool TryGetCachedConnectedCableIdsByKey(object tracker, long shipId, long partId, out object result)
        {
            _cableAdjacencyCacheHit = false;
            result = null;
            if (!IsServerThread() || tracker == null || _connectionsCableIds == null)
                return false;

            CableAdjacencyCache cache;
            if (!CableAdjacency.TryGetValue(tracker, out cache))
                return false;

            long generation = Interlocked.Read(ref _cableNetworkGeneration);
            CableAdjacencyEntry entry;
            PartContextCacheKey key = new PartContextCacheKey(shipId, partId);
            if (cache.Generation != generation || !cache.Entries.TryGetValue(key, out entry) || entry.Generation != generation)
                return false;

            object listObject = _connectionsCableIdsGetter(tracker);
            ICollection<uint> typedList = listObject as ICollection<uint>;
            if (typedList == null)
                return false;

            typedList.Clear();
            uint[] ids = entry.CableIds;
            for (int i = 0; i < ids.Length; i++)
                typedList.Add(ids[i]);
            result = listObject;
            _cableAdjacencyCacheHit = true;
            Interlocked.Increment(ref _cableAdjacencyHits);
            return true;
        }

        internal static void StoreConnectedCableIdsByKey(object tracker, long shipId, long partId, object result)
        {
            if (_cableAdjacencyCacheHit)
            {
                _cableAdjacencyCacheHit = false;
                return;
            }
            if (!IsServerThread() || tracker == null || result == null)
                return;

            ICollection<uint> typedResult = result as ICollection<uint>;
            if (typedResult == null)
                return;

            long generation = Interlocked.Read(ref _cableNetworkGeneration);
            CableAdjacencyCache cache = CableAdjacency.GetValue(tracker, CreateCableAdjacencyCache);
            if (cache.Generation != generation)
            {
                cache.Entries.Clear();
                cache.Generation = generation;
            }
            PartContextCacheKey key = new PartContextCacheKey(shipId, partId);
            if (cache.Entries.Count >= MaxEntriesPerTracker && !cache.Entries.ContainsKey(key))
                return;

            uint[] ids = new uint[typedResult.Count];
            typedResult.CopyTo(ids, 0);
            cache.Entries[key] = new CableAdjacencyEntry(generation, ids);
        }

        internal static void SetCableAdjacencyCacheHit(bool hit)
        {
            _cableAdjacencyCacheHit = hit;
        }

        private static bool PartFluidCapacityCachePrefix(object __instance, ref float __result, out bool __state)
        {
            __state = false;
            if (!IsServerThread() || __instance == null)
                return true;

            FluidCapacityEntry entry;
            long generation = Interlocked.Read(ref _fluidCapacityGeneration);
            if (FluidCapacities.TryGetValue(__instance, out entry) && entry.Generation == generation)
            {
                __result = entry.Capacity;
                Interlocked.Increment(ref _fluidCapacityHits);
                __state = true;
                return false;
            }
            return true;
        }

        private static void PartFluidCapacityPostfix(object __instance, float __result, bool __state)
        {
            if (__state || !IsServerThread() || __instance == null)
                return;

            long generation = Interlocked.Read(ref _fluidCapacityGeneration);
            try
            {
                FluidCapacities.Remove(__instance);
                FluidCapacities.Add(__instance, new FluidCapacityEntry(generation, __result));
            }
            catch { }
        }

        private static void InvalidateNetworkTopology(MethodBase __originalMethod)
        {
            Type declaringType = __originalMethod == null ? null : __originalMethod.DeclaringType;
            if (declaringType == _fluidTrackerType)
                Interlocked.Increment(ref _fluidNetworkGeneration);
            else if (declaringType == _powerTrackerType)
                Interlocked.Increment(ref _powerNetworkGeneration);
            else
            {
                // Shared connection graph mutations can affect both network types and
                // the connected-cable adjacency snapshot.
                Interlocked.Increment(ref _fluidNetworkGeneration);
                Interlocked.Increment(ref _powerNetworkGeneration);
                Interlocked.Increment(ref _cableNetworkGeneration);
            }
            Interlocked.Increment(ref _invalidations);
        }

        private static void InvalidateFluidCapacityPostfix()
        {
            Interlocked.Increment(ref _fluidCapacityGeneration);
        }

        private static void ShipPartStateChangePrefix(object __instance, object[] __args)
        {
            if (!IsServerThread())
            {
                InvalidateFluidCapacityPostfix();
                return;
            }
            try
            {
                if (__instance == null || __args == null || __args.Length < 2 || _shipStateStatefulParts == null ||
                    _statefulPartState == null || _fluidContainerStateInterface == null || _fluidCapacityProperty == null)
                {
                    InvalidateFluidCapacityPostfix();
                    return;
                }

                IDictionary parts = _shipStateStatefulParts.GetValue(__instance) as IDictionary;
                if (parts == null)
                {
                    InvalidateFluidCapacityPostfix();
                    return;
                }

                ushort partId = Convert.ToUInt16(__args[0]);
                object part = parts[partId];
                if (part == null)
                {
                    InvalidateFluidCapacityPostfix();
                    return;
                }

                object previousState = _statefulPartState.GetValue(part);
                object newState = __args[1];
                bool previousHasContainer = previousState != null && _fluidContainerStateInterface.IsInstanceOfType(previousState);
                bool newHasContainer = newState != null && _fluidContainerStateInterface.IsInstanceOfType(newState);

                if (!previousHasContainer && !newHasContainer)
                    return;
                if (!previousHasContainer || !newHasContainer)
                {
                    InvalidateFluidCapacityPostfix();
                    return;
                }

                float previousCapacity = Convert.ToSingle(_fluidCapacityProperty.GetValue(previousState, null));
                float newCapacity = Convert.ToSingle(_fluidCapacityProperty.GetValue(newState, null));
                if (previousCapacity != newCapacity)
                    InvalidateFluidCapacityPostfix();
            }
            catch
            {
                // Unknown state transitions must invalidate rather than risk returning stale capacity.
                InvalidateFluidCapacityPostfix();
            }
        }

        private static void InvalidateFluidCapacityInstancePostfix(object __instance)
        {
            if (__instance == null)
                return;
            if (IsServerThread())
                FluidCapacities.Remove(__instance);
            else
                InvalidateFluidCapacityPostfix();
        }

        internal static bool TryGetSocketGroupLookupByKey(object tracker, long entityId, long partId, long socketId,
            out object state, out bool found)
        {
            state = null;
            found = false;
            if (tracker == null)
                return false;
            if (!IsServerThread())
            {
                Interlocked.Increment(ref _socketLookupOffThread);
                return false;
            }

            long generation = GetSocketGeneration(tracker);
            if (generation == 0)
                return false;
            Interlocked.Increment(ref _socketLookupAttempts);

            SocketLookupCache cache;
            if (!SocketLookups.TryGetValue(tracker, out cache))
            {
                Interlocked.Increment(ref _socketLookupMisses);
                return false;
            }

            SocketCacheKey key = new SocketCacheKey(entityId, partId, socketId);
            SocketLookupEntry entry;
            if (cache.Generation != generation)
            {
                cache.Entries.Clear();
                cache.Generation = generation;
                Interlocked.Increment(ref _socketLookupMisses);
                return false;
            }
            if (!cache.Entries.TryGetValue(key, out entry) || entry.Generation != generation)
            {
                Interlocked.Increment(ref _socketLookupMisses);
                return false;
            }

            state = entry.State;
            found = entry.Found;
            Interlocked.Increment(ref _socketLookupHits);
            return true;
        }

        internal static void StoreSocketGroupLookupByKey(object tracker, long entityId, long partId, long socketId,
            object state, bool found)
        {
            if (tracker == null)
                return;
            if (!IsServerThread())
                return;

            long generation = GetSocketGeneration(tracker);
            if (generation == 0)
                return;

            SocketLookupCache cache = SocketLookups.GetValue(tracker, CreateSocketLookupCache);
            if (cache.Generation != generation)
            {
                cache.Entries.Clear();
                cache.Generation = generation;
            }

            SocketCacheKey key = new SocketCacheKey(entityId, partId, socketId);
            if (cache.Entries.Count >= MaxEntriesPerTracker && !cache.Entries.ContainsKey(key))
                return;
            cache.Entries[key] = new SocketLookupEntry(generation, state, found);
            Interlocked.Increment(ref _socketLookupStores);
        }

        internal static void SetSocketGroupCacheHit(bool hit)
        {
            _socketGroupCacheHit = hit;
        }

        internal static bool ConsumeSocketGroupCacheHit()
        {
            bool hit = _socketGroupCacheHit;
            _socketGroupCacheHit = false;
            return hit;
        }

        private static Func<object, object> CreateObjectFieldGetter(Type declaringType, FieldInfo field)
        {
            if (declaringType == null || field == null || field.IsStatic || field.FieldType.IsByRef || field.FieldType.IsPointer)
                return null;
            try
            {
                DynamicMethod method = new DynamicMethod("SDSTI_GetObjectField_" + field.Name, typeof(object),
                    new[] { typeof(object) }, typeof(NetworkCache), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(declaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, declaringType);
                il.Emit(OpCodes.Ldfld, field);
                if (field.FieldType.IsValueType)
                    il.Emit(OpCodes.Box, field.FieldType);
                il.Emit(OpCodes.Ret);
                return (Func<object, object>)method.CreateDelegate(typeof(Func<object, object>));
            }
            catch (Exception ex)
            {
                Log("Could not emit direct access to " + field.Name + "; reflected field access will be used. " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static SocketLookupCache CreateSocketLookupCache(object key)
        {
            SocketLookupCache cache = new SocketLookupCache();
            cache.Generation = GetSocketGeneration(key);
            return cache;
        }

        private static CableAdjacencyCache CreateCableAdjacencyCache(object key)
        {
            CableAdjacencyCache cache = new CableAdjacencyCache();
            cache.Generation = Interlocked.Read(ref _cableNetworkGeneration);
            return cache;
        }

        private static MethodInfo GetDynamicPatch(Dictionary<MethodBase, MethodInfo> methods, MethodBase original)
        {
            if (original == null)
                return null;
            lock (DynamicPatchGate)
            {
                MethodInfo generated;
                return methods.TryGetValue(original, out generated) ? generated : null;
            }
        }

        // Harmony calls these normal static factory methods with the original
        // method. Returning the emitted DynamicMethod here is supported by Harmony.
        private static MethodInfo DynamicPrefixFactory(MethodBase original)
        {
            return GetDynamicPatch(DynamicPrefixMethods, original);
        }

        private static MethodInfo DynamicPostfixFactory(MethodBase original)
        {
            return GetDynamicPatch(DynamicPostfixMethods, original);
        }

        private static MethodInfo PreparePatchMethod(MethodBase original, MethodInfo patch,
            Dictionary<MethodBase, MethodInfo> methods, string factoryName)
        {
            if (patch == null || !(patch is DynamicMethod))
                return patch;
            if (original == null)
                throw new ArgumentNullException("original", "A dynamic Harmony patch requires its original target method.");

            lock (DynamicPatchGate)
                methods[original] = patch;

            MethodInfo factory = typeof(NetworkCache).GetMethod(factoryName, StaticFlags);
            if (factory == null || !factory.IsStatic || factory.ReturnType != typeof(MethodInfo))
                throw new MissingMethodException("Network-cache dynamic patch factory was not found: " + factoryName);
            return factory;
        }

        private static bool ApplyPatch(MethodBase original, MethodInfo prefix, MethodInfo postfix)
        {
            prefix = PreparePatchMethod(original, prefix, DynamicPrefixMethods, "DynamicPrefixFactory");
            postfix = PreparePatchMethod(original, postfix, DynamicPostfixMethods, "DynamicPostfixFactory");

            MethodInfo patchMethod = null;
            MethodInfo[] methods = _harmonyType.GetMethods(InstanceFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                ParameterInfo[] parameters = methods[i].GetParameters();
                if (methods[i].Name == "Patch" && parameters.Length == 5 && parameters[0].ParameterType == typeof(MethodBase))
                {
                    patchMethod = methods[i];
                    break;
                }
            }
            if (patchMethod == null)
                return false;

            object prefixHarmony = prefix == null ? null : Activator.CreateInstance(_harmonyMethodType, new object[] { prefix });
            object postfixHarmony = postfix == null ? null : Activator.CreateInstance(_harmonyMethodType, new object[] { postfix });
            patchMethod.Invoke(_harmony, new object[] { original, prefixHarmony, postfixHarmony, null, null });
            return true;
        }

        private static bool HasForeignHarmonyPatches(MethodBase target)
        {
            if (_getHarmonyPatchInfo == null || target == null)
                return true;

            object patchInfo;
            try { patchInfo = _getHarmonyPatchInfo.Invoke(null, new object[] { target }); }
            catch { return true; }
            if (patchInfo == null)
                return false;

            string[] groups = { "Prefixes", "Postfixes", "Transpilers", "Finalizers" };
            for (int g = 0; g < groups.Length; g++)
            {
                PropertyInfo property = patchInfo.GetType().GetProperty(groups[g], InstanceFlags);
                FieldInfo field = patchInfo.GetType().GetField(groups[g], InstanceFlags);
                object collection = property != null ? property.GetValue(patchInfo, null) : (field != null ? field.GetValue(patchInfo) : null);
                IEnumerable patches = collection as IEnumerable;
                if (patches == null)
                {
                    if (collection == null)
                        continue;
                    return true;
                }
                try
                {
                    foreach (object patch in patches)
                    {
                        if (patch == null)
                            continue;
                        PropertyInfo ownerProperty = patch.GetType().GetProperty("owner", InstanceFlags) ?? patch.GetType().GetProperty("Owner", InstanceFlags);
                        FieldInfo ownerField = patch.GetType().GetField("owner", InstanceFlags) ?? patch.GetType().GetField("Owner", InstanceFlags);
                        object owner = ownerProperty != null ? ownerProperty.GetValue(patch, null) : (ownerField != null ? ownerField.GetValue(patch) : null);
                        if (owner == null || !String.Equals(Convert.ToString(owner), HarmonyOwner, StringComparison.Ordinal))
                            return true;
                    }
                }
                catch
                {
                    return true;
                }
            }
            return false;
        }

        private static PropertyInfo FindProperty(Type type, string name)
        {
            while (type != null)
            {
                PropertyInfo property = type.GetProperty(name, InstanceFlags | BindingFlags.DeclaredOnly);
                if (property != null)
                    return property;
                type = type.BaseType;
            }
            return null;
        }

        private static MethodInfo FindMethod(Type type, string name, int parameterCount)
        {
            if (type == null)
                return null;
            MethodInfo[] methods = type.GetMethods(InstanceFlags | StaticFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == name && methods[i].GetParameters().Length == parameterCount)
                    return methods[i];
            }
            return null;
        }

        private static FieldInfo FindField(Type type, string name)
        {
            while (type != null)
            {
                FieldInfo field = type.GetField(name, InstanceFlags | BindingFlags.DeclaredOnly);
                if (field != null)
                    return field;
                type = type.BaseType;
            }
            return null;
        }

        private static Type FindLoadedType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type type = assemblies[i].GetType(fullName, false, false);
                if (type != null)
                    return type;
            }
            return null;
        }

        internal static void ReportStats(Action<string> log)
        {
            if (log == null)
                return;
            long socketHits = Interlocked.Exchange(ref _socketLookupHits, 0);
            long socketAttempts = Interlocked.Exchange(ref _socketLookupAttempts, 0);
            long socketMisses = Interlocked.Exchange(ref _socketLookupMisses, 0);
            long socketStores = Interlocked.Exchange(ref _socketLookupStores, 0);
            long socketOffThread = Interlocked.Exchange(ref _socketLookupOffThread, 0);
            long cableHits = Interlocked.Exchange(ref _cableAdjacencyHits, 0);
            long capacityHits = Interlocked.Exchange(ref _fluidCapacityHits, 0);
            long invalidations = Interlocked.Exchange(ref _invalidations, 0);
            if (socketHits == 0 && socketAttempts == 0 && socketMisses == 0 && socketStores == 0 && socketOffThread == 0 &&
                cableHits == 0 && capacityHits == 0 && invalidations == 0)
                return;
            log("Network cache activity (last 600 updates): socket lookups=" + socketAttempts +
                ", stores=" + socketStores + ", hits=" + socketHits + ", misses=" + socketMisses +
                ", off-thread bypasses=" + socketOffThread + ", connected-cable lookup hits=" + cableHits +
                ", part fluid-capacity hits=" + capacityHits + ", topology invalidations=" + invalidations + ".");
        }

        private static void Log(string message)
        {
            if (_logger != null)
                _logger("[SDSTI Network Cache] " + message);
        }
    }
}

// Public bridge for the runtime-generated Harmony prefix. The implementation remains internal.
namespace StellarDrive.ServerThreadIntegration
{
    public static class NetworkCacheBridge
    {
        public static bool TryGetCachedConnectedCableIdsByKey(object tracker, long shipId, long partId, out object result)
        {
            return NetworkCache.TryGetCachedConnectedCableIdsByKey(tracker, shipId, partId, out result);
        }

        public static void StoreConnectedCableIdsByKey(object tracker, long shipId, long partId, object result)
        {
            NetworkCache.StoreConnectedCableIdsByKey(tracker, shipId, partId, result);
        }

        public static bool TryGetCachedSocketGroupLookupByKey(object tracker, long entityId, long partId, long socketId,
            out object state, out bool found)
        {
            bool hit = NetworkCache.TryGetSocketGroupLookupByKey(tracker, entityId, partId, socketId, out state, out found);
            NetworkCache.SetSocketGroupCacheHit(hit);
            return hit;
        }

        public static void StoreSocketGroupLookupByKey(object tracker, long entityId, long partId, long socketId,
            object state, bool found)
        {
            if (NetworkCache.ConsumeSocketGroupCacheHit())
                return;
            NetworkCache.StoreSocketGroupLookupByKey(tracker, entityId, partId, socketId, state, found);
        }
    }
}

