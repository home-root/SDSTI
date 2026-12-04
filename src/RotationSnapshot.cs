using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;

namespace StellarDrive.ServerThreadIntegration
{
    internal sealed class NonFiniteRotationDataException : InvalidOperationException
    {
        internal NonFiniteRotationDataException(string message) : base(message) { }
    }

    // Numeric-only input for one Ships.Interface IShipStateRead. No live game
    // collection, Ship object, Unity object or state object is used by workers.
    internal sealed class RotationSnapshot
    {
        internal readonly RotationPartSnapshot[] Parts;
        internal readonly int TotalParts;

        internal RotationSnapshot(RotationPartSnapshot[] parts)
        {
            Parts = parts;
            TotalParts = parts.Length;
        }

        internal RotationVector3[] CalculateRange(int start, int count)
        {
            if (start < 0 || count < 0 || start > Parts.Length)
                throw new ArgumentOutOfRangeException("start", "Rotation snapshot range is invalid.");
            int end = Math.Min(Parts.Length, start + count);
            RotationVector3[] results = new RotationVector3[end - start];
            for (int i = start; i < end; i++)
            {
                RotationPartSnapshot part = Parts[i];
                RotationVector3 torque = RotationMath.Rotate(part.LocalRotation, part.StrengthVector);
                torque = torque * part.Scale;
                if (!RotationVector3.IsFinite(torque))
                    throw new NonFiniteRotationDataException("Ship rotation torque calculation produced a non-finite value.");
                results[i - start] = torque;
            }
            return results;
        }
    }

    // This wrapper is created and consumed only on the server thread. ShipState
    // is a dictionary key; it is never read or dereferenced by a worker.
    internal sealed class RotationShipSnapshot
    {
        internal readonly long ShipId;
        internal readonly RotationSnapshot Snapshot;

        internal RotationShipSnapshot(long shipId, RotationSnapshot snapshot)
        {
            ShipId = shipId;
            Snapshot = snapshot;
        }
    }

    internal struct RotationPartSnapshot
    {
        internal readonly RotationQuaternion LocalRotation;
        internal readonly RotationVector3 StrengthVector;
        internal readonly float Scale;

        internal RotationPartSnapshot(RotationQuaternion localRotation, RotationVector3 strengthVector, float scale)
        {
            LocalRotation = localRotation;
            StrengthVector = strengthVector;
            Scale = scale;
        }
    }

    internal struct RotationVector3
    {
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Z;

        internal static RotationVector3 Zero { get { return new RotationVector3(0f, 0f, 0f); } }

        internal RotationVector3(float x, float y, float z)
        {
            X = x; Y = y; Z = z;
        }

        internal static bool IsFinite(RotationVector3 value)
        {
            return RotationMath.IsFinite(value.X) && RotationMath.IsFinite(value.Y) && RotationMath.IsFinite(value.Z);
        }

        public static RotationVector3 operator +(RotationVector3 a, RotationVector3 b)
        {
            return new RotationVector3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        }

        public static RotationVector3 operator *(RotationVector3 value, float scalar)
        {
            return new RotationVector3(value.X * scalar, value.Y * scalar, value.Z * scalar);
        }
    }

    internal struct RotationQuaternion
    {
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Z;
        internal readonly float W;

        internal RotationQuaternion(float x, float y, float z, float w)
        {
            X = x; Y = y; Z = z; W = w;
        }

        internal bool IsFinite
        {
            get
            {
                return RotationMath.IsFinite(X) && RotationMath.IsFinite(Y) &&
                    RotationMath.IsFinite(Z) && RotationMath.IsFinite(W);
            }
        }
    }

    internal static class RotationMath
    {
        internal static bool IsFinite(float value)
        {
            return !Single.IsNaN(value) && !Single.IsInfinity(value);
        }

