# Stellar Drive Server Thread Integration 1.9.2

Experimental MelonLoader server mod for offloading detached ship-rotation torque calculations to a configurable worker pool.

## 1.9.2 reflection fix

The 1.9.0 worker path did not actually start because its startup reflection expected 64-bit ship IDs. The supplied game API uses `UInt32` for both `IShipStateRead.Id` and `IShipsProvider.GetRootConnectedShips`. Version 1.9.2 matches those signatures exactly.

## What 1.9.2 parallelises

The supplied `Ships.dll` shows that `ShipNewtonianPhysics.ComputePhysicsForces` calls the force models in sequence. `ShipRotation.ComputeRotation` then enumerates `GetRootConnectedShips(...)` and calls `CalculateShipRotationForce(shipState)` once per connected ship.

Version 1.9.2 leaves the original `ComputePhysicsForces` and `ComputeRotation` methods intact. The root-connected-ship enumeration also stays on the game thread. Before the original root-ship update loop, SDSTI captures the three stateful-part groups used by `CalculateShipRotationForce` (reaction wheels, gyroscopes and pilot seats) into immutable numeric snapshots. It schedules work when the loaded-root batch contains at least 16 rotation-relevant parts in aggregate; this lets many small independent ships contribute jobs. Large per-ship snapshots are divided into 128-part ranges, and only pure quaternion/vector torque math runs on worker threads. Prepared results are matched by the stable `IShipStateRead.Id` value (`System.UInt32`, widened to `Int64` only for the internal work-map key), not by object identity across repeated provider calls. The original helper is substituted only when the matching result is ready and valid.

This is narrower than moving the entire Newtonian force calculation. Drag, gravity, thrust, magnetism, lift, the connected-ship enumeration, Rigidbody updates, joints and PhysX remain on the original game thread. It targets the per-part rotation calculation without moving live game objects or collection access onto background threads.

## Safety and compatibility

- Worker inputs contain only copied floats, numeric vector/quaternion structs and arrays. Workers do not receive `Ship`, `ShipState`, `IShipStateRead`, Unity objects, providers or game collections.
- `LoadedRootShips`, `GetRootConnectedShips` and stateful-part collections are read and copied on the game thread. A snapshot failure falls back to the original helper.
- Non-finite snapshot values, per-part torque values and accumulated worker results are rejected. A rejected result is never applied; the original game method is allowed to run.
- Worker exceptions are contained, logged and followed by the original synchronous helper. Repeated worker failures temporarily cool down only that rotation instance.
- SDSTI checks Harmony patches on the physics calculation chain, scheduling boundaries and methods/operators/getters whose behaviour is replaced or read early by the numeric snapshot implementation. If another mod patches one of those methods, SDSTI disables this worker path for that update rather than bypassing the other mod's patch.
- No original `ComputePhysicsForces`, `ComputeRotation`, root update or unrelated mod Harmony chain is replaced or skipped by SDSTI.
- Fluid and power lookup caching is retained from the previous source. Dynamic fluid/power simulation and mutable connected-cable result lists are not moved to workers.

The NaN guards prevent SDSTI from applying non-finite worker values. They cannot guarantee that vanilla physics or another mod will never produce NaN when the synchronous fallback runs. The fixes mod is not bundled or assumed to be present.

## Build

Requirements:

- Windows
- Stellar Drive installation with `MelonLoader\\net472\\MelonLoader.dll`
- Visual Studio Build Tools/MSBuild or a .NET SDK

Run from the extracted source folder:

```bat
build.bat "D:\StellarDriveServer" 6
```

The worker count is configurable from **1 to 256**. The default is 6. For example, pass `12` as the second argument to request 12 ship-rotation workers. The requested count is not CPU-capped; high values can oversubscribe the host, so tune it using server tick and worker-wait telemetry.

The output is `dist\\StellarDrive.ServerThreadIntegration.dll`. Copy only that DLL into the server's `Mods` folder.

## Runtime verification

After loading, look for:

- `Detached rotation-part worker mode enabled...`
- `Hooked ShipRotation.CalculateShipRotationForce...`
- `Ship rotation jobs (last 600 updates): ... worker results applied=...`
- Per-worker `jobs` and `compute` counters

If `worker results applied` stays at zero, inspect the compatibility/snapshot fallback messages. A third-party Harmony patch on a protected method intentionally disables the worker path to preserve compatibility. If `main-thread wait` is close to or greater than worker compute time, the job may not be providing useful overlap.

This package is source-only and has not been compiled or run against the live server in this environment. Compilation, Harmony binding, Necessary Fixes interaction, physics correctness and performance must be verified on the target server and complete mod list before production use.
