using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using MelonLoader;

[assembly: MelonInfo(typeof(StellarDrive.ServerThreadIntegration.Plugin), "Stellar Drive Server Thread Integration", "1.4.0", "StellarDriveServerThreadIntegration")]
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
        private static WorkerPool _shipWorkers;

        private static MethodInfo _computePhysicsForces;
        private static MethodInfo _setRootPhysicsStateServer;
        private static MethodInfo _applyForces;
        private static MethodInfo _trackedGetEffectiveFlightOrientation;
        private static FieldInfo _networkStateField;
        private static FieldInfo _shipRigidbodyField;
        private static FieldInfo _massStateField;
        private static FieldInfo _newtonianPhysicsField;
        private static FieldInfo _wasWarpingField;
        private static FieldInfo _trackedShipPhysicsField;
        private static FieldInfo _previousFlightOrientationField;
        private static PropertyInfo _loadedRootShipsProperty;
        private static PropertyInfo _isWarpingProperty;
        private static Type _physicsPropertiesType;

        private static bool _shipBatchPatchInstalled;
        private static bool _shipRootPatchInstalled;
        private static bool _shipListPatchInstalled;
        private static bool _serverThreadPatchInstalled;
        private static bool _tuningPatchInstalled;
        private static bool _reflectionReady;
        private static bool _loadHandlerAttached;
        private static bool _reportedShipPatchFailure;
        private static bool _reportedJobUtilityMissing;
        private static int _retryCounter;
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

        public override void OnInitializeMelon()
        {
            _instance = this;
            _shipWorkers = new WorkerPool(BuildSettings.ShipPhysicsWorkers);
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            _loadHandlerAttached = true;

            LoggerInstance.Msg("Server Thread Integration 1.4.0 starting.");
            LoggerInstance.Msg("Allocation: ship force workers=" + _shipWorkers.WorkerCount + ", DedicatedServer helper workers=" + BuildSettings.ServerHelperWorkers + ", Unity Job System workers=" + BuildSettings.UnityJobWorkers + ".");
            LoggerInstance.Msg("Parallel stage: root-ship Newtonian force calculations. Rigidbody access, force application, joint updates and PhysX remain on the server thread.");
            TryInstallFromLoadedAssemblies();
            ConfigureUnityJobWorkers();
        }

        public override void OnUpdate()
        {
            if (!_shipBatchPatchInstalled || !_shipRootPatchInstalled || !_shipListPatchInstalled || !_serverThreadPatchInstalled || !_tuningPatchInstalled)
            {
                _retryCounter++;
                if (_retryCounter >= RetryFrames)
                {
                    _retryCounter = 0;
                    TryInstallFromLoadedAssemblies();
                    ConfigureUnityJobWorkers();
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
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                Type updaterType = null;
                Type shipServerPhysicsType = null;
                Type trackedShipType = null;
                Type shipsTrackerType = null;
                Assembly dedicatedServerAssembly = null;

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
                    else if (name != null && name.StartsWith("DedicatedServer", StringComparison.OrdinalIgnoreCase))
                        dedicatedServerAssembly = assembly;
                }

                if (_harmony == null && !CreateHarmony())
                    return;

                if (shipServerPhysicsType != null && trackedShipType != null && shipsTrackerType != null)
                    PrepareShipPhysicsReflection(shipServerPhysicsType, trackedShipType, shipsTrackerType);

                if (!_shipRootPatchInstalled && shipServerPhysicsType != null)
                    InstallShipRootPatch(shipServerPhysicsType);

                if (!_shipListPatchInstalled && shipsTrackerType != null)
                    InstallShipListPatch(shipsTrackerType);

                if (!_shipBatchPatchInstalled && updaterType != null)
                    InstallShipBatchPatch(updaterType);

                if (dedicatedServerAssembly != null)
                    InstallDedicatedServerPatches(dedicatedServerAssembly);

                ConfigureUnityJobWorkers();
            }
            catch (Exception ex)
            {
                Log("Hook discovery failed: " + ex.GetBaseException().Message);
            }
        }

        private static bool PrepareShipPhysicsReflection(Type serverPhysicsType, Type trackedShipType, Type shipsTrackerType)
        {
            _networkStateField = FindField(serverPhysicsType, "_networkState");
            _shipRigidbodyField = FindField(serverPhysicsType, "_shipRigidbody");
            _massStateField = FindField(serverPhysicsType, "_massState");
            _newtonianPhysicsField = FindField(serverPhysicsType, "_newtonianPhysics");
            _wasWarpingField = FindField(serverPhysicsType, "_wasWarping");
            _trackedShipPhysicsField = FindField(trackedShipType, "_shipServerPhysics");
            _previousFlightOrientationField = FindField(trackedShipType, "_previousFlightOrientation");
            _trackedGetEffectiveFlightOrientation = FindMethod(trackedShipType, "GetEffectiveFlightOrientation", 0, true);
            _loadedRootShipsProperty = FindProperty(shipsTrackerType, "LoadedRootShips");
            _isWarpingProperty = FindProperty(serverPhysicsType, "IsWarping");

            if (_networkStateField == null || _shipRigidbodyField == null || _massStateField == null ||
                _newtonianPhysicsField == null || _wasWarpingField == null || _trackedShipPhysicsField == null || _previousFlightOrientationField == null ||
                _trackedGetEffectiveFlightOrientation == null || _loadedRootShipsProperty == null || _isWarpingProperty == null)
            {
                _reflectionReady = false;
                return false;
            }

            Type shipRigidbodyType = _shipRigidbodyField.FieldType;
            Type newtonianType = _newtonianPhysicsField.FieldType;
            _physicsPropertiesType = serverPhysicsType.Assembly.GetType("Ships.Physics.Model.ShipPhysicsCalculationProperties", false, false);
            if (_physicsPropertiesType == null)
            {
                _reflectionReady = false;
                return false;
            }

            _computePhysicsForces = FindMethod(newtonianType, "ComputePhysicsForces", 2, true);
            _setRootPhysicsStateServer = FindMethod(shipRigidbodyType, "SetRootPhysicsStateServer", 1, true);
            _applyForces = FindMethod(shipRigidbodyType, "ApplyForces", 1, true);
            _reflectionReady = _computePhysicsForces != null && _setRootPhysicsStateServer != null && _applyForces != null;
            return _reflectionReady;
        }

        private static void InstallShipRootPatch(Type serverPhysicsType)
        {
            try
            {
                Type trackedShipType = serverPhysicsType.Assembly.GetType("Ships.TrackedShipServer", false, false);
                MethodInfo target = trackedShipType == null ? null : FindMethod(trackedShipType, "UpdateRootPhysics", 1, true);
                MethodInfo prefix = typeof(Plugin).GetMethod("ApplyPreparedShipPhysics", StaticFlags);
                if (target == null || prefix == null || !_reflectionReady)
                {
                    Log("Ship root physics target or reflection layout was not found; original ship physics remains untouched.");
                    return;
                }

                if (ApplyPatch(target, prefix, null, null, null))
                {
                    _shipRootPatchInstalled = true;
                    Log("Hooked TrackedShipServer.UpdateRootPhysics: prepared force results are consumed at the original root-ship update point.");
                }
            }
            catch (Exception ex)
            {
                Log("Could not install root ship physics hook: " + ex.GetBaseException().Message);
            }
        }

        private static void InstallShipListPatch(Type shipsTrackerType)
        {
            try
            {
                MethodInfo getter = _loadedRootShipsProperty == null ? null : _loadedRootShipsProperty.GetGetMethod(true);
                MethodInfo postfix = typeof(Plugin).GetMethod("PrepareRootShipJobsAfterFetch", StaticFlags);
                if (getter == null || postfix == null)
                {
                    Log("LoadedRootShips getter was not found; no ship jobs were queued.");
                    return;
                }

                if (ApplyPatch(getter, null, postfix, null, null))
                {
                    _shipListPatchInstalled = true;
                    Log("Hooked ShipsServerTracker.LoadedRootShips. Root ships are snapshotted after the server's boarding/collider pre-update and queued together.");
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
                MethodInfo prefix = typeof(Plugin).GetMethod("BeginShipPhysicsBatch", StaticFlags);
                MethodInfo postfix = typeof(Plugin).GetMethod("FinishShipPhysicsBatch", StaticFlags);
                MethodInfo finalizer = typeof(Plugin).GetMethod("ShipPhysicsBatchFinalizer", StaticFlags);
                if (target == null || prefix == null || postfix == null || finalizer == null)
                {
                    Log("World physics batch target was not found; ship force calculations remain on the main thread.");
                    return;
                }

                if (ApplyPatch(target, prefix, postfix, null, finalizer))
                {
                    _shipBatchPatchInstalled = true;
                    Log("Hooked WorldPhysicsServerUpdater.UpdateShipsPhysics. The game's original root-ship and joint ordering is retained.");
                }
            }
            catch (Exception ex)
            {
                Log("Could not install world physics batch hook: " + ex.GetBaseException().Message);
            }
        }

        private static void InstallDedicatedServerPatches(Assembly assembly)
        {
            Type threadsType = assembly.GetType("DedicatedServer.Threads", false, false);
            if (!_serverThreadPatchInstalled && threadsType != null)
            {
                MethodInfo wanted = FindMethod(threadsType, "Wanted", 0, false);
                MethodInfo prefix = typeof(Plugin).GetMethod("ForceServerHelperCount", StaticFlags);
                if (wanted != null && prefix != null && ApplyPatch(wanted, prefix, null, null, null))
                {
                    _serverThreadPatchInstalled = true;
                    Log("DedicatedServer.Threads.Wanted is configured to " + BuildSettings.ServerHelperWorkers + " helper worker(s).");
                }
            }

            if (!_tuningPatchInstalled)
            {
                Type tuningType = assembly.GetType("DedicatedServer.Tuning", false, false);
                MethodInfo apply = tuningType == null ? null : FindMethod(tuningType, "Apply", 0, false);
                MethodInfo postfix = typeof(Plugin).GetMethod("AfterServerTuning", StaticFlags);
                if (apply != null && postfix != null && ApplyPatch(apply, null, postfix, null, null))
                {
                    _tuningPatchInstalled = true;
                    Log("DedicatedServer.Tuning.Apply is hooked; Unity worker settings are reapplied after the server tuning pass.");
                }
            }
        }

        private static void PrepareRootShipJobsAfterFetch(object __result)
        {
            BatchState batch = _currentBatch;
            if (batch == null || batch.Prepared || !_reflectionReady || _shipWorkers == null || __result == null)
                return;

            batch.Prepared = true;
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
                        if (serverPhysics == null)
                            continue;

                        if (Convert.ToBoolean(_isWarpingProperty.GetValue(serverPhysics, null)))
                            continue;

                        object orientation = _trackedGetEffectiveFlightOrientation.Invoke(trackedShip, null);
                        object newtonian = _newtonianPhysicsField.GetValue(serverPhysics);
                        object rigidbody = _shipRigidbodyField.GetValue(serverPhysics);
                        if (newtonian == null || rigidbody == null)
                            continue;

                        object properties = BuildPhysicsProperties(serverPhysics, orientation);
                        snapshots.Add(new ShipSnapshot(serverPhysics, newtonian, rigidbody, properties, orientation));
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        if (!_reportedShipPatchFailure)
                        {
                            _reportedShipPatchFailure = true;
                            Log("Could not snapshot a root ship for worker calculation; its original method will run. Cause: " + ex.GetBaseException().Message);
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
                    if (batch.PendingByPhysics.ContainsKey(snapshot.ServerPhysics))
                        continue;

                    PhysicsWorkItem item = new PhysicsWorkItem(snapshot.ServerPhysics, snapshot.NewtonianPhysics, snapshot.ShipRigidbody, snapshot.Properties, snapshot.Orientation, batch.DeltaTime);
                    if (!_shipWorkers.TryEnqueue(item))
                    {
                        Interlocked.Increment(ref _jobsFallback);
                        continue;
                    }

                    batch.PendingByPhysics.Add(snapshot.ServerPhysics, item);
                    batch.Pending.Add(item);
                    Interlocked.Increment(ref _jobsQueued);
                }
            }
            catch (Exception ex)
            {
                Log("Root-ship prequeue failed; unqueued ships will use the game's original main-thread path. Cause: " + ex.GetBaseException().Message);
            }
        }

        private static bool ApplyPreparedShipPhysics(object __instance)
        {
            BatchState batch = _currentBatch;
            if (batch == null || !batch.Prepared || __instance == null)
                return true;

            object serverPhysics = _trackedShipPhysicsField.GetValue(__instance);
            PhysicsWorkItem item;
            if (serverPhysics == null || !batch.PendingByPhysics.TryGetValue(serverPhysics, out item))
                return true;

            batch.PendingByPhysics.Remove(serverPhysics);
            Stopwatch waitTimer = Stopwatch.StartNew();
            item.Completed.Wait();
            waitTimer.Stop();
            Interlocked.Add(ref _mainWaitTicks, waitTimer.ElapsedTicks);

            bool forceApplicationStarted = false;
            try
            {
                if (Convert.ToBoolean(_isWarpingProperty.GetValue(serverPhysics, null)))
                {
                    Interlocked.Increment(ref _jobsFallback);
                    return true;
                }

                object result = item.Result;
                if (item.Error != null || result == null)
                {
                    Interlocked.Increment(ref _jobsFallback);
                    result = _computePhysicsForces.Invoke(item.NewtonianPhysics, new object[] { item.Properties, item.DeltaTime });
                }

                _setRootPhysicsStateServer.Invoke(item.ShipRigidbody, new[] { item.Properties });
                forceApplicationStarted = true;
                _applyForces.Invoke(item.ShipRigidbody, new[] { result });
                _wasWarpingField.SetValue(serverPhysics, false);
                _previousFlightOrientationField.SetValue(__instance, item.Orientation);
                Interlocked.Increment(ref _jobsApplied);
                return false;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _jobsFailed);
                Log("Prepared force application failed: " + ex.GetBaseException().Message + (forceApplicationStarted ? ". Skipping original to avoid applying forces twice." : ". Falling back to the original game method."));
                return !forceApplicationStarted;
            }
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
            for (int i = 0; i < batch.Pending.Count; i++)
            {
                PhysicsWorkItem item = batch.Pending[i];
                if (!item.Completed.IsSet)
                    item.Completed.Wait();
                item.Completed.Dispose();
            }

            batch.PendingByPhysics.Clear();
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

        private static bool ForceServerHelperCount(ref int __result)
        {
            __result = BuildSettings.ServerHelperWorkers;
            Type threadsType = FindLoadedType("DedicatedServer.Threads");
            if (threadsType != null)
            {
                try
                {
                    FieldInfo wanted = FindField(threadsType, "_want", false);
                    if (wanted != null && wanted.FieldType == typeof(int))
                        wanted.SetValue(null, BuildSettings.ServerHelperWorkers);
                    FieldInfo wantedText = FindField(threadsType, "_wantText", false);
                    if (wantedText != null && wantedText.FieldType == typeof(string))
                        wantedText.SetValue(null, BuildSettings.ServerHelperWorkers.ToString());
                }
                catch
                {
                }
            }
            return false;
        }

        private static void AfterServerTuning()
        {
            ConfigureUnityJobWorkers();
        }

        private static void ConfigureUnityJobWorkers()
        {
            try
            {
                Type jobsUtility = FindLoadedType("Unity.Jobs.LowLevel.Unsafe.JobsUtility");
                if (jobsUtility == null)
                {
                    if (!_reportedJobUtilityMissing)
                    {
                        _reportedJobUtilityMissing = true;
                        Log("Unity JobsUtility is not loaded yet; worker setting will be retried.");
                    }
                    return;
                }

                MethodInfo getMaximum = jobsUtility.GetMethod("get_JobWorkerMaximumCount", StaticFlags);
                MethodInfo setCount = jobsUtility.GetMethod("set_JobWorkerCount", StaticFlags);
                MethodInfo getCount = jobsUtility.GetMethod("get_JobWorkerCount", StaticFlags);
                if (getMaximum == null || setCount == null || getCount == null)
                {
                    Log("Unity Job System worker accessors were not found; Unity's worker setting was left unchanged.");
                    return;
                }

                int maximum = Convert.ToInt32(getMaximum.Invoke(null, null));
                int desired = Math.Max(0, Math.Min(BuildSettings.UnityJobWorkers, maximum));
                setCount.Invoke(null, new object[] { desired });
                int actual = Convert.ToInt32(getCount.Invoke(null, null));
                Log("Unity Job System worker count requested=" + desired + ", actual=" + actual + ", maximum=" + maximum + ".");
            }
            catch (Exception ex)
            {
                Log("Unity Job System worker override failed: " + ex.GetBaseException().Message);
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
            return FindField(type, name, true);
        }

        private static FieldInfo FindField(Type type, string name, bool instance)
        {
            BindingFlags flags = (instance ? InstanceFlags : StaticFlags) | BindingFlags.DeclaredOnly;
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

        private static Type FindLoadedType(string fullName)
        {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                Type type = loaded[i].GetType(fullName, false, false);
                if (type != null)
                    return type;
            }
            return null;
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
            LoggerInstance.Msg("Ship force jobs (last 600 updates): queued=" + queued + ", applied=" + applied + ", main-thread fallback=" + fallbacks + ", failures=" + failures + ", single-root frames skipped=" + singleShip + ", summed worker compute=" + computeMs.ToString("F2") + "ms, main-thread wait=" + waitMs.ToString("F2") + "ms.");
        }

        private static void Log(string message)
        {
            if (_instance != null)
                _instance.LoggerInstance.Msg(message);
        }

        private sealed class BatchState
        {
            internal readonly Dictionary<object, PhysicsWorkItem> PendingByPhysics = new Dictionary<object, PhysicsWorkItem>(ReferenceComparer.Instance);
            internal readonly List<PhysicsWorkItem> Pending = new List<PhysicsWorkItem>(16);
            internal bool Prepared;
            internal float DeltaTime;

            internal BatchState(float deltaTime)
            {
                DeltaTime = deltaTime;
            }
        }

        private sealed class ShipSnapshot
        {
            internal readonly object ServerPhysics;
            internal readonly object NewtonianPhysics;
            internal readonly object ShipRigidbody;
            internal readonly object Properties;
            internal readonly object Orientation;

            internal ShipSnapshot(object serverPhysics, object newtonianPhysics, object shipRigidbody, object properties, object orientation)
            {
                ServerPhysics = serverPhysics;
                NewtonianPhysics = newtonianPhysics;
                ShipRigidbody = shipRigidbody;
                Properties = properties;
                Orientation = orientation;
            }

        }

        private sealed class PhysicsWorkItem
        {
            internal readonly object ServerPhysics;
            internal readonly object NewtonianPhysics;
            internal readonly object ShipRigidbody;
            internal readonly object Properties;
            internal readonly object Orientation;
            internal readonly float DeltaTime;
            internal readonly ManualResetEventSlim Completed = new ManualResetEventSlim(false);
            internal object Result;
            internal Exception Error;

            internal PhysicsWorkItem(object serverPhysics, object newtonianPhysics, object shipRigidbody, object properties, object orientation, float deltaTime)
            {
                ServerPhysics = serverPhysics;
                NewtonianPhysics = newtonianPhysics;
                ShipRigidbody = shipRigidbody;
                Properties = properties;
                Orientation = orientation;
                DeltaTime = deltaTime;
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
                int count = Math.Max(1, Math.Min(requestedWorkers, safeMaximum));
                _queue = new BlockingCollection<PhysicsWorkItem>(new ConcurrentQueue<PhysicsWorkItem>(), count * 64);
                _threads = new Thread[count];

                for (int i = 0; i < count; i++)
                {
                    int workerId = i + 1;
                    _threads[i] = new Thread(WorkerLoop);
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

            private void WorkerLoop()
            {
                foreach (PhysicsWorkItem item in _queue.GetConsumingEnumerable())
                {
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
                        item.Completed.Set();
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
