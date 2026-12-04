# Build and verification status — 1.9.2

## Source checks performed

- Parsed the supplied `Ships.Interface.dll` metadata and confirmed `IShipStateRead.get_Id(): System.UInt32` and `IShipsProvider.GetRootConnectedShips(System.UInt32)`. Updated the snapshot delegates to match these exact signatures.

- Compared the rotation helper call path and helper IL in the supplied `Ships.dll`.
- Verified that `ComputeRotation` enumerates root-connected ship data and invokes `CalculateShipRotationForce` for each connected ship.
- Verified the helper reads reaction-wheel, gyroscope and pilot-seat state, each part's local rotation, and applies the constants 8000 and 2000 as shown in the supplied IL.
- Implemented a main-thread snapshot builder for those values and a worker calculation using primitive float/vector/quaternion data only.
- Kept `ComputePhysicsForces` and `ComputeRotation` on the original game thread.
- Matched snapshots by the `UInt32` game ship ID (widened to `Int64` only for the internal work-map key), not interface-object identity.
- Applied the scheduling threshold across all loaded roots in the update batch, so small ships can contribute concurrent jobs.
- Added compile inclusion for `src\\RotationSnapshot.cs` and a 1–256 worker build setting.
- Passed source delimiter-balance checks for every C# file, project XML parsing and compile-input existence checks.
- Ran a 10,000-sample numeric comparison of the detached quaternion/vector rotation formula against the standard quaternion-vector rotation relation; maximum absolute difference was approximately 7.1e-15 in the Python double-precision check. This is a formula sanity check, not a Unity runtime test.

## Not verified

No C# compiler, MSBuild, .NET SDK, Mono compiler or live Stellar Drive runtime is available in this environment. Therefore:

- No DLL has been compiled; no C# compiler, MSBuild, .NET SDK or Mono C# compiler is installed in this environment.
- Harmony dynamic-prefix binding has not been runtime-tested.
- Interaction with Necessary Fixes and the user's full mod list has not been verified.
- No server tick, worker-overlap, physics-stability or NaN regression benchmark has been performed.

Treat this as an experimental source revision. Build it against the exact server installation and test on a backup server before using it in a live session.

## Runtime test status

The 4 December log confirms the 1.9.0 worker precondition never succeeded. The 1.9.2 source corrects the ID-width mismatch against the supplied assembly metadata, but it has not yet been built or exercised in the live server. Do not treat the source-level API match as a completed runtime validation.
