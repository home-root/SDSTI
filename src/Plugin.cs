using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using MelonLoader;

[assembly: MelonInfo(typeof(StellarDrive.ServerThreadIntegration.Plugin), "Stellar Drive Server Thread Integration", "1.6.0", "StellarDriveServerThreadIntegration")]
[assembly: MelonGame("CuriousOwlGames", "StellarDrive")]

namespace StellarDrive.ServerThreadIntegration
{
    public sealed class Plugin : MelonMod
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const int RetryFrames = 120;
        private const int StatsIntervalFrames = 600;

        private static Plugin _instance;
        private static object _harmony;
        private static Type _harmonyType;
        private static Type _harmonyMethodType;
        private static MethodInfo _getHarmonyPatchInfo;

        private static MethodBase _trackedRootUpdateTarget;
        private static MethodBase _shipServerUpdateTarget;
        private static MethodBase _rootListGetterTarget;
        private static MethodBase _shipBatchTarget;
        private static MethodInfo _computePhysicsForces;
        private static MethodInfo _generatedComputePrefix;

        private static FieldInfo _networkStateField;
        private static FieldInfo _shipRigidbodyField;
        private static FieldInfo _massStateField;
        private static FieldInfo _newtonianPhysicsField;
        private static FieldInfo _trackedShipPhysicsField;
        private static PropertyInfo _loadedRootShipsProperty;
        private static PropertyInfo _isWarpingProperty;
        private static Type _physicsPropertiesType;
        private static FieldInfo[] _physicsPropertiesFields;
        private static readonly List<MethodBase> ForceModelMethods = new List<MethodBase>();

        private static bool _shipBatchPatchInstalled;
        private static bool _shipListPatchInstalled;
        private static bool _computePatchInstalled;
        private static bool _reflectionReady;
        private static bool _loadHandlerAttached;
        private static bool _compatibilityWarningLogged;
        private static int _retryCounter;
        private static int _dynamicPrefixSequence;
        private static int _installing;
        private static WorkerPool _shipWorkers;
        private int _statsFrames;

        [ThreadStatic]
        private static BatchState _currentBatch;

        private static long _jobsQueued;
        private static long _jobsApplied;
        private static long _jobsFallback;
        private static long _jobsFailed;
        private static long _jobsSkippedSingleShip;
        private static long _workerComputeTicks;
        private static long _mainWaitTicks;
        private static readonly long[] _workerJobs = new long[4];
        private static readonly long[] _workerComputeTicksById = new long[4];
        private static readonly int[] _workerThreadIds = new int[4];

        public override void OnInitializeMelon()
        {
            _instance = this;
            _shipWorkers = new WorkerPool(BuildSettings.ShipPhysicsWorkers);
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            _loadHandlerAttached = true;

            LoggerInstance.Msg("Server Thread Integration 1.6.0 starting.");
            LoggerInstance.Msg("Ship force worker threads=" + _shipWorkers.WorkerCount + ". DedicatedServer and Unity Job System worker settings are not modified.");
            LoggerInstance.Msg("Parallel stage: ShipNewtonianPhysics.ComputePhysicsForces only. The original root-ship update, mod hooks, Rigidbody updates, joint ordering and PhysX execution remain in the game's server thread.");
            TryInstallFromLoadedAssemblies();
        }

        public override void OnUpdate()
        {
            if (!_shipBatchPatchInstalled || !_shipListPatchInstalled || !_computePatchInstalled)
            {
                _retryCounter++;
                if (_retryCounter >= RetryFrames)
                {
                    _retryCounter = 0;
                    TryInstallFromLoadedAssemblies();
                }
            }

            _statsFrames++;
            if (_statsFrames >= StatsIntervalFrames)
            {
                _statsFrames = 0;
                ReportStats();
            }
        }

        public override void OnDeinitializeMelon()
        {
            if (_loadHandlerAttached)
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;

            try
            {
                EndShipPhysicsBatch();
                if (_shipWorkers != null)
                    _shipWorkers.Dispose();
            }
            catch (Exception ex)
            {
                Log("Worker shutdown warning: " + ex.GetBaseException().Message);
            }

            try
            {
                if (_harmony != null && _harmonyType != null)
                {
                    MethodInfo unpatchAll = _harmonyType.GetMethod("UnpatchAll", InstanceFlags, null, new[] { typeof(string) }, null);
                    if (unpatchAll != null)
                        unpatchAll.Invoke(_harmony, new object[] { "StellarDrive.ServerThreadIntegration" });
                }
            }
            catch (Exception ex)
            {
                Log("Could not remove Harmony patches cleanly: " + ex.GetBaseException().Message);
            }

            Log("Server Thread Integration stopped.");
            _instance = null;
        }

