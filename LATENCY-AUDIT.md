# Latency and freeze fix — 1.9.2

## Changes from 1.9.1

- Removed all server-thread waits for rotation worker completion. If a result is not already complete when the original game helper is reached, SDSTI falls back immediately to the original synchronous helper.
- Batch shutdown, exception cleanup and queued-job cancellation no longer wait for running workers. Running workers own detached numeric snapshots and may finish independently.
- Lowered the scheduling threshold from 16 total rotation parts to 1. The previous build captured every loaded root and then discarded the entire batch when fewer than 16 rotation parts were found, resulting in repeated snapshot work with zero jobs queued.
- Existing finite-value validation, numeric-only snapshots, original game physics methods and third-party Harmony chains are retained.

## Important limitation

This removes SDSTI's explicit worker-completion waits from the server physics thread. It does not guarantee a performance improvement: if workers are not finished by the time the original helper runs, vanilla calculation executes for that call and the worker result is discarded. This is intentionally preferable to freezing/stalling the physics update. A fully pipelined, multi-frame physics design would require authoritative state/versioning and is not implemented here.

## Verification

Source-level checks only. No C# compiler/MSBuild is available in this environment, so this package is not a compiled or runtime-tested DLL. Test with identical ship loads and compare `main-thread wait`, `queued`, `worker results applied`, `synchronous fallbacks`, and server tick p95/p99.