        // Equivalent to UnityEngine.Quaternion * UnityEngine.Vector3. Implemented
        // over primitive floats so no Unity API is called from a worker thread.
        internal static RotationVector3 Rotate(RotationQuaternion q, RotationVector3 v)
        {
            if (!q.IsFinite || !RotationVector3.IsFinite(v))
                throw new NonFiniteRotationDataException("Rotation snapshot contains non-finite quaternion/vector data.");

            float num = q.X * 2f;
            float num2 = q.Y * 2f;
            float num3 = q.Z * 2f;
            float num4 = q.X * num;
            float num5 = q.Y * num2;
            float num6 = q.Z * num3;
            float num7 = q.X * num2;
            float num8 = q.X * num3;
            float num9 = q.Y * num3;
            float num10 = q.W * num;
            float num11 = q.W * num2;
            float num12 = q.W * num3;

            RotationVector3 result = new RotationVector3(
                (1f - (num5 + num6)) * v.X + (num7 - num12) * v.Y + (num8 + num11) * v.Z,
                (num7 + num12) * v.X + (1f - (num4 + num6)) * v.Y + (num9 - num10) * v.Z,
                (num8 - num11) * v.X + (num9 + num10) * v.Y + (1f - (num4 + num5)) * v.Z);

            if (!RotationVector3.IsFinite(result))
                throw new NonFiniteRotationDataException("Quaternion rotation produced a non-finite vector.");
            return result;
        }
    }

    // Live collection access happens only in Capture(), on the original game
    // thread. The worker receives immutable numeric arrays for each connected ship.
    internal static class RotationSnapshotBuilder
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static FieldInfo _stateReadField;
        private static FieldInfo _shipsField;
        private static MethodInfo _getShipId;
        private static MethodInfo _getRootConnectedShips;
        private static MethodInfo _getAllStatefulParts;
        private static FieldInfo _rootShipField;
        private static FieldInfo _partStateField;
        private static MethodInfo _partLocalRotationGetter;
        private static MethodInfo _reactionStrengthGetter;
        private static MethodInfo _gyroStrengthGetter;
        private static MethodInfo _pilotStrengthGetter;
        private static readonly List<MethodBase> CompatibilityTargets = new List<MethodBase>();
        private static Type _stateReadInterface;
        private static Type _shipsProviderInterface;
        private static Type _reactionWheelType;
        private static Type _gyroType;
        private static Type _pilotSeatType;
        private static FieldInfo _vectorX;
        private static FieldInfo _vectorY;
        private static FieldInfo _vectorZ;
        private static FieldInfo _quaternionX;
        private static FieldInfo _quaternionY;
        private static FieldInfo _quaternionZ;
        private static FieldInfo _quaternionW;
        private static Func<object, object> _stateReadValueGetter;
        private static Func<object, object> _shipsProviderValueGetter;
        private static Func<object, object> _rootShipValueGetter;
        private static Func<object, object> _partStateValueGetter;
        private static Func<object, object> _partLocalRotationValueGetter;
        private static Func<object, uint> _shipIdValueGetter;
        private static Func<object, uint, IEnumerable> _rootConnectedShipsValueGetter;
        private static Func<object, IEnumerable> _reactionWheelPartsValueGetter;
        private static Func<object, IEnumerable> _gyroPartsValueGetter;
        private static Func<object, IEnumerable> _pilotSeatPartsValueGetter;
        private static Func<object, float> _reactionStrengthValueGetter;
        private static Func<object, object> _gyroStrengthValueGetter;
        private static Func<object, object> _pilotStrengthValueGetter;
        private static Func<object, float> _vectorXValueGetter;
        private static Func<object, float> _vectorYValueGetter;
        private static Func<object, float> _vectorZValueGetter;
        private static Func<object, float> _quaternionXValueGetter;
        private static Func<object, float> _quaternionYValueGetter;
        private static Func<object, float> _quaternionZValueGetter;
        private static Func<object, float> _quaternionWValueGetter;
        private static int _dynamicMethodSequence;
        private static bool _ready;

