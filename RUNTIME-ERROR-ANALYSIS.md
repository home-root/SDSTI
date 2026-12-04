# Runtime error analysis — 1.9.2

## 1.9.0 snapshot initialization failure

The 4 December log showed worker scheduling disabled on every retry with `A required ship-rotation snapshot accessor could not be resolved.` The cause was an incorrect reflection contract in 1.9.0: the provided `Ships.Interface.dll` exposes `IShipStateRead.Id` and `IShipsProvider.GetRootConnectedShips` using `System.UInt32`, while the snapshot builder required `System.Int64`. Version 1.9.2 uses the assembly’s exact `UInt32` signatures.

## Previous collection mutation

The earlier worker path invoked `ComputePhysicsForces` against the live `ShipNewtonianPhysics` instance. That reached `ShipRotation.ComputeRotation` on a worker, where the game enumerated the mutable `GetRootConnectedShips(...)` collection. The recorded error was:

```text
System.InvalidOperationException: Collection was modified; enumeration operation may not execute.
at System.Collections.Generic.List<T>.Enumerator.MoveNextRare()
at Ships.Physics.Forces.ShipRotation.ComputeRotation(...)
```

Version 1.9.2 does not call `ComputePhysicsForces` or `ComputeRotation` from a worker. It enumerates live connected-ship and stateful-part collections on the game thread, then sends only numeric snapshot data to workers.

## Non-finite values

The worker rejects non-finite quaternion/vector inputs, per-part torque outputs and the final accumulated torque. A rejected worker result is not substituted; the original game helper runs synchronously. This prevents the SDSTI worker path from applying a NaN or infinity, but it cannot prevent the original game path or another mod from independently producing one.

## Fallback behaviour

Snapshot exceptions, missing state, unsupported method signatures, failed Harmony inspection, third-party patches on protected dependencies, worker exceptions and non-finite values all use the original synchronous helper. Worker errors are logged and repeated failures temporarily disable worker scheduling for the affected rotation instance.
