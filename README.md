# Eco Lag Diagnostics

A server-side mod for [Eco](https://play.eco/) that monitors and logs sources of lag spikes. Designed for server admins trying to diagnose periodic freezes or hitches experienced by players.

## What it monitors

### GC Pauses
Hooks into the .NET runtime's event system to capture every garbage collection pause. GC pauses freeze all managed threads and are the most common cause of periodic lag spikes in .NET game servers. Pauses are categorized by estimated generation (Gen0/Gen1/Gen2), with Gen2 being the most impactful. Large heap sizes (>1 GB) are also flagged.

### Thread Pool Health
Every 5 seconds, measures how long a work item waits in the thread pool queue before it actually executes. On a healthy server this is sub-millisecond. Under thread pool starvation (all worker threads busy), scheduling delays can reach hundreds of milliseconds, directly causing player-visible lag. Also detects when pending work items pile up beyond a threshold.

### RPC Serialization
Enables the server's built-in `RPCManager.RPCLogger` and polls its performance counters every 2 seconds. This captures the time spent serializing RPC results to BSON and sending them back to clients. Note: this measures result serialization only, not the actual RPC method execution time, which is a limitation of the server's built-in performance infrastructure.

## Installation

1. Build the project (see below) or grab `Eco.LagDiagnostics.dll` from a release.
2. Create a `Mods/LagDiagnostics/` folder inside your Eco server directory.
3. Copy `Eco.LagDiagnostics.dll` into that folder.
4. Restart the server.

Only `Eco.LagDiagnostics.dll` is needed. There are no external dependencies.

## Building

Requires the Eco server source code and .NET SDK (matching the server's target framework).

```bash
dotnet build Eco.LagDiagnostics.csproj -c Release -p:Platform=x64
```

Output: `bin/x64/Release/<tfm>/Eco.LagDiagnostics.dll`

## Chat Commands

All commands require admin privileges.

| Command | Description |
|---|---|
| `/lagdiag status` | Show a summary report: top slow operations by max duration, plus the 10 most recent entries. |
| `/lagdiag threshold <ms>` | Set the minimum duration (in milliseconds) for an operation to be recorded. Default: `50`. Set to `0` to log everything. |
| `/lagdiag watch` | Subscribe to real-time alerts in chat. You'll see a message for every operation that exceeds the threshold. |
| `/lagdiag unwatch` | Unsubscribe from real-time alerts. |
| `/lagdiag clear` | Reset all collected statistics. |
| `/lagdiag test [ms]` | Inject a synthetic slow operation (default: 200ms) to verify logging and alerts work. |

## Log File

All operations exceeding the threshold are appended to:

```
<server>/Mods/LagDiagnostics/slow_operations.log
```

Format:
```
2026-05-12 20:30:04.272 | GC                   | Pause (Gen2)                             |   145.230ms | thread=.NET Finalizer
2026-05-12 20:30:06.100 | ThreadPool           | SchedulingDelay                          |    52.410ms | thread=.NET TP Worker
2026-05-12 20:30:08.271 | RPC                  | ViewRPC                                  |     0.042ms | thread=.NET TP Worker
```

## Diagnosing Lag Spikes

**Start here:** Set the threshold to 50ms and enable watch mode:
```
/lagdiag threshold 50
/lagdiag watch
```

Wait for the lag spike to occur, then check what was recorded around that time:
```
/lagdiag status
```

**What to look for:**

- **`GC/Pause (Gen2)` with high durations (100ms+):** The server is spending too long in garbage collection. This is the most common cause of periodic freezes. Consider tuning GC settings (e.g., `DOTNET_gcServer=1`) or investigating memory allocation hotspots.

- **`ThreadPool/SchedulingDelay` with high durations:** The server's thread pool is saturated. Work items are waiting in a queue because all threads are busy. This can be caused by blocking calls on thread pool threads, too many concurrent operations, or CPU-bound work starving async I/O.

- **`ThreadPool/Starvation`:** All worker threads are in use and work items are piling up. The `pending` count shows how many items are waiting. This is a severe condition that causes cascading delays.

- **`RPC/*` entries:** These show the time spent serializing RPC results. If a specific RPC method consistently appears with high times, the serialized payload may be too large.

## Project Structure

```
Eco.LagDiagnostics/
  LagDiagnosticsPlugin.cs       -- Entry point (IModKitPlugin + IInitializablePlugin)
  LagDiagnosticsCommands.cs     -- /lagdiag chat commands
  SlowOperationTracker.cs       -- Core: threshold filtering, stats aggregation, file logging, chat alerts
  Monitors/
    GCMonitor.cs                -- .NET EventListener for GC pause events
    ThreadPoolMonitor.cs        -- Thread pool scheduling delay and starvation detection
    RpcPollingMonitor.cs        -- Polls RPCManager.RPCLogger performance counters
```

## Compatibility

- Eco 13.x (server)
- .NET 8.0+ (including .NET 10 self-contained single-file deployments)
- Linux and Windows

The mod uses only public Eco APIs and .NET runtime event infrastructure. It does not use runtime patching (Harmony/MonoMod), making it compatible with all deployment types including single-file executables where the JIT compiler is statically linked.

## License

MIT