        internal static bool Initialize(Type rotationType, out string error)
        {
            _ready = false;
            error = null;
            try
            {
                _stateReadField = FindField(rotationType, "_stateRead");
                _shipsField = FindField(rotationType, "_ships");
                if (_stateReadField == null || _shipsField == null)
                    throw new MissingFieldException("ShipRotation._stateRead/_ships");

                Type stateReadType = FindLoadedType("Ships.Interface.Model.State.IShipStateRead");
                Type shipsProviderType = FindLoadedType("Ships.Interface.Services.IShipsProvider");
                Type rootDataType = FindLoadedType("Ships.Interface.Model.Joints.RootRelativeShipData");
                Type partType = FindLoadedType("Ships.Interface.Model.Parts.StatefulPart");
                if (stateReadType == null || shipsProviderType == null || rootDataType == null || partType == null)
                    throw new TypeLoadException("One or more Ships.Interface snapshot types are unavailable.");

                PropertyInfo idProperty = stateReadType.GetProperty("Id", InstanceFlags);
                _getShipId = idProperty == null ? null : idProperty.GetGetMethod(true);
                _getRootConnectedShips = FindMethod(shipsProviderType, "GetRootConnectedShips", 1, false);
                _getAllStatefulParts = FindGenericMethod(stateReadType, "GetAllStatefulParts", 1, 0);
                _rootShipField = FindField(rootDataType, "Ship");
                _partStateField = FindField(partType, "State");
                PropertyInfo localRotationProperty = partType.GetProperty("LocalRotation", InstanceFlags);
                _partLocalRotationGetter = localRotationProperty == null ? null : localRotationProperty.GetGetMethod(true);

                _reactionWheelType = FindLoadedType("Ships.Interface.Model.Parts.State.ReactionWheelState");
                _gyroType = FindLoadedType("Ships.Interface.Model.Parts.State.GyroscopeState");
                _pilotSeatType = FindLoadedType("Ships.Interface.Model.Parts.State.PilotSeatState");
                _reactionStrengthGetter = GetGetter(_reactionWheelType, "RotationStrength");
                _gyroStrengthGetter = GetGetter(_gyroType, "RotationStrength");
                _pilotStrengthGetter = GetGetter(_pilotSeatType, "InternalGyroStrength");

                Type vectorType = FindLoadedType("UnityEngine.Vector3");
                Type quaternionType = FindLoadedType("UnityEngine.Quaternion");
                _vectorX = FindField(vectorType, "x");
                _vectorY = FindField(vectorType, "y");
                _vectorZ = FindField(vectorType, "z");
                _quaternionX = FindField(quaternionType, "x");
                _quaternionY = FindField(quaternionType, "y");
                _quaternionZ = FindField(quaternionType, "z");
                _quaternionW = FindField(quaternionType, "w");

                List<string> missing = new List<string>();
                if (_getShipId == null || _getShipId.ReturnType != typeof(uint))
                    missing.Add("IShipStateRead.Id getter (expected System.UInt32)");
                if (_getRootConnectedShips == null || _getRootConnectedShips.GetParameters().Length != 1 ||
                    _getRootConnectedShips.GetParameters()[0].ParameterType != typeof(uint))
                    missing.Add("IShipsProvider.GetRootConnectedShips(System.UInt32)");
                if (_getAllStatefulParts == null) missing.Add("IShipStateRead.GetAllStatefulParts<T>()");
                if (_rootShipField == null) missing.Add("RootRelativeShipData.Ship");
                if (_partStateField == null) missing.Add("StatefulPart.State");
                if (_partLocalRotationGetter == null) missing.Add("StatefulPart.LocalRotation");
                if (_reactionWheelType == null) missing.Add("ReactionWheelState type");
                if (_gyroType == null) missing.Add("GyroscopeState type");
                if (_pilotSeatType == null) missing.Add("PilotSeatState type");
                if (_reactionStrengthGetter == null) missing.Add("ReactionWheelState.RotationStrength");
                if (_gyroStrengthGetter == null) missing.Add("GyroscopeState.RotationStrength");
                if (_pilotStrengthGetter == null) missing.Add("PilotSeatState.InternalGyroStrength");
                if (_vectorX == null || _vectorY == null || _vectorZ == null) missing.Add("UnityEngine.Vector3 x/y/z fields");
                if (_quaternionX == null || _quaternionY == null || _quaternionZ == null || _quaternionW == null)
                    missing.Add("UnityEngine.Quaternion x/y/z/w fields");
                if (missing.Count != 0)
                    throw new MissingMemberException("Unresolved snapshot accessors: " + String.Join(", ", missing.ToArray()));

                _stateReadInterface = stateReadType;
                _shipsProviderInterface = shipsProviderType;
                RebuildCompatibilityTargets(vectorType, quaternionType);

                // Bind direct, typed accessors once at startup. Reflection.Invoke and
                // FieldInfo.GetValue on every part would add substantial main-thread
                // overhead and erase the gain from moving the numeric work to workers.
                _stateReadValueGetter = CreateObjectFieldGetter(_stateReadField);
                _shipsProviderValueGetter = CreateObjectFieldGetter(_shipsField);
                _rootShipValueGetter = CreateObjectFieldGetter(_rootShipField);
                _partStateValueGetter = CreateObjectFieldGetter(_partStateField);
                _partLocalRotationValueGetter = CreateObjectMethodGetter(_partLocalRotationGetter);
                _shipIdValueGetter = CreateUInt32MethodGetter(_getShipId);
                _rootConnectedShipsValueGetter = CreateRootConnectedShipsGetter(_getRootConnectedShips);
                _reactionWheelPartsValueGetter = CreateEnumerableMethodGetter(_getAllStatefulParts.MakeGenericMethod(_reactionWheelType));
                _gyroPartsValueGetter = CreateEnumerableMethodGetter(_getAllStatefulParts.MakeGenericMethod(_gyroType));
                _pilotSeatPartsValueGetter = CreateEnumerableMethodGetter(_getAllStatefulParts.MakeGenericMethod(_pilotSeatType));
                _reactionStrengthValueGetter = CreateFloatMethodGetter(_reactionStrengthGetter);
                _gyroStrengthValueGetter = CreateObjectMethodGetter(_gyroStrengthGetter);
                _pilotStrengthValueGetter = CreateObjectMethodGetter(_pilotStrengthGetter);
                _vectorXValueGetter = CreateFloatFieldGetter(_vectorX);
                _vectorYValueGetter = CreateFloatFieldGetter(_vectorY);
                _vectorZValueGetter = CreateFloatFieldGetter(_vectorZ);
                _quaternionXValueGetter = CreateFloatFieldGetter(_quaternionX);
                _quaternionYValueGetter = CreateFloatFieldGetter(_quaternionY);
                _quaternionZValueGetter = CreateFloatFieldGetter(_quaternionZ);
                _quaternionWValueGetter = CreateFloatFieldGetter(_quaternionW);

                if (_stateReadValueGetter == null || _shipsProviderValueGetter == null || _rootShipValueGetter == null ||
                    _partStateValueGetter == null || _partLocalRotationValueGetter == null || _shipIdValueGetter == null ||
                    _rootConnectedShipsValueGetter == null || _reactionWheelPartsValueGetter == null ||
                    _gyroPartsValueGetter == null || _pilotSeatPartsValueGetter == null ||
                    _reactionStrengthValueGetter == null || _gyroStrengthValueGetter == null || _pilotStrengthValueGetter == null ||
                    _vectorXValueGetter == null || _vectorYValueGetter == null || _vectorZValueGetter == null ||
                    _quaternionXValueGetter == null || _quaternionYValueGetter == null ||
                    _quaternionZValueGetter == null || _quaternionWValueGetter == null)
                    throw new MissingMethodException("One or more fast detached-snapshot accessors could not be created.");

                _ready = true;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
                _ready = false;
                return false;
            }
        }

