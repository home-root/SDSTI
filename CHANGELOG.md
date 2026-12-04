# Changelog

## 1.9.2
- Removed blocking waits from the ship-physics update path and batch cleanup.
- Worker results not ready at the original helper call now fall back immediately to vanilla physics.
- Reduced the rotation job threshold from 16 parts to 1 so small batches are not always discarded after full snapshot capture.
- Preserved detached numeric worker inputs, finite-value checks, original physics calls and third-party Harmony chains.

# Changelog

## 1.9.2

- Fixed the detached snapshot startup failure observed in the 4 December log. The supplied `Ships.Interface.dll` defines `IShipStateRead.Id` as `System.UInt32` and `IShipsProvider.GetRootConnectedShips` as accepting `System.UInt32`; 1.9.0 incorrectly required `System.Int64`.
- Updated the generated ID and root-connected-ship delegates to use the exact `UInt32` signatures. The ID is widened losslessly to `Int64` only for SDSTI's existing internal dictionary key.
- Added accessor-specific startup diagnostics so a future API mismatch identifies the unresolved member rather than reporting only a generic failure.
- Suppressed repeated copies of the same snapshot-initialization warning during periodic retries.

## 1.9.0

- Replaced whole-`ComputePhysicsForces` worker execution with detached per-ship rotation torque jobs.
- Kept `ComputePhysicsForces`, `ComputeRotation`, connected-ship enumeration, root updates, Rigidbody, joints and PhysX on the game thread.
- Captured reaction-wheel, gyroscope and pilot-seat state into numeric-only snapshots on the game thread.
- Matched prepared results by the stable ship ID rather than object identity.
- Scheduled a loaded-root batch when the combined rotation-part count reaches 16 across all loaded roots, so many smaller docked ships can be dispatched together.
- Split large ship snapshots into 128-part chunks so one large ship can use multiple workers.
- Returned per-part torque values from workers and accumulated them sequentially in original part order on the game thread to preserve floating-point summation order.
- Rejected non-finite snapshot inputs, per-part outputs and accumulated results; invalid results use the original game helper.
- Added Harmony compatibility checks for the helper, scheduling boundaries, snapshot getters, collection method and Unity math operators/constructor bypassed by the detached implementation; targets are refreshed when late-loaded assemblies appear.
- Corrected worker-failure cooldown bookkeeping to use the same ShipRotation instance used by the prequeue check.
- Retained guarded fluid/power lookup caching.
- Replaced repeated reflection invocation in snapshot capture with startup-bound typed delegates to reduce main-thread snapshot overhead.
- Kept worker count configurable from 1–256; default build count is 6. Worker thread startup failures are contained and force synchronous fallback instead of aborting plugin initialization.

## Earlier versions

See the historical source archives for earlier whole-force worker experiments and their runtime findings. They are not the implementation used by 1.9.2.
