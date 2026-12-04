# Stellar Drive Server Thread Integration

SDSTI is a server performance mod for **Stellar Drive Demo**, built using C# and MelonLoader.

The project focuses on reducing server-side workload by running suitable calculations across multiple worker threads without moving the game's main physics operations off the main thread.

## Features

- Multithreaded ship rotation calculations.
- Configurable worker count.
- Background processing using detached numerical snapshots.
- Synchronous fallbacks when worker results aren't ready.
- Validation to reject invalid numerical results.
- Network topology lookup caching.
- Worker performance and diagnostic logging.

## How it works

SDSTI collects the data needed for supported ship rotation calculations on the main thread and passes detached numerical data to background workers.

Workers process these calculations independently. When a valid result is ready, the main thread applies it. Otherwise, the original calculation runs normally.

Live ship collections, Unity objects, Rigidbody updates, joints and PhysX operations remain on the main thread.

## Compatibility

The mod is designed to work alongside other Stellar Drive mods.

It avoids running arbitrary third-party mod code on background threads and retains the original calculation as a fallback when worker results cannot safely be used.

Compatibility with every mod combination is not guaranteed, so testing with other installed mods is recommended.

## Diagnostics

SDSTI logs information about:

- Worker job counts.
- Applied worker results.
- Synchronous fallbacks.
- Worker failures.
- Invalid numerical results.
- Main-thread waiting time.
- Worker computation time.
- Network cache activity.

## Project status

**Current version: 1.2**

The current implementation includes multithreaded ship rotation calculations and network topology lookup caching.

Further profiling and testing are needed to establish performance improvements under different server workloads.

## Installation

1. Install MelonLoader.
2. Place the compiled SDSTI DLL in the game's `Mods` folder.
3. Start Stellar Drive Demo.
4. Check the MelonLoader logs for SDSTI startup messages.

## Repository

https://github.com/home-root/SDSTI