        private static void AppendInterfaceMethodImplementations(Type interfaceType, MethodInfo interfaceMethod)
        {
            if (interfaceType == null || interfaceMethod == null) return;
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int a = 0; a < assemblies.Length; a++)
            {
                Type[] types;
                try { types = assemblies[a].GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                if (types == null) continue;

                for (int t = 0; t < types.Length; t++)
                {
                    Type candidate = types[t];
                    if (candidate == null || candidate.IsInterface || candidate.IsAbstract || !interfaceType.IsAssignableFrom(candidate))
                        continue;
                    try
                    {
                        InterfaceMapping map = candidate.GetInterfaceMap(interfaceType);
                        for (int m = 0; m < map.InterfaceMethods.Length; m++)
                        {
                            MethodInfo mapped = map.InterfaceMethods[m];
                            if (mapped.Name == interfaceMethod.Name &&
                                mapped.IsGenericMethodDefinition == interfaceMethod.IsGenericMethodDefinition &&
                                mapped.GetGenericArguments().Length == interfaceMethod.GetGenericArguments().Length &&
                                mapped.GetParameters().Length == interfaceMethod.GetParameters().Length)
                                CompatibilityTargets.Add(map.TargetMethods[m]);
                        }
                    }
                    catch { }
                }
            }
        }

