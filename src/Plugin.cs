using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using MelonLoader;

[assembly: MelonInfo(typeof(StellarDrive.ServerThreadIntegration.Plugin), "Stellar Drive Server Thread Integration", "1.9.2", "StellarDriveServerThreadIntegration")]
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
        private static Func<MethodBase, object> _harmonyPatchInfoGetter;
        private static readonly string[] HarmonyPatchGroups = { "Prefixes", "Postfixes", "Transpilers", "Finalizers" };
        private static Type _patchInfoAccessType;
        private static PropertyInfo[] _patchInfoGroupProperties;
        private static FieldInfo[] _patchInfoGroupFields;
        private static Func<object, object>[] _patchInfoGroupGetters;
        private static readonly Dictionary<Type, PatchOwnerAccess> PatchOwnerAccessors = new Dictionary<Type, PatchOwnerAccess>();

        private static MethodBase _trackedRootUpdateTarget;
        private static MethodBase _shipServerUpdateTarget;
        private static MethodBase _shipServerRigidbodyUpdateTarget;
        private static MethodBase _rootListGetterTarget;
        private static MethodBase _shipBatchTarget;
        private static MethodInfo _computePhysicsForces;
        private static MethodInfo _generatedComputePrefix;
        private static MethodInfo _computeRotationMethod;
        private static MethodInfo _calculateShipRotationForceMethod;
        private static MethodBase[] _rotationSnapshotTargets;
        private static FieldInfo _rotationField;
        private static Func<object, object> _rotationGetter;
        private static Func<float, float, float, object> _vector3Boxer;
        private static Func<object, bool> _isWarpingGetter;
        private static Func<object, object> _trackedShipPhysicsGetter;
        private static Func<object, object> _newtonianPhysicsGetter;
        private static Func<object, object> _networkStateGetter;
        private static Func<object, object> _shipRigidbodyGetter;
        private static Func<object, object> _massStateGetter;
        private static readonly ConditionalWeakTable<object, WorkerFailureCooldown> WorkerFailureCooldowns = new ConditionalWeakTable<object, WorkerFailureCooldown>();
        [ThreadStatic]
        private static BatchState _reusableBatch;

        private static FieldInfo _networkStateField;
        private static FieldInfo _shipRigidbodyField;
        private static FieldInfo _massStateField;
        private static FieldInfo _newtonianPhysicsField;
        private static FieldInfo _trackedShipPhysicsField;
        private static PropertyInfo _loadedRootShipsProperty;
        private static PropertyInfo _isWarpingProperty;
        private static Type _physicsPropertiesType;

        private static bool _shipBatchPatchInstalled;
        private static bool _shipListPatchInstalled;
        private static bool _computePatchInstalled;
        private static bool _reflectionReady;
        private static bool _networkCacheInitializationAttempted;
        private static bool _loadHandlerAttached;
        private static bool _compatibilityWarningLogged;
        private static bool _collectionSnapshotWarningLogged;
        private static bool _snapshotAccessorWarningLogged;
        private static bool _physicsWorkerModeLogged;
        private static long _nonFiniteWorkerResults;
        private static long _nonFinitePhysicsInputs;
        private static long _snapshotMutationSkips;
        private static long _workerCooldownSkips;
        private static int _workerFailureDetailsLogged;
        private static int _snapshotFailureDetailsLogged;
        private static int _retryCounter;
        private static int _dynamicPrefixSequence;
        // Harmony persists a normal static MethodInfo, then calls these factories
        // with the original target when it needs the generated DynamicMethod.
        private static readonly object DynamicPatchGate = new object();
        private static readonly Dictionary<MethodBase, MethodInfo> DynamicPrefixMethods = new Dictionary<MethodBase, MethodInfo>();
        private static readonly Dictionary<MethodBase, MethodInfo> DynamicPostfixMethods = new Dictionary<MethodBase, MethodInfo>();
        private static readonly Dictionary<MethodBase, MethodInfo> DynamicTranspilerMethods = new Dictionary<MethodBase, MethodInfo>();
        private static readonly Dictionary<MethodBase, MethodInfo> DynamicFinalizerMethods = new Dictionary<MethodBase, MethodInfo>();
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
        private static readonly long[] _workerJobs = new long[257];
        private static readonly long[] _workerComputeTicksById = new long[257];
        private static readonly int[] _workerThreadIds = new int[257];

        public override void OnInitializeMelon()
        {
            _instance = this;
            _shipWorkers = new WorkerPool(BuildSettings.ShipPhysicsWorkers);
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            _loadHandlerAttached = true;

            LoggerInstance.Msg("Server Thread Integration 1.9.2 starting.");
            LoggerInstance.Msg("Ship rotation workers requested: " + BuildSettings.ShipPhysicsWorkers + "; started: " + _shipWorkers.WorkerCount + ". Each worker receives immutable numeric snapshots only.");
            LoggerInstance.Msg("Only detached numeric ShipRotation torque math is parallelised; worker completion is non-blocking. Connected-ship enumeration, ComputeRotation, ComputePhysicsForces, all other force models, third-party hooks, Rigidbody, joints and PhysX remain on the original game thread.");
            LoggerInstance.Msg("Network caches retained: guarded fluid/power socket-group lookup caches and capability-checked fluid-capacity cache. Connected-cable result-list caching remains disabled because the game returns a mutable tracker-owned list.");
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
            {
                if (_reflectionReady)
                {
                    try { _rotationSnapshotTargets = RotationSnapshotBuilder.RefreshCompatibilityTargets(); }
                    catch (Exception ex)
                    {
                        _rotationSnapshotTargets = new MethodBase[0];
                        LogCompatibilityWarning("Could not refresh late-loaded mod compatibility targets; using synchronous ship rotation. " + ex.GetBaseException().Message);
                    }
                }
                TryInstallFromLoadedAssemblies();
            }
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

                if (!_networkCacheInitializationAttempted && shipServerPhysicsType != null)
                {
                    _networkCacheInitializationAttempted = true;
                    NetworkCache.Install(shipServerPhysicsType.Assembly, _harmony, _harmonyType, _harmonyMethodType, _getHarmonyPatchInfo, Log);
                }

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
            _shipServerRigidbodyUpdateTarget = FindMethod(serverPhysicsType, "UpdateRootRigidbody", 2, true);
            _loadedRootShipsProperty = FindProperty(shipsTrackerType, "LoadedRootShips");
            _isWarpingProperty = FindProperty(serverPhysicsType, "IsWarping");

            if (_networkStateField == null || _shipRigidbodyField == null || _massStateField == null ||
                _newtonianPhysicsField == null || _trackedShipPhysicsField == null ||
                _trackedRootUpdateTarget == null || _shipServerUpdateTarget == null || _shipServerRigidbodyUpdateTarget == null ||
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

            _rotationField = FindField(newtonianType, "_rotation");
            if (_rotationField == null)
            {
                _reflectionReady = false;
                Log("Ship rotation worker scheduling disabled: ShipNewtonianPhysics._rotation was not found.");
                return false;
            }
            Type rotationType = _rotationField.FieldType;
            _computeRotationMethod = FindMethod(rotationType, "ComputeRotation", 2, true);
            _calculateShipRotationForceMethod = FindMethod(rotationType, "CalculateShipRotationForce", 1, true);
            if (_computeRotationMethod == null || _calculateShipRotationForceMethod == null ||
                _computeRotationMethod.IsStatic || _calculateShipRotationForceMethod.IsStatic ||
                _computeRotationMethod.ReturnType == typeof(void) || _computeRotationMethod.ReturnType.IsByRef ||
                _computeRotationMethod.ContainsGenericParameters || _calculateShipRotationForceMethod.ContainsGenericParameters)
            {
                _reflectionReady = false;
                Log("Ship rotation worker scheduling disabled: required ShipRotation methods were not found.");
                return false;
            }

            ParameterInfo[] rotationParameters = _computeRotationMethod.GetParameters();
            if (rotationParameters.Length != 2 || rotationParameters[0].ParameterType != _physicsPropertiesType ||
                rotationParameters[1].ParameterType != typeof(float))
            {
                _reflectionReady = false;
                Log("Ship rotation worker scheduling disabled: the ShipRotation.ComputeRotation signature did not match the supported build.");
                return false;
            }

            _trackedShipPhysicsGetter = CreateObjectFieldGetter(_trackedShipPhysicsField);
            _newtonianPhysicsGetter = CreateObjectFieldGetter(_newtonianPhysicsField);
            _rotationGetter = CreateObjectFieldGetter(_rotationField);
            _networkStateGetter = CreateObjectFieldGetter(_networkStateField);
            _shipRigidbodyGetter = CreateObjectFieldGetter(_shipRigidbodyField);
            _massStateGetter = CreateObjectFieldGetter(_massStateField);
            MethodInfo isWarpingGetter = _isWarpingProperty.GetGetMethod(true);
            _isWarpingGetter = isWarpingGetter == null ? null : CreateBooleanPropertyGetter(isWarpingGetter);

            ParameterInfo[] helperParameters = _calculateShipRotationForceMethod.GetParameters();
            if (helperParameters.Length != 1 || helperParameters[0].ParameterType.FullName != "Ships.Interface.Model.State.IShipStateRead" ||
                helperParameters[0].ParameterType.IsByRef || helperParameters[0].ParameterType.IsPointer ||
                _calculateShipRotationForceMethod.ReturnType != _computeRotationMethod.ReturnType)
            {
                _reflectionReady = false;
                Log("Ship rotation worker scheduling disabled: CalculateShipRotationForce signature did not match ComputeRotation's Vector3 return type.");
                return false;
            }

            _generatedComputePrefix = CreateTypedRotationHelperPrefix(_calculateShipRotationForceMethod);
            _vector3Boxer = CreateVector3Boxer(_calculateShipRotationForceMethod.ReturnType);
            string rotationSnapshotError;
            bool rotationSnapshotReady = RotationSnapshotBuilder.Initialize(rotationType, out rotationSnapshotError);
            _rotationSnapshotTargets = rotationSnapshotReady ? RotationSnapshotBuilder.GetCompatibilityTargets() : new MethodBase[0];
            if (_generatedComputePrefix == null || _rotationGetter == null ||
                _trackedShipPhysicsGetter == null || _newtonianPhysicsGetter == null ||
                _networkStateGetter == null || _shipRigidbodyGetter == null || _massStateGetter == null ||
                _isWarpingGetter == null || _vector3Boxer == null || !rotationSnapshotReady)
            {
                _reflectionReady = false;
                if (!_snapshotAccessorWarningLogged)
                {
                    _snapshotAccessorWarningLogged = true;
                    Log("Ship rotation worker scheduling disabled: detached snapshot support could not be initialized. " + rotationSnapshotError);
                }
                return false;
            }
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
                if (_calculateShipRotationForceMethod == null || _generatedComputePrefix == null)
                    return;

                // ComputeRotation itself is not patched. Its normal Harmony chain and
                // live root-ship enumerator remain on the game thread. Only the pure
                // per-ship CalculateShipRotationForce helper can use a detached result.
                if (ApplyPatch(_calculateShipRotationForceMethod, _generatedComputePrefix, null, null, null))
                {
                    _computePatchInstalled = true;
                    Log("Hooked ShipRotation.CalculateShipRotationForce. ComputeRotation, ComputePhysicsForces and every unrelated mod hook remain on the original game thread.");
                }
            }
            catch (Exception ex)
            {
                Log("Could not install ShipRotation helper hook: " + ex.GetBaseException().Message);
            }
        }

        private static void PrepareRootShipJobsAfterFetch(object __result)
        {
            BatchState batch = _currentBatch;
            if (batch == null || batch.Prepared || !_reflectionReady || !_computePatchInstalled || _shipWorkers == null || __result == null)
                return;

            batch.Prepared = true;
            IEnumerable rootShips = __result as IEnumerable;
            if (rootShips == null)
                return;

            object[] rootShipSnapshot;
            if (!TryCreateRootShipSnapshot(rootShips, out rootShipSnapshot))
            {
                Interlocked.Increment(ref _jobsFallback);
                if (!_collectionSnapshotWarningLogged)
                {
                    _collectionSnapshotWarningLogged = true;
                    Log("Rotation prequeue skipped because LoadedRootShips changed during snapshot creation. Original game-thread ship physics remains untouched.");
                }
                return;
            }
            if (rootShipSnapshot.Length == 0)
                return;

            batch.ParallelAllowed = CanRunParallelSafely();
            if (!batch.ParallelAllowed)
                return;

            try
            {
                List<RootRotationSnapshotGroup> capturedRoots = new List<RootRotationSnapshotGroup>(rootShipSnapshot.Length);
                long totalRotationParts = 0;

                // Snapshot every eligible root before scheduling anything. The threshold
                // is applied to the entire loaded-root update batch, not each ship, so
                // many modest ships can still produce enough independent jobs.
                for (int shipIndex = 0; shipIndex < rootShipSnapshot.Length; shipIndex++)
                {
                    object trackedShip = rootShipSnapshot[shipIndex];
                    if (trackedShip == null)
                        continue;

                    try
                    {
                        object serverPhysics = _trackedShipPhysicsGetter(trackedShip);
                        if (serverPhysics == null || IsShipWarping(serverPhysics) || !HasRequiredShipPhysicsState(serverPhysics))
                        {
                            Interlocked.Increment(ref _jobsFallback);
                            continue;
                        }

                        object newtonian = _newtonianPhysicsGetter(serverPhysics);
                        object rotation = newtonian == null ? null : _rotationGetter(newtonian);
                        if (rotation == null || IsWorkerCoolingDown(rotation))
                        {
                            Interlocked.Increment(ref _jobsFallback);
                            if (rotation != null) Interlocked.Increment(ref _workerCooldownSkips);
                            continue;
                        }

                        // All root-connected ships and StatefulPart collections are
                        // read on the server thread. Worker inputs contain numeric copies only.
                        RotationShipSnapshot[] shipSnapshots = RotationSnapshotBuilder.Capture(rotation);
                        if (shipSnapshots.Length == 0)
                            continue;

                        for (int connectedIndex = 0; connectedIndex < shipSnapshots.Length; connectedIndex++)
                            totalRotationParts += shipSnapshots[connectedIndex].Snapshot.TotalParts;

                        capturedRoots.Add(new RootRotationSnapshotGroup(rotation, shipSnapshots));
                    }
                    catch (NullReferenceException ex)
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        LogSnapshotSkipOnce(ex);
                    }
                    catch (NonFiniteRotationDataException ex)
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        Interlocked.Increment(ref _nonFinitePhysicsInputs);
                        LogSnapshotSkipOnce(ex);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // All mutable collection reads happen on this thread. A
                        // collection changed during capture, so this root uses vanilla.
                        Interlocked.Increment(ref _jobsFallback);
                        Interlocked.Increment(ref _snapshotMutationSkips);
                        LogSnapshotSkipOnce(ex);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        CancelAllPendingWithoutWaiting(batch);
                        batch.PendingByShipId.Clear();
                        batch.ParallelAllowed = false;
                        if (!_compatibilityWarningLogged)
                        {
                            _compatibilityWarningLogged = true;
                            Log("Rotation prequeue disabled after an unexpected snapshot failure; pending queued jobs were cancelled without blocking the physics thread; running numeric jobs may finish independently. Cause: " + ex.GetBaseException().Message);
                        }
                        return;
                    }
                }

                const long minimumBatchPartsForParallel = 1;
                if (totalRotationParts < minimumBatchPartsForParallel)
                {
                    Interlocked.Increment(ref _jobsSkippedSingleShip);
                    return;
                }

                for (int rootIndex = 0; rootIndex < capturedRoots.Count; rootIndex++)
                {
                    RootRotationSnapshotGroup root = capturedRoots[rootIndex];
                    for (int connectedIndex = 0; connectedIndex < root.Ships.Length; connectedIndex++)
                    {
                        RotationShipSnapshot shipSnapshot = root.Ships[connectedIndex];
                        if (shipSnapshot.Snapshot.TotalParts == 0)
                            continue;
                        if (batch.PendingByShipId.ContainsKey(shipSnapshot.ShipId))
                        {
                            Interlocked.Increment(ref _jobsFallback);
                            continue;
                        }
                        if (!TryQueueRotationWorkGroup(batch, shipSnapshot, root.RotationInstance))
                            Interlocked.Increment(ref _jobsFallback);
                    }
                }
            }
            catch (Exception ex)
            {
                AbortParallelBatch(batch);
                Log("Rotation prequeue failed; outstanding jobs were drained and the original game-thread calculation will be used. Cause: " + ex.GetBaseException().Message);
            }
        }

        private static bool TryQueueRotationWorkGroup(BatchState batch, RotationShipSnapshot snapshot, object rotationInstance)
        {
            if (batch == null || snapshot == null || snapshot.Snapshot == null || _shipWorkers == null)
                return false;

            const int partsPerJob = 128;
            int partCount = snapshot.Snapshot.TotalParts;
            int chunks = (partCount + partsPerJob - 1) / partsPerJob;
            RotationWorkGroup group = new RotationWorkGroup(rotationInstance, snapshot.ShipId, chunks);
            batch.PendingByShipId.Add(snapshot.ShipId, group);

            for (int chunk = 0; chunk < chunks; chunk++)
            {
                int start = chunk * partsPerJob;
                int count = Math.Min(partsPerJob, partCount - start);
                RotationWorkItem item = new RotationWorkItem(snapshot.Snapshot, start, count);
                group.Items.Add(item);
                batch.All.Add(item);
                if (!_shipWorkers.TryEnqueue(item))
                {
                    for (int i = 0; i < group.Items.Count; i++)
                        CancelWithoutWaiting(group.Items[i]);
                    batch.PendingByShipId.Remove(snapshot.ShipId);
                    return false;
                }
                Interlocked.Increment(ref _jobsQueued);
            }
            return true;
        }

        private static bool TryCreateRootShipSnapshot(IEnumerable source, out object[] snapshot)
        {
            snapshot = null;
            if (source == null)
                return false;

            try
            {
                ICollection collection = source as ICollection;
                if (collection != null)
                {
                    int count = collection.Count;
                    object[] copy = new object[count];
                    collection.CopyTo(copy, 0);
                    if (collection.Count != count)
                        return false;
                    snapshot = copy;
                    return true;
                }

                List<object> items = new List<object>();
                IEnumerator enumerator = source.GetEnumerator();
                try
                {
                    while (enumerator.MoveNext())
                        items.Add(enumerator.Current);
                }
                finally
                {
                    IDisposable disposable = enumerator as IDisposable;
                    if (disposable != null)
                        disposable.Dispose();
                }
                snapshot = items.ToArray();
                return true;
            }
            catch (Exception)
            {
                // A changing or invalidated game-owned enumerable is never allowed
                // to escape into the physics update. The caller keeps the vanilla path.
                snapshot = null;
                return false;
            }
        }

        private static bool HasRequiredShipPhysicsState(object serverPhysics)
        {
            if (serverPhysics == null || _networkStateGetter == null || _shipRigidbodyGetter == null || _massStateGetter == null)
                return false;
            return _networkStateGetter(serverPhysics) != null &&
                _shipRigidbodyGetter(serverPhysics) != null &&
                _massStateGetter(serverPhysics) != null;
        }

        private static void AbortParallelBatch(BatchState batch)
        {
            if (batch == null)
                return;
            batch.ParallelAllowed = false;
            CancelAllPendingWithoutWaiting(batch);
            batch.PendingByShipId.Clear();
        }

        private static bool IsShipWarping(object serverPhysics)
        {
            if (_isWarpingGetter == null)
                throw new InvalidOperationException("The direct IsWarping accessor is unavailable.");
            try { return _isWarpingGetter(serverPhysics); }
            catch
            {
                _isWarpingGetter = null;
                _reflectionReady = false;
                throw;
            }
        }

        // Called by a generated Harmony prefix with the exact game argument and result types.
        // Typed arguments avoid Harmony's per-invocation __args object array on this hot path.
        public static bool IsPreparedParallelBatchActive()
        {
            BatchState batch = _currentBatch;
            return batch != null && batch.Prepared && batch.ParallelAllowed;
        }

        public static bool TryGetPreparedRotationForce(object rotationInstance, object shipState, out object result)
        {
            result = null;
            try
            {
                BatchState batch = _currentBatch;
                if (batch == null || !batch.Prepared || !batch.ParallelAllowed || rotationInstance == null || shipState == null)
                    return false;

                long shipId = RotationSnapshotBuilder.GetShipId(shipState);
                RotationWorkGroup group;
                if (!batch.PendingByShipId.TryGetValue(shipId, out group) ||
                    !Object.ReferenceEquals(group.RotationInstance, rotationInstance))
                {
                    Interlocked.Increment(ref _jobsFallback);
                    return false;
                }
                batch.PendingByShipId.Remove(shipId);

                RotationVector3 accumulated = RotationVector3.Zero;
                for (int i = 0; i < group.Items.Count; i++)
                {
                    RotationWorkItem item = group.Items[i];
                    // Never stall the physics thread waiting for a worker. If the
                    // numeric result is not already ready at the original helper call,
                    // abandon this batch entry and let the game's original helper run.
                    if (item.State == RotationWorkItem.Queued || item.State == RotationWorkItem.Running)
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        CancelGroupWithoutWaiting(group);
                        return false;
                    }

                    if (item.State != RotationWorkItem.Completed || item.Error != null ||
                        item.Results == null || item.Results.Length != item.Count)
                    {
                        CancelGroupWithoutWaiting(group);
                        Interlocked.Increment(ref _jobsFallback);
                        if (item.Error is NonFiniteRotationDataException)
                        {
                            MarkWorkerFailure(rotationInstance);
                        }
                        else if (item.Error != null)
                        {
                            Interlocked.Increment(ref _jobsFailed);
                            MarkWorkerFailure(rotationInstance);
                            LogWorkerFailureOnce(item.Error);
                        }
                        return false;
                    }

                    // Preserve the exact source-part order of the game's original
                    // accumulator. Workers compute each part independently; this
                    // final addition is performed sequentially on the game thread.
                    for (int partIndex = 0; partIndex < item.Results.Length; partIndex++)
                    {
                        accumulated = accumulated + item.Results[partIndex];
                        if (!RotationVector3.IsFinite(accumulated))
                        {
                            Interlocked.Increment(ref _nonFiniteWorkerResults);
                            Interlocked.Increment(ref _jobsFallback);
                            CancelGroupWithoutWaiting(group);
                            MarkWorkerFailure(rotationInstance);
                            return false;
                        }
                    }
                }

                object boxed = _vector3Boxer(accumulated.X, accumulated.Y, accumulated.Z);
                if (boxed == null)
                {
                    Interlocked.Increment(ref _jobsFallback);
                    return false;
                }
                result = boxed;
                ClearWorkerFailureCooldown(rotationInstance);
                Interlocked.Increment(ref _jobsApplied);
                return true;
            }
            catch (Exception ex)
            {
                // A plugin-side failure must never escape into the game's Harmony
                // prefix. Fall through to the untouched original helper instead.
                Interlocked.Increment(ref _jobsFallback);
                LogSnapshotSkipOnce(ex);
                return false;
            }
        }

        private static void CancelGroupWithoutWaiting(RotationWorkGroup group)
        {
            if (group == null) return;
            for (int i = 0; i < group.Items.Count; i++)
            {
                RotationWorkItem item = group.Items[i];
                if (item != null && item.State == RotationWorkItem.Queued)
                    item.TryCancelQueued();
            }
        }

        private static void BeginShipPhysicsBatch(float __0)
        {
            NetworkCache.BindServerThread();
            if (_currentBatch != null)
                EndShipPhysicsBatch();
            if (_reusableBatch == null)
                _reusableBatch = new BatchState();
            _reusableBatch.Reset(__0);
            _currentBatch = _reusableBatch;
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
            CancelAllPendingWithoutWaiting(batch);
            for (int i = 0; i < batch.All.Count; i++)
                batch.All[i].DisposeAfterCompletion();
            batch.PendingByShipId.Clear();
            batch.All.Clear();
            batch.Prepared = false;
            batch.ParallelAllowed = false;
        }

        private static void CancelAllPendingWithoutWaiting(BatchState batch)
        {
            if (batch == null) return;
            for (int i = 0; i < batch.All.Count; i++)
                CancelWithoutWaiting(batch.All[i]);
        }

        private static void CancelWithoutWaiting(RotationWorkItem item)
        {
            // Running workers own only immutable numeric arrays. They may finish
            // after this batch closes; never block the server thread to drain them.
            if (item != null && item.State == RotationWorkItem.Queued)
                item.TryCancelQueued();
        }

        private static Func<object, object> CreateObjectFieldGetter(FieldInfo field)
        {
            try
            {
                if (field == null || field.IsStatic || field.FieldType.IsByRef || field.FieldType.IsPointer)
                    return null;
                int sequence = Interlocked.Increment(ref _dynamicPrefixSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_FieldGetter_" + sequence, typeof(object), new[] { typeof(object) }, typeof(Plugin), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(field.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, field.DeclaringType);
                il.Emit(OpCodes.Ldfld, field);
                if (field.FieldType.IsValueType)
                    il.Emit(OpCodes.Box, field.FieldType);
                il.Emit(OpCodes.Ret);
                return (Func<object, object>)method.CreateDelegate(typeof(Func<object, object>));
            }
            catch { return null; }
        }

        private static Func<object, object> CreateObjectMethodGetter(MethodInfo target)
        {
            try
            {
                if (target.IsStatic || target.GetParameters().Length != 0 || target.ReturnType == typeof(void) || target.ReturnType.IsByRef)
                    return null;
                int sequence = Interlocked.Increment(ref _dynamicPrefixSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_ObjectGetter_" + sequence, typeof(object), new[] { typeof(object) }, typeof(Plugin), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(target.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, target.DeclaringType);
                il.Emit(target.IsVirtual && !target.IsFinal && !target.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, target);
                if (target.ReturnType.IsValueType)
                    il.Emit(OpCodes.Box, target.ReturnType);
                il.Emit(OpCodes.Ret);
                return (Func<object, object>)method.CreateDelegate(typeof(Func<object, object>));
            }
            catch { return null; }
        }

        private static Func<object, bool> CreateBooleanPropertyGetter(MethodInfo target)
        {
            try
            {
                if (target.IsStatic || target.GetParameters().Length != 0 || target.ReturnType != typeof(bool))
                    return null;
                int sequence = Interlocked.Increment(ref _dynamicPrefixSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_BoolGetter_" + sequence, typeof(bool), new[] { typeof(object) }, typeof(Plugin), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(target.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, target.DeclaringType);
                il.Emit(target.IsVirtual && !target.IsFinal && !target.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                return (Func<object, bool>)method.CreateDelegate(typeof(Func<object, bool>));
            }
            catch { return null; }
        }

        private static Func<float, float, float, object> CreateVector3Boxer(Type vectorType)
        {
            try
            {
                ConstructorInfo ctor = vectorType.GetConstructor(InstanceFlags, null,
                    new[] { typeof(float), typeof(float), typeof(float) }, null);
                if (ctor == null || !vectorType.IsValueType)
                    return null;
                DynamicMethod method = new DynamicMethod("SDSTI_BoxVector3", typeof(object),
                    new[] { typeof(float), typeof(float), typeof(float) }, typeof(Plugin), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Newobj, ctor);
                il.Emit(OpCodes.Box, vectorType);
                il.Emit(OpCodes.Ret);
                return (Func<float, float, float, object>)method.CreateDelegate(typeof(Func<float, float, float, object>));
            }
            catch (Exception ex)
            {
                Log("Could not create the game-thread Vector3 result boxer: " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static MethodInfo CreateTypedRotationHelperPrefix(MethodInfo target)
        {
            try
            {
                Type resultType = target.ReturnType;
                ParameterInfo[] targetParameters = target.GetParameters();
                if (target.IsStatic || resultType == typeof(void) || resultType.IsByRef || resultType.IsPointer ||
                    resultType.ContainsGenericParameters || targetParameters.Length != 1 ||
                    targetParameters[0].ParameterType.IsByRef || targetParameters[0].ParameterType.IsPointer)
                    return null;

                int sequence = Interlocked.Increment(ref _dynamicPrefixSequence);
                Type shipStateType = targetParameters[0].ParameterType;
                DynamicMethod method = new DynamicMethod("SDSTI_RotationHelperPrefix_" + sequence, typeof(bool),
                    new[] { typeof(object), shipStateType, resultType.MakeByRefType() }, typeof(Plugin), true);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__0");
                method.DefineParameter(3, ParameterAttributes.None, "__result");

                MethodInfo bridge = typeof(Plugin).GetMethod("TryGetPreparedRotationForce", StaticFlags);
                MethodInfo guard = typeof(Plugin).GetMethod("IsPreparedParallelBatchActive", StaticFlags);
                if (bridge == null || guard == null)
                    return null;

                ILGenerator il = method.GetILGenerator();
                LocalBuilder boxedResult = il.DeclareLocal(typeof(object));
                Label runOriginal = il.DefineLabel();
                il.Emit(OpCodes.Call, guard);
                il.Emit(OpCodes.Brfalse_S, runOriginal);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                if (shipStateType.IsValueType)
                    il.Emit(OpCodes.Box, shipStateType);
                il.Emit(OpCodes.Ldloca_S, boxedResult);
                il.Emit(OpCodes.Call, bridge);
                il.Emit(OpCodes.Brfalse_S, runOriginal);

                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, boxedResult);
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
                return method;
            }
            catch (Exception ex)
            {
                Log("Could not generate a typed CalculateShipRotationForce prefix: " + ex.GetBaseException().Message);
                return null;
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
                _harmonyPatchInfoGetter = CreateHarmonyPatchInfoGetter(_getHarmonyPatchInfo);
                return true;
            }
            return false;
        }

        private static Func<MethodBase, object> CreateHarmonyPatchInfoGetter(MethodInfo target)
        {
            try
            {
                if (target == null || !target.IsStatic || target.GetParameters().Length != 1 ||
                    target.GetParameters()[0].ParameterType != typeof(MethodBase) || target.ReturnType == typeof(void) ||
                    target.ReturnType.IsValueType)
                    return null;

                int sequence = Interlocked.Increment(ref _dynamicPrefixSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_GetHarmonyPatchInfo_" + sequence, typeof(object),
                    new[] { typeof(MethodBase) }, typeof(Plugin), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                return (Func<MethodBase, object>)method.CreateDelegate(typeof(Func<MethodBase, object>));
            }
            catch (Exception ex)
            {
                Log("Could not emit the direct Harmony patch-info getter; reflection fallback will be used. " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static void EnsurePatchInfoAccessors(Type patchInfoType)
        {
            if (_patchInfoAccessType == patchInfoType && _patchInfoGroupProperties != null && _patchInfoGroupFields != null)
                return;

            PropertyInfo[] properties = new PropertyInfo[HarmonyPatchGroups.Length];
            FieldInfo[] fields = new FieldInfo[HarmonyPatchGroups.Length];
            Func<object, object>[] getters = new Func<object, object>[HarmonyPatchGroups.Length];
            for (int i = 0; i < HarmonyPatchGroups.Length; i++)
            {
                properties[i] = patchInfoType.GetProperty(HarmonyPatchGroups[i], InstanceFlags);
                fields[i] = patchInfoType.GetField(HarmonyPatchGroups[i], InstanceFlags);
                if (properties[i] != null)
                    getters[i] = CreateObjectMethodGetter(properties[i].GetGetMethod(true));
                else if (fields[i] != null)
                    getters[i] = CreateObjectFieldGetter(fields[i]);
            }
            _patchInfoAccessType = patchInfoType;
            _patchInfoGroupProperties = properties;
            _patchInfoGroupFields = fields;
            _patchInfoGroupGetters = getters;
        }

        private static PatchOwnerAccess GetPatchOwnerAccess(Type patchType)
        {
            PatchOwnerAccess access;
            if (PatchOwnerAccessors.TryGetValue(patchType, out access))
                return access;

            PropertyInfo property = patchType.GetProperty("owner", InstanceFlags) ?? patchType.GetProperty("Owner", InstanceFlags);
            FieldInfo field = patchType.GetField("owner", InstanceFlags) ?? patchType.GetField("Owner", InstanceFlags);
            Func<object, object> getter = property != null
                ? CreateObjectMethodGetter(property.GetGetMethod(true))
                : (field != null ? CreateObjectFieldGetter(field) : null);
            access = new PatchOwnerAccess(property, field, getter);
            PatchOwnerAccessors[patchType] = access;
            return access;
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

        private static MethodInfo DynamicPrefixFactory(MethodBase original) { return GetDynamicPatch(DynamicPrefixMethods, original); }
        private static MethodInfo DynamicPostfixFactory(MethodBase original) { return GetDynamicPatch(DynamicPostfixMethods, original); }
        private static MethodInfo DynamicTranspilerFactory(MethodBase original) { return GetDynamicPatch(DynamicTranspilerMethods, original); }
        private static MethodInfo DynamicFinalizerFactory(MethodBase original) { return GetDynamicPatch(DynamicFinalizerMethods, original); }

        private static MethodInfo PreparePatchMethod(MethodBase original, MethodInfo patch, Dictionary<MethodBase, MethodInfo> methods, string factoryName)
        {
            if (patch == null || !(patch is DynamicMethod))
                return patch;
            if (original == null)
                throw new ArgumentNullException("original", "A dynamic Harmony patch requires its original target method.");

            lock (DynamicPatchGate)
                methods[original] = patch;

            MethodInfo factory = typeof(Plugin).GetMethod(factoryName, StaticFlags);
            if (factory == null || !factory.IsStatic || factory.ReturnType != typeof(MethodInfo))
                throw new MissingMethodException("Harmony dynamic patch factory was not found: " + factoryName);
            return factory;
        }

        private static bool ApplyPatch(MethodBase original, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler, MethodInfo finalizer)
        {
            prefix = PreparePatchMethod(original, prefix, DynamicPrefixMethods, "DynamicPrefixFactory");
            postfix = PreparePatchMethod(original, postfix, DynamicPostfixMethods, "DynamicPostfixFactory");
            transpiler = PreparePatchMethod(original, transpiler, DynamicTranspilerMethods, "DynamicTranspilerFactory");
            finalizer = PreparePatchMethod(original, finalizer, DynamicFinalizerMethods, "DynamicFinalizerFactory");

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
            // ComputePhysicsForces and ComputeRotation are never replaced. Their
            // Harmony chains continue to run on the game thread. The only body we
            // can substitute is CalculateShipRotationForce, so third-party patches
            // on that helper or on scheduling boundaries force synchronous fallback.
            if (_getHarmonyPatchInfo == null || _harmonyPatchInfoGetter == null ||
                _calculateShipRotationForceMethod == null || _rootListGetterTarget == null ||
                _shipBatchTarget == null || _trackedRootUpdateTarget == null || _shipServerUpdateTarget == null)
            {
                LogCompatibilityWarning("Direct Harmony inspection or a required rotation/scheduling method is unavailable; using original synchronous ship rotation.");
                return false;
            }

            if (HasForeignHarmonyPatches(_calculateShipRotationForceMethod) ||
                HasForeignHarmonyPatches(_computePhysicsForces) ||
                HasForeignHarmonyPatches(_computeRotationMethod) ||
                HasForeignHarmonyPatches(_rootListGetterTarget) ||
                HasForeignHarmonyPatches(_shipBatchTarget) ||
                HasForeignHarmonyPatches(_trackedRootUpdateTarget) ||
                HasForeignHarmonyPatches(_shipServerUpdateTarget) ||
                HasForeignHarmonyPatches(_shipServerRigidbodyUpdateTarget))
            {
                LogCompatibilityWarning("A third-party mod patches the ship-physics calculation chain or a scheduling boundary. This batch uses the original rotation helper to preserve that mod's behaviour.");
                return false;
            }

            if (_rotationSnapshotTargets == null || _rotationSnapshotTargets.Length == 0)
            {
                LogCompatibilityWarning("Rotation snapshot dependency inspection is unavailable; using the original synchronous helper.");
                return false;
            }
            for (int i = 0; i < _rotationSnapshotTargets.Length; i++)
            {
                if (HasForeignHarmonyPatches(_rotationSnapshotTargets[i]))
                {
                    LogCompatibilityWarning("A third-party mod patches a ShipRotation snapshot dependency. This batch uses the original helper to preserve that mod's behaviour.");
                    return false;
                }
            }

            if (!_physicsWorkerModeLogged)
            {
                _physicsWorkerModeLogged = true;
                Log("Detached rotation-part worker mode enabled. ComputePhysicsForces, ComputeRotation and third-party hooks on those methods remain intact on the server thread.");
            }
            return true;
        }

        private static bool HasForeignHarmonyPatches(MethodBase target)
        {
            if (_getHarmonyPatchInfo == null || target == null)
                return true;

            object patchInfo;
            try
            {
                patchInfo = _harmonyPatchInfoGetter != null
                    ? _harmonyPatchInfoGetter(target)
                    : _getHarmonyPatchInfo.Invoke(null, new object[] { target });
            }
            catch
            {
                return true;
            }
            if (patchInfo == null)
                return false;

            try
            {
                EnsurePatchInfoAccessors(patchInfo.GetType());
                for (int g = 0; g < HarmonyPatchGroups.Length; g++)
                {
                    PropertyInfo property = _patchInfoGroupProperties[g];
                    FieldInfo field = _patchInfoGroupFields[g];
                    Func<object, object> getter = _patchInfoGroupGetters[g];
                    object collection = getter != null ? getter(patchInfo) :
                        (property != null ? property.GetValue(patchInfo, null) : (field != null ? field.GetValue(patchInfo) : null));
                    if (collection == null)
                        continue;

                    IEnumerable patches = collection as IEnumerable;
                    object[] patchSnapshot;
                    if (patches == null || !TryCreateRootShipSnapshot(patches, out patchSnapshot))
                        return true;

                    for (int i = 0; i < patchSnapshot.Length; i++)
                    {
                        object patch = patchSnapshot[i];
                        if (patch == null)
                            continue;
                        PatchOwnerAccess ownerAccess = GetPatchOwnerAccess(patch.GetType());
                        object owner = ownerAccess.Getter != null ? ownerAccess.Getter(patch) :
                            (ownerAccess.Property != null ? ownerAccess.Property.GetValue(patch, null) :
                            (ownerAccess.Field != null ? ownerAccess.Field.GetValue(patch) : null));
                        string ownerName = owner as string;
                        if (!String.Equals(ownerName, "StellarDrive.ServerThreadIntegration", StringComparison.Ordinal))
                            return true;
                    }
                }
            }
            catch
            {
                // Patch lists can change while plugins are loading/unloading. Fail
                // closed rather than allowing collection mutation to escape the hook.
                return true;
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

        private void ReportStats()
        {
            NetworkCache.ReportStats(Log);
            long queued = Interlocked.Exchange(ref _jobsQueued, 0);
            long applied = Interlocked.Exchange(ref _jobsApplied, 0);
            long fallbacks = Interlocked.Exchange(ref _jobsFallback, 0);
            long failures = Interlocked.Exchange(ref _jobsFailed, 0);
            long smallSnapshots = Interlocked.Exchange(ref _jobsSkippedSingleShip, 0);
            long computeTicks = Interlocked.Exchange(ref _workerComputeTicks, 0);
            long waitTicks = Interlocked.Exchange(ref _mainWaitTicks, 0);
            long nonFiniteResults = Interlocked.Exchange(ref _nonFiniteWorkerResults, 0);
            long nonFiniteInputs = Interlocked.Exchange(ref _nonFinitePhysicsInputs, 0);
            long mutationSkips = Interlocked.Exchange(ref _snapshotMutationSkips, 0);
            long cooldownSkips = Interlocked.Exchange(ref _workerCooldownSkips, 0);

            if (queued == 0 && applied == 0 && fallbacks == 0 && failures == 0 && smallSnapshots == 0 && nonFiniteResults == 0 && nonFiniteInputs == 0 && mutationSkips == 0 && cooldownSkips == 0)
                return;

            double computeMs = computeTicks * 1000.0 / Stopwatch.Frequency;
            double waitMs = waitTicks * 1000.0 / Stopwatch.Frequency;
            LoggerInstance.Msg("Ship rotation jobs (last 600 updates): queued=" + queued + ", worker results applied=" + applied + ", synchronous fallbacks=" + fallbacks + ", worker failures=" + failures + ", non-finite worker results rejected=" + nonFiniteResults + ", non-finite snapshot inputs rejected=" + nonFiniteInputs + ", per-ship collection mutation skips=" + mutationSkips + ", per-ship worker cooldown skips=" + cooldownSkips + ", loaded-root batches below parallel threshold=" + smallSnapshots + ", summed worker compute=" + computeMs.ToString("F2") + "ms, main-thread wait=" + waitMs.ToString("F2") + "ms.");
            if (nonFiniteResults > 0)
                LoggerInstance.Msg("[WARNING] Rejected " + nonFiniteResults + " non-finite ship rotation worker result(s); the game's original synchronous calculation was used for those ships.");

            for (int i = 1; i <= _shipWorkers.WorkerCount; i++)
            {
                long workerJobs = Interlocked.Exchange(ref _workerJobs[i], 0);
                long workerTicks = Interlocked.Exchange(ref _workerComputeTicksById[i], 0);
                int threadId = Volatile.Read(ref _workerThreadIds[i]);
                double workerMs = workerTicks * 1000.0 / Stopwatch.Frequency;
                LoggerInstance.Msg("Worker " + i + ": threadId=" + threadId + ", jobs=" + workerJobs + ", compute=" + workerMs.ToString("F2") + "ms.");
            }
        }

        private static void LogSnapshotSkipOnce(Exception error)
        {
            int detail = Interlocked.Increment(ref _snapshotFailureDetailsLogged);
            if (detail <= 4)
                Log("Skipped one ship's parallel snapshot after a transient join/topology read failure; other ships remain eligible. Cause: " +
                    error.GetType().FullName + ": " + error.Message);
        }

        private static void LogWorkerFailureOnce(Exception error)
        {
            int detail = Interlocked.Increment(ref _workerFailureDetailsLogged);
            if (detail <= 5 && error != null)
            {
                string stack = error.StackTrace ?? String.Empty;
                if (stack.Length > 1200) stack = stack.Substring(0, 1200);
                Log("Worker ShipRotation numeric calculation failed; this ship is temporarily returned to synchronous physics. Exception: " +
                    error.GetType().FullName + ": " + error.Message + (stack.Length == 0 ? String.Empty : " | Stack: " + stack));
            }
        }

        private static bool IsWorkerCoolingDown(object newtonian)
        {
            if (newtonian == null) return false;
            WorkerFailureCooldown cooldown;
            return WorkerFailureCooldowns.TryGetValue(newtonian, out cooldown) &&
                Stopwatch.GetTimestamp() < Interlocked.Read(ref cooldown.RetryAfterTimestamp);
        }

        private static void MarkWorkerFailure(object newtonian)
        {
            if (newtonian == null) return;
            WorkerFailureCooldown cooldown = WorkerFailureCooldowns.GetValue(newtonian, delegate(object ignored) { return new WorkerFailureCooldown(); });
            // Keep the per-ship circuit breaker short and bounded. The previous
            // linear 3s..30s backoff could leave otherwise healthy ships on the
            // synchronous path for a long time after a transient worker exception.
            // Retry after 1s, 2s, then at most 4s; a successful applied result resets it.
            int failures = Interlocked.Increment(ref cooldown.Failures);
            long seconds = failures <= 1 ? 1L : (failures == 2 ? 2L : 4L);
            Interlocked.Exchange(ref cooldown.RetryAfterTimestamp, Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency);
        }

        private static void ClearWorkerFailureCooldown(object newtonian)
        {
            if (newtonian == null) return;
            WorkerFailureCooldown cooldown;
            if (WorkerFailureCooldowns.TryGetValue(newtonian, out cooldown))
            {
                Interlocked.Exchange(ref cooldown.Failures, 0);
                Interlocked.Exchange(ref cooldown.RetryAfterTimestamp, 0L);
            }
        }

        private sealed class WorkerFailureCooldown
        {
            internal int Failures;
            internal long RetryAfterTimestamp;
        }

        private static void Log(string message)
        {
            if (_instance != null)
                _instance.LoggerInstance.Msg(message);
        }

        private sealed class PatchOwnerAccess
        {
            internal readonly PropertyInfo Property;
            internal readonly FieldInfo Field;
            internal readonly Func<object, object> Getter;

            internal PatchOwnerAccess(PropertyInfo property, FieldInfo field, Func<object, object> getter)
            {
                Property = property;
                Field = field;
                Getter = getter;
            }
        }

        private sealed class RootRotationSnapshotGroup
        {
            internal readonly object RotationInstance;
            internal readonly RotationShipSnapshot[] Ships;

            internal RootRotationSnapshotGroup(object rotationInstance, RotationShipSnapshot[] ships)
            {
                RotationInstance = rotationInstance;
                Ships = ships;
            }
        }

        private sealed class BatchState
        {
            internal readonly Dictionary<long, RotationWorkGroup> PendingByShipId = new Dictionary<long, RotationWorkGroup>();
            internal readonly List<RotationWorkItem> All = new List<RotationWorkItem>(64);
            internal bool Prepared;
            internal bool ParallelAllowed;
            internal float DeltaTime;

            internal void Reset(float deltaTime)
            {
                PendingByShipId.Clear();
                All.Clear();
                Prepared = false;
                ParallelAllowed = false;
                DeltaTime = deltaTime;
            }
        }

        private sealed class RotationWorkGroup
        {
            internal readonly object RotationInstance;
            internal readonly long ShipId;
            internal readonly List<RotationWorkItem> Items;

            internal RotationWorkGroup(object rotationInstance, long shipId, int capacity)
            {
                RotationInstance = rotationInstance;
                ShipId = shipId;
                Items = new List<RotationWorkItem>(capacity);
            }
        }

        private sealed class RotationWorkItem
        {
            internal const int Queued = 0;
            internal const int Running = 1;
            internal const int Completed = 2;
            internal const int Cancelled = 3;

            // Only immutable numeric arrays are read on workers. Snapshot contains
            // no references to the game, Unity or any third-party mod object.
            internal readonly RotationSnapshot Snapshot;
            internal readonly int Start;
            internal readonly int Count;
            internal RotationVector3[] Results;
            internal Exception Error;
            private readonly object _completionSync = new object();
            private ManualResetEvent _completion;
            private int _state;
            private int _disposed;

            internal int State { get { return Volatile.Read(ref _state); } }

            internal RotationWorkItem(RotationSnapshot snapshot, int start, int count)
            {
                Snapshot = snapshot;
                Start = start;
                Count = count;
                _state = Queued;
            }

            internal bool TryStart() { return Interlocked.CompareExchange(ref _state, Running, Queued) == Queued; }
            internal bool TryCancelQueued() { return Interlocked.CompareExchange(ref _state, Cancelled, Queued) == Queued; }

            internal void Complete()
            {
                lock (_completionSync)
                {
                    Volatile.Write(ref _state, Completed);
                    if (_completion != null) _completion.Set();
                }
            }

            internal void DisposeAfterCompletion()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                if (State == Queued) TryCancelQueued();
                // Do not wait for a running item here. Workers own only their
                // detached snapshot and can safely finish after the batch closes.
                if (State == Running) return;
                lock (_completionSync)
                {
                    if (_completion != null)
                    {
                        _completion.Dispose();
                        _completion = null;
                    }
                }
            }
        }

        private sealed class WorkerPool : IDisposable
        {
            private readonly BlockingCollection<RotationWorkItem> _queue;
            private readonly Thread[] _threads;
            private bool _disposed;

            internal int WorkerCount { get { return _threads.Length; } }

            internal WorkerPool(int requestedWorkers)
            {
                // Build-time worker count is intentionally not clamped to CPU count.
                // The 256 ceiling protects against accidental unbounded thread creation.
                // Thread creation can still fail due to host limits; those failures are
                // contained and the affected work simply uses the game's sync path.
                int count = Math.Max(1, Math.Min(requestedWorkers, 256));
                int queueCapacity = Math.Max(4096, count * 64);
                _queue = new BlockingCollection<RotationWorkItem>(new ConcurrentQueue<RotationWorkItem>(), queueCapacity);
                List<Thread> started = new List<Thread>(count);
                int startupFailures = 0;

                for (int i = 0; i < count; i++)
                {
                    int workerId = started.Count + 1;
                    try
                    {
                        Thread thread = new Thread(delegate() { WorkerLoop(workerId); });
                        thread.IsBackground = true;
                        thread.Name = "StellarDrive Ship Rotation " + workerId;
                        thread.Priority = ThreadPriority.Normal;
                        thread.Start();
                        started.Add(thread);
                    }
                    catch (Exception ex)
                    {
                        startupFailures++;
                        if (startupFailures <= 3)
                            Log("Could not start ship-rotation worker " + workerId + ": " + ex.GetBaseException().Message);
                    }
                }

                _threads = started.ToArray();
                if (startupFailures > 3)
                    Log("Additional worker startup failures suppressed: " + (startupFailures - 3) + ".");
                if (_threads.Length == 0)
                    Log("No ship-rotation workers could be started. Ship physics will use the original synchronous path.");
            }

            internal bool TryEnqueue(RotationWorkItem item)
            {
                return !_disposed && _threads.Length > 0 && _queue.TryAdd(item);
            }

            private void WorkerLoop(int workerId)
            {
                Volatile.Write(ref _workerThreadIds[workerId], Thread.CurrentThread.ManagedThreadId);
                foreach (RotationWorkItem item in _queue.GetConsumingEnumerable())
                {
                    if (!item.TryStart())
                        continue;

                    long computeStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        // Pure numeric operation only: no Ship/State/Unity objects,
                        // providers, force models or live collections are touched here.
                        RotationVector3[] results = item.Snapshot.CalculateRange(item.Start, item.Count);
                        for (int resultIndex = 0; resultIndex < results.Length; resultIndex++)
                        {
                            if (!RotationVector3.IsFinite(results[resultIndex]))
                                throw new NonFiniteRotationDataException("Ship rotation worker produced a non-finite per-part torque.");
                        }
                        item.Results = results;
                    }
                    catch (Exception ex)
                    {
                        item.Error = ex.GetBaseException();
                        if (item.Error is NonFiniteRotationDataException)
                            Interlocked.Increment(ref _nonFiniteWorkerResults);
                    }
                    finally
                    {
                        long elapsed = Stopwatch.GetTimestamp() - computeStarted;
                        Interlocked.Add(ref _workerComputeTicks, elapsed);
                        Interlocked.Increment(ref _workerJobs[workerId]);
                        Interlocked.Add(ref _workerComputeTicksById[workerId], elapsed);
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