        private void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            if (args.LoadedAssembly != null)
                TryInstallFromLoadedAssemblies();
        }

        private static void TryInstallFromLoadedAssemblies()
        {
            if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0)
                return;

            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                Type updaterType = null;
                Type shipServerPhysicsType = null;
                Type trackedShipType = null;
                Type shipsTrackerType = null;

                for (int i = 0; i < assemblies.Length; i++)
                {
                    Assembly assembly = assemblies[i];
                    if (assembly == null)
                        continue;

                    string name = assembly.GetName().Name;
                    if (name == "Assembly-CSharp")
                        updaterType = assembly.GetType("Managers.Server.WorldPhysicsServerUpdater", false, false);
                    else if (name == "Ships")
                    {
                        shipServerPhysicsType = assembly.GetType("Ships.Physics.ShipServerPhysics", false, false);
                        trackedShipType = assembly.GetType("Ships.TrackedShipServer", false, false);
                        shipsTrackerType = assembly.GetType("Ships.Services.ShipsServerTracker", false, false);
                    }
                }

                if (_harmony == null && !CreateHarmony())
                    return;

                if (!_reflectionReady && shipServerPhysicsType != null && trackedShipType != null && shipsTrackerType != null)
                    PrepareShipPhysicsReflection(shipServerPhysicsType, trackedShipType, shipsTrackerType);

                if (!_shipListPatchInstalled && shipsTrackerType != null)
                    InstallShipListPatch(shipsTrackerType);

                if (!_shipBatchPatchInstalled && updaterType != null)
                    InstallShipBatchPatch(updaterType);

                if (!_computePatchInstalled && _reflectionReady)
                    InstallComputePatch();
            }
            catch (Exception ex)
            {
                Log("Hook discovery failed: " + ex.GetBaseException().Message);
            }
            finally
            {
                Volatile.Write(ref _installing, 0);
            }
        }

        private static bool PrepareShipPhysicsReflection(Type serverPhysicsType, Type trackedShipType, Type shipsTrackerType)
        {
            _networkStateField = FindField(serverPhysicsType, "_networkState");
            _shipRigidbodyField = FindField(serverPhysicsType, "_shipRigidbody");
            _massStateField = FindField(serverPhysicsType, "_massState");
            _newtonianPhysicsField = FindField(serverPhysicsType, "_newtonianPhysics");
            _trackedShipPhysicsField = FindField(trackedShipType, "_shipServerPhysics");
            _trackedRootUpdateTarget = FindMethod(trackedShipType, "UpdateRootPhysics", 1, true);
            _shipServerUpdateTarget = FindMethod(serverPhysicsType, "UpdateRootPhysics", 2, true);
            _loadedRootShipsProperty = FindProperty(shipsTrackerType, "LoadedRootShips");
            _isWarpingProperty = FindProperty(serverPhysicsType, "IsWarping");

            if (_networkStateField == null || _shipRigidbodyField == null || _massStateField == null ||
                _newtonianPhysicsField == null || _trackedShipPhysicsField == null ||
                _trackedRootUpdateTarget == null || _shipServerUpdateTarget == null ||
                _loadedRootShipsProperty == null || _isWarpingProperty == null)
            {
                _reflectionReady = false;
                return false;
            }

            _physicsPropertiesType = serverPhysicsType.Assembly.GetType("Ships.Physics.Model.ShipPhysicsCalculationProperties", false, false);
            if (_physicsPropertiesType == null)
            {
                _reflectionReady = false;
                return false;
            }

            Type newtonianType = _newtonianPhysicsField.FieldType;
            _computePhysicsForces = FindMethod(newtonianType, "ComputePhysicsForces", 2, true);
            if (_computePhysicsForces == null || _computePhysicsForces.ReturnType == typeof(void) ||
                _computePhysicsForces.ReturnType.IsByRef || _computePhysicsForces.ContainsGenericParameters)
            {
                _reflectionReady = false;
                return false;
            }

            ParameterInfo[] computeParameters = _computePhysicsForces.GetParameters();
            if (computeParameters.Length != 2 || computeParameters[0].ParameterType != _physicsPropertiesType ||
                computeParameters[1].ParameterType != typeof(float))
            {
                _reflectionReady = false;
                return false;
            }

            _physicsPropertiesFields = GetInstanceFields(_physicsPropertiesType);
            _generatedComputePrefix = CreateTypedComputePrefix(_computePhysicsForces);
            if (_generatedComputePrefix == null)
            {
                _reflectionReady = false;
                return false;
            }

            CollectForceModelMethods(serverPhysicsType.Assembly);
            _reflectionReady = true;
            return true;
        }

        private static void InstallShipListPatch(Type shipsTrackerType)
        {
            try
            {
                MethodInfo getter = _loadedRootShipsProperty == null ? null : _loadedRootShipsProperty.GetGetMethod(true);
                _rootListGetterTarget = getter;
                MethodInfo postfix = typeof(Plugin).GetMethod("PrepareRootShipJobsAfterFetch", StaticFlags);
                if (getter == null || postfix == null)
                {
                    Log("LoadedRootShips getter was not found; ship calculations remain on the main thread.");
                    return;
                }

                if (ApplyPatch(getter, null, postfix, null, null))
                {
                    _shipListPatchInstalled = true;
                    Log("Hooked ShipsServerTracker.LoadedRootShips. Ship snapshots are prepared before the game's original root-ship update loop.");
                }
            }
            catch (Exception ex)
            {
                Log("Could not install root ship list hook: " + ex.GetBaseException().Message);
            }
        }

        private static void InstallShipBatchPatch(Type updaterType)
        {
            try
            {
                MethodInfo target = FindMethod(updaterType, "UpdateShipsPhysics", 1, true);
                _shipBatchTarget = target;
                MethodInfo prefix = typeof(Plugin).GetMethod("BeginShipPhysicsBatch", StaticFlags);
                MethodInfo postfix = typeof(Plugin).GetMethod("FinishShipPhysicsBatch", StaticFlags);
                MethodInfo finalizer = typeof(Plugin).GetMethod("ShipPhysicsBatchFinalizer", StaticFlags);
                if (target == null || prefix == null || postfix == null || finalizer == null)
                {
                    Log("World physics batch target was not found; ship force calculations remain synchronous.");
                    return;
                }

                if (ApplyPatch(target, prefix, postfix, null, finalizer))
                {
                    _shipBatchPatchInstalled = true;
                    Log("Hooked WorldPhysicsServerUpdater.UpdateShipsPhysics without replacing or skipping its original method.");
                }
            }
            catch (Exception ex)
            {
                Log("Could not install world physics batch hook: " + ex.GetBaseException().Message);
            }
        }

        private static void InstallComputePatch()
        {
            try
            {
                if (_computePhysicsForces == null || _generatedComputePrefix == null)
                    return;

                if (HasForeignHarmonyPatches(_computePhysicsForces))
                {
                    LogCompatibilityWarning("Another mod patches ComputePhysicsForces. Parallel execution is disabled rather than bypassing that mod's patch.");
                    return;
                }

                if (ApplyPatch(_computePhysicsForces, _generatedComputePrefix, null, null, null))
                {
                    _computePatchInstalled = true;
                    Log("Hooked ShipNewtonianPhysics.ComputePhysicsForces. A completed worker result is substituted only at this calculation method; otherwise the original method runs.");
                }
            }
            catch (Exception ex)
            {
                Log("Could not install ComputePhysicsForces hook: " + ex.GetBaseException().Message);
            }
        }

        private static void PrepareRootShipJobsAfterFetch(object __result)
        {
            BatchState batch = _currentBatch;
            if (batch == null || batch.Prepared || !_reflectionReady || !_computePatchInstalled || _shipWorkers == null || __result == null)
                return;

            batch.Prepared = true;
            if (!CanRunParallelSafely())
                return;

            try
            {
                IEnumerable rootShips = __result as IEnumerable;
                if (rootShips == null)
                    return;

                List<ShipSnapshot> snapshots = new List<ShipSnapshot>(16);
                foreach (object trackedShip in rootShips)
                {
                    if (trackedShip == null)
                        continue;

                    try
                    {
                        object serverPhysics = _trackedShipPhysicsField.GetValue(trackedShip);
                        if (serverPhysics == null || Convert.ToBoolean(_isWarpingProperty.GetValue(serverPhysics, null)))
                            continue;

                        object orientation = InvokeNoArguments(trackedShip, "GetEffectiveFlightOrientation");
                        object newtonian = _newtonianPhysicsField.GetValue(serverPhysics);
                        object rigidbody = _shipRigidbodyField.GetValue(serverPhysics);
                        if (newtonian == null || rigidbody == null)
                            continue;

                        object properties = BuildPhysicsProperties(serverPhysics, orientation);
                        if (!IsDetachedPhysicsSnapshot(properties))
                        {
                            Interlocked.Increment(ref _jobsFallback);
                            continue;
                        }

                        snapshots.Add(new ShipSnapshot(newtonian, properties));
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        if (!_compatibilityWarningLogged)
                        {
                            _compatibilityWarningLogged = true;
                            Log("A ship could not be snapshotted for worker calculation; its original game method will run. Cause: " + ex.GetBaseException().Message);
                        }
                    }
                }

                if (snapshots.Count < 2)
                {
                    if (snapshots.Count == 1)
                        Interlocked.Increment(ref _jobsSkippedSingleShip);
                    return;
                }

                for (int i = 0; i < snapshots.Count; i++)
                {
                    ShipSnapshot snapshot = snapshots[i];
                    if (batch.PendingByNewtonian.ContainsKey(snapshot.NewtonianPhysics))
                        continue;

                    PhysicsWorkItem item = new PhysicsWorkItem(snapshot.NewtonianPhysics, snapshot.Properties, batch.DeltaTime);
                    if (!_shipWorkers.TryEnqueue(item))
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        continue;
                    }

                    batch.PendingByNewtonian.Add(snapshot.NewtonianPhysics, item);
                    batch.All.Add(item);
                    Interlocked.Increment(ref _jobsQueued);
                }
            }
            catch (Exception ex)
            {
                Log("Root-ship prequeue failed; unqueued ships will use the game's original main-thread path. Cause: " + ex.GetBaseException().Message);
            }
        }

        // Called by a generated Harmony prefix whose __result argument is strongly typed to
        // ComputePhysicsForces' actual return type. This avoids assuming whether the game
        // returns a class or a struct.
        public static bool TryGetPreparedForceResult(object instance, object[] arguments, out object result)
        {
            result = null;
            BatchState batch = _currentBatch;
            if (batch == null || !batch.Prepared || instance == null)
                return false;

            PhysicsWorkItem item;
            if (!batch.PendingByNewtonian.TryGetValue(instance, out item))
                return false;
            batch.PendingByNewtonian.Remove(instance);

            if (!CanRunParallelSafely())
            {
                CancelAllPendingAndWait(batch);
                CancelOrWait(item);
                Interlocked.Increment(ref _jobsFallback);
                return false;
            }

            bool inputsMatch = arguments != null && arguments.Length == 2 &&
                Object.Equals(arguments[1], item.DeltaTime) &&
                PhysicsPropertiesEqual(item.Properties, arguments[0]);

            if (!inputsMatch)
            {
                CancelOrWait(item);
                Interlocked.Increment(ref _jobsFallback);
                return false;
            }

            int state = item.State;
            if (state == PhysicsWorkItem.Queued && item.TryCancelQueued())
            {
                Interlocked.Increment(ref _jobsFallback);
                return false;
            }

            if (item.State == PhysicsWorkItem.Running)
            {
                Stopwatch waitTimer = Stopwatch.StartNew();
                item.WaitForCompletion();
                waitTimer.Stop();
                Interlocked.Add(ref _mainWaitTicks, waitTimer.ElapsedTicks);
            }

            if (item.State != PhysicsWorkItem.Completed || item.Error != null || item.Result == null)
            {
                Interlocked.Increment(ref _jobsFallback);
                if (item.Error != null)
                    Interlocked.Increment(ref _jobsFailed);
                return false;
            }

            // Re-check after waiting: if any main-thread state changed while the worker was
            // running, the game executes its original calculation with the current inputs.
            if (!PhysicsPropertiesEqual(item.Properties, arguments[0]) || !Object.Equals(arguments[1], item.DeltaTime))
            {
                Interlocked.Increment(ref _jobsFallback);
                return false;
            }

            result = item.Result;
            Interlocked.Increment(ref _jobsApplied);
            return true;
        }

        private static void BeginShipPhysicsBatch(float __0)
        {
            if (_currentBatch != null)
                EndShipPhysicsBatch();
            _currentBatch = new BatchState(__0);
        }

        private static void FinishShipPhysicsBatch()
        {
            EndShipPhysicsBatch();
        }

        private static Exception ShipPhysicsBatchFinalizer(Exception __exception)
        {
            EndShipPhysicsBatch();
            return __exception;
        }

        private static void EndShipPhysicsBatch()
        {
            BatchState batch = _currentBatch;
            if (batch == null)
                return;

            _currentBatch = null;
            CancelAllPendingAndWait(batch);
            batch.PendingByNewtonian.Clear();
            for (int i = 0; i < batch.All.Count; i++)
                batch.All[i].DisposeAfterCompletion();
            batch.All.Clear();
        }

        private static void CancelAllPendingAndWait(BatchState batch)
        {
            if (batch == null)
                return;

            for (int i = 0; i < batch.All.Count; i++)
                CancelOrWait(batch.All[i]);
        }

        private static void CancelOrWait(PhysicsWorkItem item)
        {
            if (item == null)
                return;

            if (item.State == PhysicsWorkItem.Queued && item.TryCancelQueued())
                return;

            if (item.State == PhysicsWorkItem.Running)
            {
                Stopwatch timer = Stopwatch.StartNew();
                item.WaitForCompletion();
                timer.Stop();
                Interlocked.Add(ref _mainWaitTicks, timer.ElapsedTicks);
            }
        }

        private static object BuildPhysicsProperties(object shipPhysics, object flightOrientation)
        {
            object networkState = _networkStateField.GetValue(shipPhysics);
            object rigidbody = _shipRigidbodyField.GetValue(shipPhysics);
            object massState = _massStateField.GetValue(shipPhysics);
            if (networkState == null || rigidbody == null || massState == null)
                throw new InvalidOperationException("A required ship physics dependency was null.");

            object properties = Activator.CreateInstance(_physicsPropertiesType);
            SetProperty(properties, "PhysicsState", ReadProperty(networkState, "PhysicsState"));
            SetProperty(properties, "AngularVelocity", ReadProperty(rigidbody, "AngularVelocity"));
            SetProperty(properties, "CenterOfMass", ReadProperty(massState, "CenterOfMass"));
            SetProperty(properties, "CenterOfMassIncludingConnectedShips", InvokeNoArguments(massState, "GetCenterOfMassIncludingConnectedShips"));
            SetProperty(properties, "HullMassIncludingConnectedShips", InvokeNoArguments(massState, "GetHullMassIncludingConnectedShips"));
            SetProperty(properties, "MassIncludingConnectedShips", InvokeNoArguments(massState, "GetMassIncludingConnectedShips"));
            SetProperty(properties, "FlightOrientation", flightOrientation);
            return properties;
        }

        private static bool IsDetachedPhysicsSnapshot(object properties)
        {
            if (properties == null || _physicsPropertiesFields == null || _physicsPropertiesFields.Length == 0)
                return false;

            for (int i = 0; i < _physicsPropertiesFields.Length; i++)
            {
                object value = _physicsPropertiesFields[i].GetValue(properties);
                if (!IsSnapshotValue(value, 0))
                    return false;
            }
            return true;
        }

        // The properties object is newly created for this tick. Only allow it onto a worker
        // when every nested field is a value type (or another intrinsically immutable value).
        // A nested reference to a live game object causes a synchronous fallback.
        private static bool IsSnapshotValue(object value, int depth)
        {
            if (value == null)
                return true;
            if (depth > 8)
                return false;

            Type type = value.GetType();
            if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) ||
                type == typeof(Guid) || type == typeof(IntPtr) || type == typeof(UIntPtr))
                return true;

            if (type.IsArray)
            {
                Array array = (Array)value;
                for (int i = 0; i < array.Length; i++)
                {
                    if (!IsSnapshotValue(array.GetValue(i), depth + 1))
                        return false;
                }
                return true;
            }

            if (!type.IsValueType)
                return false;

            FieldInfo[] fields = GetInstanceFields(type);
            for (int i = 0; i < fields.Length; i++)
            {
                if (!IsSnapshotValue(fields[i].GetValue(value), depth + 1))
                    return false;
            }
            return true;
        }

        private static bool PhysicsPropertiesEqual(object left, object right)
        {
            if (left == null || right == null || left.GetType() != _physicsPropertiesType || right.GetType() != _physicsPropertiesType)
                return false;

            for (int i = 0; i < _physicsPropertiesFields.Length; i++)
            {
                FieldInfo field = _physicsPropertiesFields[i];
                if (!SnapshotValuesEqual(field.GetValue(left), field.GetValue(right), 0))
                    return false;
            }
            return true;
        }

        private static bool SnapshotValuesEqual(object left, object right, int depth)
        {
            if (Object.ReferenceEquals(left, right))
                return true;
            if (left == null || right == null || depth > 8)
                return false;

            Type type = left.GetType();
            if (type != right.GetType())
                return false;

            if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid))
                return left.Equals(right);

            if (type.IsArray)
            {
                Array a = (Array)left;
                Array b = (Array)right;
                if (a.Length != b.Length)
                    return false;
                for (int i = 0; i < a.Length; i++)
                {
                    if (!SnapshotValuesEqual(a.GetValue(i), b.GetValue(i), depth + 1))
                        return false;
                }
                return true;
            }

            if (!type.IsValueType && type != _physicsPropertiesType)
                return false;

            FieldInfo[] fields = type == _physicsPropertiesType ? _physicsPropertiesFields : GetInstanceFields(type);
            for (int i = 0; i < fields.Length; i++)
            {
                if (!SnapshotValuesEqual(fields[i].GetValue(left), fields[i].GetValue(right), depth + 1))
                    return false;
            }
            return true;
        }

        private static void SetProperty(object target, string name, object value)
        {
            if (target == null)
                throw new InvalidOperationException("Cannot set " + name + " on null.");
            PropertyInfo property = FindProperty(target.GetType(), name);
            if (property == null)
                throw new MissingMemberException(target.GetType().FullName, name);
            MethodInfo setter = property.GetSetMethod(true);
            if (setter == null)
                throw new InvalidOperationException("Property " + name + " has no setter.");
            setter.Invoke(target, new[] { value });
        }

        private static object ReadProperty(object target, string name)
        {
            if (target == null)
                throw new InvalidOperationException("Cannot read " + name + " from null.");
            PropertyInfo property = FindProperty(target.GetType(), name);
            if (property == null)
                throw new MissingMemberException(target.GetType().FullName, name);
            return property.GetValue(target, null);
        }

        private static object InvokeNoArguments(object target, string name)
        {
            if (target == null)
                throw new InvalidOperationException("Cannot invoke " + name + " on null.");
            MethodInfo method = FindMethod(target.GetType(), name, 0, true);
            if (method == null)
                throw new MissingMethodException(target.GetType().FullName, name);
            return method.Invoke(target, null);
        }

        private static MethodInfo CreateTypedComputePrefix(MethodInfo target)
        {
            try
            {
                Type resultType = target.ReturnType;
                if (resultType == typeof(void) || resultType.IsByRef || resultType.IsPointer || resultType.ContainsGenericParameters)
                    return null;

                int sequence = Interlocked.Increment(ref _dynamicPrefixSequence);
                AssemblyName assemblyName = new AssemblyName("StellarDrive.ServerThreadIntegration.DynamicPrefix." + sequence);
                AssemblyBuilder assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run);
                ModuleBuilder module = assembly.DefineDynamicModule(assemblyName.Name);
                TypeBuilder type = module.DefineType("StellarDriveGeneratedComputePrefix", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);

                Type[] parameterTypes = new Type[] { typeof(object), typeof(object[]), resultType.MakeByRefType() };
                MethodBuilder method = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, typeof(bool), parameterTypes);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__args");
                method.DefineParameter(3, ParameterAttributes.None, "__result");

                MethodInfo bridge = typeof(Plugin).GetMethod("TryGetPreparedForceResult", StaticFlags);
                if (bridge == null)
                    return null;

                ILGenerator il = method.GetILGenerator();
                LocalBuilder result = il.DeclareLocal(typeof(object));
                Label runOriginal = il.DefineLabel();

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloca_S, result);
                il.Emit(OpCodes.Call, bridge);
                il.Emit(OpCodes.Brfalse_S, runOriginal);

                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, result);
                if (resultType.IsValueType)
                {
                    il.Emit(OpCodes.Unbox_Any, resultType);
                    il.Emit(OpCodes.Stobj, resultType);
                }
                else
                {
                    il.Emit(OpCodes.Castclass, resultType);
                    il.Emit(OpCodes.Stind_Ref);
                }
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(runOriginal);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);

                Type generated = type.CreateType();
                return generated.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static);
            }
            catch (Exception ex)
            {
                Log("Could not generate a return-type-safe ComputePhysicsForces prefix: " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static void CollectForceModelMethods(Assembly shipsAssembly)
        {
            ForceModelMethods.Clear();
            string[] typeNames =
            {
                "Ships.Physics.ShipDrag",
                "Ships.Physics.ShipGravity",
                "Ships.Physics.ShipThrust",
                "Ships.Physics.ShipMagnetism",
                "Ships.Physics.ShipLift",
                "Ships.Physics.ShipRotation"
            };

            for (int i = 0; i < typeNames.Length; i++)
            {
                Type type = shipsAssembly.GetType(typeNames[i], false, false);
                if (type == null)
                    continue;

                string methodName = typeNames[i].EndsWith("ShipRotation", StringComparison.Ordinal) ? "ComputeRotation" : "ComputeForce";
                MethodInfo[] methods = type.GetMethods(InstanceFlags);
                for (int m = 0; m < methods.Length; m++)
                {
                    if (methods[m].Name == methodName)
                        ForceModelMethods.Add(methods[m]);
                }
            }
        }

        private static bool CreateHarmony()
        {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                Type harmonyType = loaded[i].GetType("HarmonyLib.Harmony", false, false);
                Type harmonyMethodType = loaded[i].GetType("HarmonyLib.HarmonyMethod", false, false);
                if (harmonyType == null || harmonyMethodType == null)
                    continue;

                ConstructorInfo constructor = harmonyType.GetConstructor(new[] { typeof(string) });
                if (constructor == null)
                    continue;

                _harmony = constructor.Invoke(new object[] { "StellarDrive.ServerThreadIntegration" });
                _harmonyType = harmonyType;
                _harmonyMethodType = harmonyMethodType;
                _getHarmonyPatchInfo = harmonyType.GetMethod("GetPatchInfo", StaticFlags, null, new[] { typeof(MethodBase) }, null);
                return true;
            }
            return false;
        }

        private static bool ApplyPatch(MethodBase original, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler, MethodInfo finalizer)
        {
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
            object transpilerHarmony = transpiler == null ? null : Activator.CreateInstance(_harmonyMethodType, new object[] { transpiler });
            object finalizerHarmony = finalizer == null ? null : Activator.CreateInstance(_harmonyMethodType, new object[] { finalizer });
            patchMethod.Invoke(_harmony, new object[] { original, prefixHarmony, postfixHarmony, transpilerHarmony, finalizerHarmony });
            return true;
        }

        private static bool CanRunParallelSafely()
        {
            if (_getHarmonyPatchInfo == null || _computePhysicsForces == null || _rootListGetterTarget == null ||
                _shipBatchTarget == null || _trackedRootUpdateTarget == null || _shipServerUpdateTarget == null)
            {
                LogCompatibilityWarning("Harmony inspection or a required game method is unavailable; using original synchronous ship physics.");
                return false;
            }

            if (HasForeignHarmonyPatches(_computePhysicsForces) ||
                HasForeignHarmonyPatches(_rootListGetterTarget) ||
                HasForeignHarmonyPatches(_shipBatchTarget) ||
                HasForeignHarmonyPatches(_trackedRootUpdateTarget) ||
                HasForeignHarmonyPatches(_shipServerUpdateTarget))
            {
                LogCompatibilityWarning("Another mod patches a ship calculation or scheduling boundary. Worker execution is disabled for compatibility; the original game methods still run.");
                return false;
            }

            for (int i = 0; i < ForceModelMethods.Count; i++)
            {
                if (HasForeignHarmonyPatches(ForceModelMethods[i]))
                {
                    LogCompatibilityWarning("Another mod patches a ship force-model method. Worker execution is disabled so that mod's method is not run on a worker thread.");
                    return false;
                }
            }
            return true;
        }

        private static bool HasForeignHarmonyPatches(MethodBase target)
        {
            object patchInfo;
            try
            {
                patchInfo = _getHarmonyPatchInfo.Invoke(null, new object[] { target });
            }
            catch
            {
                return true;
            }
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

                foreach (object patch in patches)
                {
                    if (patch == null)
                        continue;
                    PropertyInfo ownerProperty = patch.GetType().GetProperty("owner", InstanceFlags) ?? patch.GetType().GetProperty("Owner", InstanceFlags);
                    FieldInfo ownerField = patch.GetType().GetField("owner", InstanceFlags) ?? patch.GetType().GetField("Owner", InstanceFlags);
                    object owner = ownerProperty != null ? ownerProperty.GetValue(patch, null) : (ownerField != null ? ownerField.GetValue(patch) : null);
                    if (owner == null || !String.Equals(Convert.ToString(owner), "StellarDrive.ServerThreadIntegration", StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }

        private static void LogCompatibilityWarning(string message)
        {
            if (_compatibilityWarningLogged)
                return;
            _compatibilityWarningLogged = true;
            Log("COMPATIBILITY FALLBACK: " + message);
        }

        private static MethodInfo FindMethod(Type type, string name, int parameterCount, bool instance)
        {
            if (type == null)
                return null;
            BindingFlags flags = instance ? InstanceFlags : StaticFlags;
            MethodInfo[] methods = type.GetMethods(flags);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name != name)
                    continue;
                if (methods[i].GetParameters().Length == parameterCount)
                    return methods[i];
            }
            return null;
        }

        private static FieldInfo FindField(Type type, string name)
        {
            BindingFlags flags = InstanceFlags | BindingFlags.DeclaredOnly;
            while (type != null)
            {
                FieldInfo field = type.GetField(name, flags);
                if (field != null)
                    return field;
                type = type.BaseType;
            }
            return null;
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

        private static FieldInfo[] GetInstanceFields(Type type)
        {
            List<FieldInfo> fields = new List<FieldInfo>();
            while (type != null)
            {
                fields.AddRange(type.GetFields(InstanceFlags | BindingFlags.DeclaredOnly));
                type = type.BaseType;
            }
            return fields.ToArray();
        }

        private void ReportStats()
        {
            long queued = Interlocked.Exchange(ref _jobsQueued, 0);
            long applied = Interlocked.Exchange(ref _jobsApplied, 0);
            long fallbacks = Interlocked.Exchange(ref _jobsFallback, 0);
            long failures = Interlocked.Exchange(ref _jobsFailed, 0);
            long singleShip = Interlocked.Exchange(ref _jobsSkippedSingleShip, 0);
            long computeTicks = Interlocked.Exchange(ref _workerComputeTicks, 0);
            long waitTicks = Interlocked.Exchange(ref _mainWaitTicks, 0);

            if (queued == 0 && fallbacks == 0 && failures == 0 && singleShip == 0)
                return;

            double computeMs = computeTicks * 1000.0 / Stopwatch.Frequency;
            double waitMs = waitTicks * 1000.0 / Stopwatch.Frequency;
            LoggerInstance.Msg("Ship force jobs (last 600 updates): queued=" + queued + ", worker results applied=" + applied + ", synchronous fallbacks=" + fallbacks + ", worker failures=" + failures + ", single-root frames skipped=" + singleShip + ", summed worker compute=" + computeMs.ToString("F2") + "ms, main-thread wait=" + waitMs.ToString("F2") + "ms.");

            for (int i = 1; i <= _shipWorkers.WorkerCount; i++)
            {
                long workerJobs = Interlocked.Exchange(ref _workerJobs[i], 0);
                long workerTicks = Interlocked.Exchange(ref _workerComputeTicksById[i], 0);
                int threadId = Volatile.Read(ref _workerThreadIds[i]);
                double workerMs = workerTicks * 1000.0 / Stopwatch.Frequency;
                LoggerInstance.Msg("Worker " + i + ": threadId=" + threadId + ", jobs=" + workerJobs + ", compute=" + workerMs.ToString("F2") + "ms.");
            }
        }

        private static void Log(string message)
        {
            if (_instance != null)
                _instance.LoggerInstance.Msg(message);
        }

        private sealed class BatchState
        {
            internal readonly Dictionary<object, PhysicsWorkItem> PendingByNewtonian = new Dictionary<object, PhysicsWorkItem>(ReferenceComparer.Instance);
            internal readonly List<PhysicsWorkItem> All = new List<PhysicsWorkItem>(16);
            internal bool Prepared;
            internal readonly float DeltaTime;

            internal BatchState(float deltaTime)
            {
                DeltaTime = deltaTime;
            }
        }

        private sealed class ShipSnapshot
        {
            internal readonly object NewtonianPhysics;
            internal readonly object Properties;

            internal ShipSnapshot(object newtonianPhysics, object properties)
            {
                NewtonianPhysics = newtonianPhysics;
                Properties = properties;
            }
        }

        private sealed class PhysicsWorkItem
        {
            internal const int Queued = 0;
            internal const int Running = 1;
            internal const int Completed = 2;
            internal const int Cancelled = 3;

            internal readonly object NewtonianPhysics;
            internal readonly object Properties;
            internal readonly float DeltaTime;
            internal readonly ManualResetEventSlim Completion = new ManualResetEventSlim(false);
            internal object Result;
            internal Exception Error;
            private int _state;
            private int _disposed;

            internal int State { get { return Volatile.Read(ref _state); } }

            internal PhysicsWorkItem(object newtonianPhysics, object properties, float deltaTime)
            {
                NewtonianPhysics = newtonianPhysics;
                Properties = properties;
                DeltaTime = deltaTime;
                _state = Queued;
            }

            internal bool TryStart()
            {
                return Interlocked.CompareExchange(ref _state, Running, Queued) == Queued;
            }

            internal bool TryCancelQueued()
            {
                return Interlocked.CompareExchange(ref _state, Cancelled, Queued) == Queued;
            }

            internal void Complete()
            {
                Volatile.Write(ref _state, Completed);
                Completion.Set();
            }

            internal void WaitForCompletion()
            {
                Completion.Wait();
            }

            internal void DisposeAfterCompletion()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                if (State == Queued && TryCancelQueued())
                {
                    Completion.Dispose();
                    return;
                }
                if (State == Running)
                    WaitForCompletion();
                if (State == Completed || State == Cancelled)
                    Completion.Dispose();
            }
        }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public new bool Equals(object x, object y) { return Object.ReferenceEquals(x, y); }
            public int GetHashCode(object obj) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj); }
        }

        private sealed class WorkerPool : IDisposable
        {
            private readonly BlockingCollection<PhysicsWorkItem> _queue;
            private readonly Thread[] _threads;
            private bool _disposed;

            internal int WorkerCount { get { return _threads.Length; } }

            internal WorkerPool(int requestedWorkers)
            {
                int cpuCount = Math.Max(1, Environment.ProcessorCount);
                int safeMaximum = Math.Max(1, cpuCount - 2);
                int count = Math.Max(1, Math.Min(requestedWorkers, Math.Min(safeMaximum, 3)));
                _queue = new BlockingCollection<PhysicsWorkItem>(new ConcurrentQueue<PhysicsWorkItem>(), count * 64);
                _threads = new Thread[count];

                for (int i = 0; i < count; i++)
                {
                    int workerId = i + 1;
                    _threads[i] = new Thread(delegate() { WorkerLoop(workerId); });
                    _threads[i].IsBackground = true;
                    _threads[i].Name = "StellarDrive Ship Physics " + workerId;
                    _threads[i].Priority = ThreadPriority.Normal;
                    _threads[i].Start();
                }
            }

            internal bool TryEnqueue(PhysicsWorkItem item)
            {
                return !_disposed && _queue.TryAdd(item);
            }

            private void WorkerLoop(int workerId)
            {
                Volatile.Write(ref _workerThreadIds[workerId], Thread.CurrentThread.ManagedThreadId);
                foreach (PhysicsWorkItem item in _queue.GetConsumingEnumerable())
                {
                    if (!item.TryStart())
                        continue;

                    Stopwatch timer = Stopwatch.StartNew();
                    try
                    {
                        item.Result = _computePhysicsForces.Invoke(item.NewtonianPhysics, new object[] { item.Properties, item.DeltaTime });
                    }
                    catch (Exception ex)
                    {
                        item.Error = ex.GetBaseException();
                    }
                    finally
                    {
                        timer.Stop();
                        Interlocked.Add(ref _workerComputeTicks, timer.ElapsedTicks);
                        Interlocked.Increment(ref _workerJobs[workerId]);
                        Interlocked.Add(ref _workerComputeTicksById[workerId], timer.ElapsedTicks);
                        item.Complete();
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                _queue.CompleteAdding();
                for (int i = 0; i < _threads.Length; i++)
                {
                    if (_threads[i] != null && _threads[i].IsAlive)
                        _threads[i].Join(5000);
                }

                bool stopped = true;
                for (int i = 0; i < _threads.Length; i++)
                {
                    if (_threads[i] != null && _threads[i].IsAlive)
                        stopped = false;
                }
                if (stopped)
                    _queue.Dispose();
            }
        }
    }
}