        internal static MethodBase[] GetCompatibilityTargets()
        {
            return _ready ? CompatibilityTargets.ToArray() : new MethodBase[0];
        }

        // Called when another assembly is loaded. Re-scan interface implementations
        // so late-loaded mods' Harmony patches are included in the safety gate.
        internal static MethodBase[] RefreshCompatibilityTargets()
        {
            if (!_ready)
                return new MethodBase[0];
            Type vectorType = FindLoadedType("UnityEngine.Vector3");
            Type quaternionType = FindLoadedType("UnityEngine.Quaternion");
            if (vectorType == null || quaternionType == null)
            {
                _ready = false;
                return new MethodBase[0];
            }
            RebuildCompatibilityTargets(vectorType, quaternionType);
            return CompatibilityTargets.ToArray();
        }

        private static void RebuildCompatibilityTargets(Type vectorType, Type quaternionType)
        {
            CompatibilityTargets.Clear();
            CompatibilityTargets.Add(_getShipId);
            CompatibilityTargets.Add(_getRootConnectedShips);
            CompatibilityTargets.Add(_getAllStatefulParts);
            AppendInterfaceMethodImplementations(_stateReadInterface, _getShipId);
            AppendInterfaceMethodImplementations(_stateReadInterface, _getAllStatefulParts);
            AppendInterfaceMethodImplementations(_shipsProviderInterface, _getRootConnectedShips);
            CompatibilityTargets.Add(_partLocalRotationGetter);
            CompatibilityTargets.Add(_reactionStrengthGetter);
            CompatibilityTargets.Add(_gyroStrengthGetter);
            CompatibilityTargets.Add(_pilotStrengthGetter);

            // These Unity operators/constructors are replaced by the detached
            // float-only implementation. If another mod patches them, preserve
            // its behaviour by reverting to the game's original helper.
            MethodInfo quaternionVectorMultiply = FindStaticMethod(quaternionType, "op_Multiply",
                new[] { quaternionType, vectorType });
            MethodInfo vectorMultiply = FindStaticMethod(vectorType, "op_Multiply",
                new[] { vectorType, typeof(float) });
            MethodInfo vectorAdd = FindStaticMethod(vectorType, "op_Addition",
                new[] { vectorType, vectorType });
            ConstructorInfo vectorConstructor = vectorType.GetConstructor(InstanceFlags, null,
                new[] { typeof(float), typeof(float), typeof(float) }, null);
            if (quaternionVectorMultiply == null || vectorMultiply == null || vectorAdd == null || vectorConstructor == null)
                throw new MissingMethodException("Unity Vector3/Quaternion math operators could not be resolved.");
            CompatibilityTargets.Add(quaternionVectorMultiply);
            CompatibilityTargets.Add(vectorMultiply);
            CompatibilityTargets.Add(vectorAdd);
            CompatibilityTargets.Add(vectorConstructor);
        }

