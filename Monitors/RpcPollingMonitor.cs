namespace Eco.LagDiagnostics.Monitors
{
    using System;
    using System.Collections.Concurrent;
    using Eco.Shared.Logging;
    using Eco.Shared.Networking;
    using Eco.Shared.Tools;

    /// <summary>Enables RPCManager.RPCLogger and polls its PerformanceCounter circular buffers
    /// every 2 seconds to capture RPC result-serialization timings.
    /// Note: the built-in RPCLogger only measures BSON serialization + network send, not
    /// the actual RPC method execution (which happens before the timer starts in HandleReceiveRPC).</summary>
    static class RpcPollingMonitor
    {
        static readonly ConcurrentDictionary<string, int> lastSeenCount = new();
        static System.Threading.Timer? poller;

        public static void Start()
        {
            RPCManager.RPCLogger ??= new PerformanceManager();

            // Poll every 2 seconds — fast enough to catch spikes, light enough to not matter.
            poller = new System.Threading.Timer(_ => PollCounters(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
            GC.KeepAlive(poller);

            Log.WriteLineLoc($"[LagDiag] RPC polling monitor enabled (RPCManager.RPCLogger).");
        }

        static void PollCounters()
        {
            if (RPCManager.RPCLogger == null) return;

            try
            {
                foreach (var counter in RPCManager.RPCLogger.GetCounters())
                {
                    var totalNow = counter.TotalCount;
                    var lastSeen = lastSeenCount.GetOrAdd(counter.Name, 0);
                    if (totalNow <= lastSeen) continue;

                    // New values recorded since last poll — check the circular buffer for threshold violations.
                    var thresholdMs = SlowOperationTracker.ThresholdMs;
                    var values      = counter.RecordedValues;
                    var newCount    = totalNow - lastSeen;

                    // Head points to the NEXT write position, so Head-1 is the most recent.
                    var head   = counter.Head;
                    var length = counter.Length;
                    if (length == 0) continue;

                    var toCheck = Math.Min(newCount, length);
                    for (var i = 0; i < toCheck; i++)
                    {
                        var idx = (head - 1 - i + length) % length;
                        if (idx < 0 || idx >= values.Length) break;
                        var val = values[idx];
                        var ms  = val.Duration.TotalMilliseconds;
                        if (ms >= thresholdMs)
                            SlowOperationTracker.Record("RPC", val.Name ?? counter.Name, val.Duration);
                    }

                    lastSeenCount[counter.Name] = totalNow;
                }
            }
            catch (Exception e) { Log.WriteWarningLineLocStr($"[LagDiag] Poll error: {e.Message}"); }
        }
    }
}
