# Eco Lag Diagnostics

A server-side mod for [Eco](https://play.eco/) that monitors and logs sources of lag spikes. Designed for server admins trying to diagnose periodic freezes or hitches experienced by players.

## What it monitors

### RPC Execution (Native Detours)
Intercepts `RPCManager.HandleReceiveRPC` and `ControllerManager.HandleViewRPC` using custom native detours to measure **actual RPC execution time** (not just serialization). Every RPC call is timed from start to finish, including async completions. For ViewRPC calls (which are generic gateways), the inner method name is extracted so you see `ViewRPC:Open` or `ViewRPC:GetInventory` instead of just "ViewRPC". Each logged operation includes the **player name** who triggered it.

Falls back to polling `RPCManager.RPCLogger` if native detours can't be applied (measures serialization time only in that mode).

### GC Pauses
Hooks into the .NET runtime's event system to capture every garbage collection pause. GC pauses freeze all managed threads and are the most common cause of periodic lag spikes in .NET game servers. Pauses are categorized by estimated generation (Gen0/Gen1/Gen2), with Gen2 being the most impactful. Large heap sizes (>1 GB) are also flagged.

### Thread Pool Health
Every 5 seconds, measures how long a work item waits in the thread pool queue before it actually executes. On a healthy server this is sub-millisecond. Under thread pool starvation (all worker threads busy), scheduling delays can reach hundreds of milliseconds, directly causing player-visible lag. Also detects when pending work items pile up beyond a threshold.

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

| Command | Shortcut | Description |
|---|---|---|
| `/lagdiag status` | `/lagstatus` | Show a summary report: top slow operations by max duration, plus the 10 most recent entries with player names. |
| `/lagdiag threshold <ms>` | `/lagthreshold` | Set the minimum duration (in ms) for an operation to be recorded. Default: `50`. Set to `0` to log everything. |
| `/lagdiag watch` | `/lagwatch` | Subscribe to periodic lag summaries in chat (every 60 seconds). Shows count, peak, and top-5 operations. |
| `/lagdiag unwatch` | `/lagunwatch` | Unsubscribe from periodic summaries. |
| `/lagdiag clear` | `/lagclear` | Reset all collected statistics. |
| `/lagdiag test [ms]` | `/lagtest` | Inject a synthetic slow operation (default: 200ms) to verify logging and alerts work. |
| `/lagdiag diag` | `/lagdetour` | Show detour diagnostics: intercept counts, precode analysis, patch integrity, and a dispatch reachability test. |
| `/lagdiag repatch` | `/lagrepatch` | Re-apply native detours if .NET tiered compilation moved the target code to a new address. Usually automatic. |
| `/lagdiag dump` | `/lagdump` | Dump the first 32 bytes of native code for each patched method. Useful for debugging detour failures. |

## Log File

All operations exceeding the threshold are appended to:

```
<server>/Mods/LagDiagnostics/slow_operations.log
```

Format (pipe-delimited, includes player name):
```
2026-05-13 14:30:04.272 | GC                   | Pause (Gen2)                             |   145.230ms | -                    | thread=.NET Finalizer
2026-05-13 14:30:06.100 | ThreadPool           | SchedulingDelay                          |    52.410ms | -                    | thread=.NET TP Worker
2026-05-13 14:30:08.271 | RPC                  | ViewRPC:Open                             |   312.042ms | PlayerName           | thread=.NET TP Worker
2026-05-13 14:30:08.540 | ViewRPC              | GetInventory                             |    87.100ms | PlayerName           | thread=.NET TP Worker
```

The player column shows `-` for non-RPC operations (GC, ThreadPool).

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

- **`RPC/*` entries with player names:** These show the full execution time of RPC calls, including which player triggered them. If a specific player consistently causes slow operations, their client or game state may be the source. If a specific RPC method (e.g., `ViewRPC:Open`) is slow for all players, the server-side handler is the bottleneck.

- **`ViewRPC/*` entries:** These show the inner dispatch time of view-related RPCs, without the outer RPC overhead. Compare with the corresponding `RPC/ViewRPC:*` entry to see how much time is spent in the handler vs. the RPC framework.

## How It Works

### Native Detours
Since Harmony/MonoMod cannot work on .NET 10 self-contained single-file deployments (the JIT compiler is statically linked), this mod uses a custom native detour system. It writes `mov rax, <addr>; jmp rax` instructions at the start of JIT-compiled method code, redirecting calls to timing wrappers. A trampoline preserves the overwritten prologue bytes (with RIP-relative instruction relocation) so the original method can still be called.

### Tiered Compilation Survival
.NET's tiered compilation promotes methods from quick-JIT (Tier-0) to optimized (Tier-1) code after they become "hot." This moves the native code to a new address, bypassing our detours. The mod detects this by following the precode JMP chain and automatically re-applies detours at the new Tier-1 address. Monitoring runs for the first 2 minutes after startup.

## Project Structure

```
Eco.LagDiagnostics/
  LagDiagnosticsPlugin.cs       -- Entry point (IModKitPlugin + IInitializablePlugin)
  LagDiagnosticsCommands.cs     -- /lagdiag chat commands
  SlowOperationTracker.cs       -- Core: threshold filtering, stats aggregation, file logging, periodic watcher summaries
  Detour/
    NativeDetour.cs             -- JMP-based method patching, trampolines, RIP-relative relocation
    X64Decoder.cs               -- x64 instruction length decoder with relocation tracking
    RpcTimingPatch.cs           -- RPC/ViewRPC wrappers, tiered compilation survival, player name extraction
  Monitors/
    GCMonitor.cs                -- .NET EventListener for GC pause events
    ThreadPoolMonitor.cs        -- Thread pool scheduling delay and starvation detection
    RpcPollingMonitor.cs        -- Polls RPCManager.RPCLogger performance counters (fallback)
```

## Compatibility

- Eco 13.x (server)
- .NET 8.0+ (including .NET 10 self-contained single-file deployments on Linux)
- Linux and Windows

The mod uses custom native detours that work on all deployment types, including single-file executables where the JIT compiler is statically linked (where Harmony/MonoMod cannot function). Falls back gracefully to polling if detours fail for any reason.

## License

MIT