        internal static RotationShipSnapshot[] Capture(object rotationInstance)
        {
            if (!_ready || rotationInstance == null)
                throw new InvalidOperationException("The rotation snapshot builder is not ready.");

            object stateRead = _stateReadValueGetter(rotationInstance);
            object shipsProvider = _shipsProviderValueGetter(rotationInstance);
            if (stateRead == null || shipsProvider == null)
                throw new InvalidOperationException("ShipRotation has no state reader or ships provider.");

            uint rootShipId = _shipIdValueGetter(stateRead);
            IEnumerable connectedShips = _rootConnectedShipsValueGetter(shipsProvider, rootShipId);
            if (connectedShips == null)
                throw new InvalidOperationException("GetRootConnectedShips did not return an enumerable collection.");

            List<RotationShipSnapshot> result = new List<RotationShipSnapshot>();
            IEnumerator rootEnumerator = connectedShips.GetEnumerator();
            try
            {
                while (rootEnumerator.MoveNext())
                {
                    object rootData = rootEnumerator.Current;
                    if (rootData == null)
                        throw new InvalidOperationException("Connected-ship snapshot contained a null entry.");
                    object shipState = _rootShipValueGetter(rootData);
                    if (shipState == null)
                        throw new InvalidOperationException("Connected-ship snapshot contained a null ship state.");
                    long shipId = GetShipId(shipState);

                    List<RotationPartSnapshot> parts = new List<RotationPartSnapshot>();
                    AppendParts(shipState, _reactionWheelPartsValueGetter, 0, parts);
                    AppendParts(shipState, _gyroPartsValueGetter, 1, parts);
                    AppendParts(shipState, _pilotSeatPartsValueGetter, 2, parts);
                    result.Add(new RotationShipSnapshot(shipId, new RotationSnapshot(parts.ToArray())));
                }
            }
            finally
            {
                IDisposable disposable = rootEnumerator as IDisposable;
                if (disposable != null) disposable.Dispose();
            }
            return result.ToArray();
        }

        internal static long GetShipId(object stateRead)
        {
            if (!_ready || stateRead == null || _getShipId == null)
                throw new InvalidOperationException("A ship-state ID could not be read from the current snapshot.");
            return _shipIdValueGetter(stateRead);
        }

        private static void AppendParts(object shipState, Func<object, IEnumerable> partsGetter, int kind,
            List<RotationPartSnapshot> destination)
        {
            IEnumerable parts = partsGetter(shipState);
            if (parts == null)
                throw new InvalidOperationException("GetAllStatefulParts returned a non-enumerable result.");

            IEnumerator enumerator = parts.GetEnumerator();
            try
            {
                while (enumerator.MoveNext())
                {
                    object part = enumerator.Current;
                    if (part == null)
                        throw new InvalidOperationException("Stateful-part snapshot contained a null part.");
                    object state = _partStateValueGetter(part);
                    if (state == null)
                        throw new InvalidOperationException("Stateful-part snapshot contained a null state.");
                    RotationQuaternion q = ReadQuaternion(_partLocalRotationValueGetter(part));

                    if (kind == 0)
                    {
                        float scalar = _reactionStrengthValueGetter(state);
                        if (!RotationMath.IsFinite(scalar))
                            throw new NonFiniteRotationDataException("Reaction wheel rotation strength was non-finite.");
                        // Match the original IL: strength * 8000 is placed in the
                        // local X-axis vector before quaternion rotation.
                        destination.Add(new RotationPartSnapshot(q,
                            new RotationVector3(scalar * 8000f, 0f, 0f), 1f));
                    }
                    else
                    {
                        object strength = kind == 1 ? _gyroStrengthValueGetter(state) : _pilotStrengthValueGetter(state);
                        RotationVector3 vector = ReadVector3(strength);
                        // Match the original IL: rotate the gyro/seat vector first,
                        // then apply the 8000 / 2000 scalar.
                        destination.Add(new RotationPartSnapshot(q, vector, kind == 1 ? 8000f : 2000f));
                    }
                }
            }
            finally
            {
                IDisposable disposable = enumerator as IDisposable;
                if (disposable != null) disposable.Dispose();
            }
        }

