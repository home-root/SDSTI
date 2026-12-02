# StellarDrive Server Thread Integration (SDSTI)

SDSTI is a server-side performance modification for StellarDrive, designed to improve CPU utilisation by distributing server workloads across multiple threads.

The goal is to reduce server-side bottlenecks, improve tick performance and make better use of available CPU cores, particularly on servers handling large ships and complex environments.

## Features

- **Multithreading:** Introduces additional server-side processing threads.
- **Ship processing:** Moves suitable ship-related workloads away from the primary server thread.
- **Additional server thread:** Provides a second main processing thread to distribute workload.
- **CPU utilisation:** Aims to make better use of available CPU resources rather than relying entirely on a single thread.
- **Server-side operation:** Designed to run on the server without requiring every player to install the modification.

## Installation

1. Download the latest SDSTI release.
2. Place the mod DLL into the server's `Mods` directory.
3. Start the server.
4. Check the server logs for successful initialisation.

## Requirements

- StellarDrive
- A compatible server environment
- The dependencies required by the specific release

## Compatibility

SDSTI is intended primarily for dedicated servers.

Clients should not need to install SDSTI to connect to a server running it, provided the underlying game and mod environment support server-side-only modifications.

## Performance

Performance improvements depend on the server hardware, workload and number of active ships.

Multithreading does not guarantee higher performance in every situation. Workloads that depend on the same game state or require sequential execution may remain on the primary thread.

## Development

SDSTI is an ongoing project. Its primary objective is to improve server performance through more efficient CPU workload distribution while maintaining normal game behaviour.

Contributions, testing and performance feedback are welcome.
