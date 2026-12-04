# Compatibility and cache review — 1.9.2

## Harmony compatibility

SDSTI does not replace `ShipNewtonianPhysics.ComputePhysicsForces`, `ShipRotation.ComputeRotation`, `WorldPhysicsServerUpdater.UpdateShipsPhysics` or the root-ship update flow. Its only calculation substitution is at `ShipRotation.CalculateShipRotationForce`, and only when detached numeric results are ready. Prepared results are matched by the `IShipStateRead.Id` Int64 value rather than relying on reference identity of interface objects returned by repeated provider calls.

Before scheduling, SDSTI checks the physics calculation chain and its scheduling boundaries for foreign Harmony patches. It also checks the snapshot dependency methods/getters and Unity quaternion/vector operators and constructor whose behaviour is reproduced by the detached calculation. If a foreign patch is found, the current batch uses the original helper. This is deliberately conservative and may disable worker execution when a compatibility mod patches one of those methods. The dependency scan is refreshed on assembly-load events so mods loaded after SDSTI are included before subsequent update batches.

Harmony inspection cannot detect every direct detour, reflection write, or side effect outside the monitored methods. Runtime testing with the complete mod list remains required.

## Network caches retained

The fluid and power socket-group lookup caches from the previous source are retained with their mutation invalidators and thread guards. The connected-cable adjacency cache remains disabled because the game's result list is tracker-owned and mutable. Fluid and power simulation values, transfers and state updates remain live and are not moved to worker threads.

Cache effectiveness and invalidation must be measured on the target server. The source does not claim a cache performance improvement without runtime hit-rate and correctness data.