        private static RotationVector3 ReadVector3(object value)
        {
            if (value == null) throw new InvalidOperationException("A Vector3 snapshot value was null.");
            RotationVector3 result = new RotationVector3(
                _vectorXValueGetter(value),
                _vectorYValueGetter(value),
                _vectorZValueGetter(value));
            if (!RotationVector3.IsFinite(result))
                throw new NonFiniteRotationDataException("A Vector3 snapshot value was non-finite.");
            return result;
        }

        private static RotationQuaternion ReadQuaternion(object value)
        {
            if (value == null) throw new InvalidOperationException("A Quaternion snapshot value was null.");
            RotationQuaternion result = new RotationQuaternion(
                _quaternionXValueGetter(value),
                _quaternionYValueGetter(value),
                _quaternionZValueGetter(value),
                _quaternionWValueGetter(value));
            if (!result.IsFinite)
                throw new NonFiniteRotationDataException("A Quaternion snapshot value was non-finite.");
            return result;
        }

        private static Func<object, object> CreateObjectFieldGetter(FieldInfo field)
        {
            try
            {
                if (field == null || field.IsStatic || field.FieldType.IsByRef || field.FieldType.IsPointer)
                    return null;
                int id = Interlocked.Increment(ref _dynamicMethodSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_RotationField_" + id, typeof(object),
                    new[] { typeof(object) }, typeof(RotationSnapshotBuilder), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(field.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, field.DeclaringType);
                il.Emit(OpCodes.Ldfld, field);
                if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                il.Emit(OpCodes.Ret);
                return (Func<object, object>)method.CreateDelegate(typeof(Func<object, object>));
            }
            catch { return null; }
        }

        private static Func<object, object> CreateObjectMethodGetter(MethodInfo target)
        {
            try
            {
                if (target == null || target.IsStatic || target.GetParameters().Length != 0 ||
                    target.ReturnType == typeof(void) || target.ReturnType.IsByRef || target.ReturnType.IsPointer)
                    return null;
                int id = Interlocked.Increment(ref _dynamicMethodSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_RotationObject_" + id, typeof(object),
                    new[] { typeof(object) }, typeof(RotationSnapshotBuilder), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(target.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, target.DeclaringType);
                il.Emit(target.IsVirtual && !target.IsFinal && !target.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, target);
                if (target.ReturnType.IsValueType) il.Emit(OpCodes.Box, target.ReturnType);
                il.Emit(OpCodes.Ret);
                return (Func<object, object>)method.CreateDelegate(typeof(Func<object, object>));
            }
            catch { return null; }
        }

        private static Func<object, uint> CreateUInt32MethodGetter(MethodInfo target)
        {
            try
            {
                if (target == null || target.IsStatic || target.GetParameters().Length != 0 || target.ReturnType != typeof(uint))
                    return null;
                int id = Interlocked.Increment(ref _dynamicMethodSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_RotationId_" + id, typeof(uint),
                    new[] { typeof(object) }, typeof(RotationSnapshotBuilder), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(target.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, target.DeclaringType);
                il.Emit(target.IsVirtual && !target.IsFinal && !target.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                return (Func<object, uint>)method.CreateDelegate(typeof(Func<object, uint>));
            }
            catch { return null; }
        }

        private static Func<object, IEnumerable> CreateEnumerableMethodGetter(MethodInfo target)
        {
            try
            {
                if (target == null || target.IsStatic || target.GetParameters().Length != 0 || target.ReturnType == typeof(void) ||
                    target.ReturnType.IsValueType || !typeof(IEnumerable).IsAssignableFrom(target.ReturnType))
                    return null;
                int id = Interlocked.Increment(ref _dynamicMethodSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_RotationEnumerable_" + id, typeof(IEnumerable),
                    new[] { typeof(object) }, typeof(RotationSnapshotBuilder), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(target.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, target.DeclaringType);
                il.Emit(target.IsVirtual && !target.IsFinal && !target.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, target);
                if (target.ReturnType != typeof(IEnumerable)) il.Emit(OpCodes.Castclass, typeof(IEnumerable));
                il.Emit(OpCodes.Ret);
                return (Func<object, IEnumerable>)method.CreateDelegate(typeof(Func<object, IEnumerable>));
            }
            catch { return null; }
        }

        private static Func<object, uint, IEnumerable> CreateRootConnectedShipsGetter(MethodInfo target)
        {
            try
            {
                if (target == null || target.IsStatic || target.GetParameters().Length != 1 ||
                    target.GetParameters()[0].ParameterType != typeof(uint) || target.ReturnType == typeof(void) ||
                    target.ReturnType.IsValueType || !typeof(IEnumerable).IsAssignableFrom(target.ReturnType))
                    return null;
                int id = Interlocked.Increment(ref _dynamicMethodSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_RootConnectedShips_" + id, typeof(IEnumerable),
                    new[] { typeof(object), typeof(uint) }, typeof(RotationSnapshotBuilder), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(target.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, target.DeclaringType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(target.IsVirtual && !target.IsFinal && !target.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, target);
                if (target.ReturnType != typeof(IEnumerable)) il.Emit(OpCodes.Castclass, typeof(IEnumerable));
                il.Emit(OpCodes.Ret);
                return (Func<object, uint, IEnumerable>)method.CreateDelegate(typeof(Func<object, uint, IEnumerable>));
            }
            catch { return null; }
        }

        private static Func<object, float> CreateFloatMethodGetter(MethodInfo target)
        {
            try
            {
                if (target == null || target.IsStatic || target.GetParameters().Length != 0 || target.ReturnType != typeof(float))
                    return null;
                int id = Interlocked.Increment(ref _dynamicMethodSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_RotationFloat_" + id, typeof(float),
                    new[] { typeof(object) }, typeof(RotationSnapshotBuilder), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(target.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, target.DeclaringType);
                il.Emit(target.IsVirtual && !target.IsFinal && !target.DeclaringType.IsValueType ? OpCodes.Callvirt : OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                return (Func<object, float>)method.CreateDelegate(typeof(Func<object, float>));
            }
            catch { return null; }
        }

        private static Func<object, float> CreateFloatFieldGetter(FieldInfo field)
        {
            try
            {
                if (field == null || field.IsStatic || field.FieldType != typeof(float))
                    return null;
                int id = Interlocked.Increment(ref _dynamicMethodSequence);
                DynamicMethod method = new DynamicMethod("SDSTI_RotationFieldFloat_" + id, typeof(float),
                    new[] { typeof(object) }, typeof(RotationSnapshotBuilder), true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(field.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, field.DeclaringType);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ret);
                return (Func<object, float>)method.CreateDelegate(typeof(Func<object, float>));
            }
            catch { return null; }
        }

        private static Type FindLoadedType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type type = assemblies[i].GetType(fullName, false, false);
                if (type != null) return type;
            }
            return null;
        }

        private static FieldInfo FindField(Type type, string name)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField(name, InstanceFlags | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            return null;
        }

        private static MethodInfo FindMethod(Type type, string name, int parameterCount, bool genericDefinition)
        {
            if (type == null) return null;
            MethodInfo[] methods = type.GetMethods(InstanceFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == name && methods[i].GetParameters().Length == parameterCount &&
                    methods[i].IsGenericMethodDefinition == genericDefinition)
                    return methods[i];
            }
            return null;
        }

        private static MethodInfo FindStaticMethod(Type type, string name, Type[] parameterTypes)
        {
            if (type == null) return null;
            MethodInfo method = type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, parameterTypes, null);
            return method;
        }

        private static MethodInfo FindGenericMethod(Type type, string name, int genericArgumentCount, int parameterCount)
        {
            if (type == null) return null;
            MethodInfo[] methods = type.GetMethods(InstanceFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == name && methods[i].IsGenericMethodDefinition &&
                    methods[i].GetGenericArguments().Length == genericArgumentCount &&
                    methods[i].GetParameters().Length == parameterCount)
                    return methods[i];
            }
            return null;
        }

        private static MethodInfo GetGetter(Type type, string propertyName)
        {
            if (type == null) return null;
            PropertyInfo property = type.GetProperty(propertyName, InstanceFlags);
            return property == null ? null : property.GetGetMethod(true);
        }
    }
}
