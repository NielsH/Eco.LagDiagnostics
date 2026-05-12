namespace Eco.LagDiagnostics.Monitors
{
    using System;
    using System.Diagnostics.Tracing;
    using Eco.Shared.Logging;

    /// <summary>Listens to .NET runtime GC events and records pauses as slow operations.
    /// GC pauses are the #1 cause of periodic lag spikes in .NET game servers.</summary>
    sealed class GCMonitor : EventListener
    {
        const int GCSuspendEEBegin = 9;   // CLR stops all managed threads
        const int GCRestartEEEnd   = 3;   // CLR resumes managed threads ("EE restart end")
        const int GCHeapStats      = 4;   // Heap size summary after GC

        long suspendTimestamp;
        static GCMonitor? instance;

        public static void Start()
        {
            if (instance != null) return;
            instance = new GCMonitor();
            Log.WriteLineLoc($"[LagDiag] GC pause monitoring enabled.");
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)0x1); // GCKeyword = 0x1
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            switch (e.EventId)
            {
                case GCSuspendEEBegin:
                    suspendTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    break;

                case GCRestartEEEnd:
                    if (suspendTimestamp == 0) break;
                    var pauseMs = System.Diagnostics.Stopwatch.GetElapsedTime(suspendTimestamp).TotalMilliseconds;
                    suspendTimestamp = 0;
                    // GC generation from the suspend event payload (if available) or estimate from pause duration
                    var gen = pauseMs > 100 ? "Gen2" : pauseMs > 10 ? "Gen1" : "Gen0";
                    SlowOperationTracker.Record("GC", $"Pause ({gen})", TimeSpan.FromMilliseconds(pauseMs));
                    break;

                case GCHeapStats:
                    if (e.Payload != null && e.Payload.Count >= 6)
                    {
                        // Payload: Gen0Size, Gen0Promoted, Gen1Size, Gen1Promoted, Gen2Size, Gen2Survived, LOHSize, ...
                        var gen0 = Convert.ToInt64(e.Payload[0]);
                        var gen1 = Convert.ToInt64(e.Payload[2]);
                        var gen2 = Convert.ToInt64(e.Payload[4]);
                        var totalMb = (gen0 + gen1 + gen2) / (1024.0 * 1024.0);
                        if (totalMb > 1024) // Only log if heap > 1 GB (noteworthy)
                            SlowOperationTracker.Record("GC", $"Heap={totalMb:F0}MB", TimeSpan.Zero);
                    }
                    break;
            }
        }
    }
}
