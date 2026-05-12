namespace Eco.LagDiagnostics.Monitors
{
    using System;
    using System.Diagnostics;
    using System.Threading;
    using Eco.Shared.Logging;

    /// <summary>Monitors thread pool health. Detects starvation (work items queuing up
    /// because all threads are busy) and measures scheduling delay — how long a
    /// QueueUserWorkItem callback waits before it actually runs.</summary>
    static class ThreadPoolMonitor
    {
        static Timer? monitor;
        static int    lastStarvationWarning;

        public static void Start()
        {
            monitor = new Timer(_ => Check(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            GC.KeepAlive(monitor);
            Log.WriteLineLoc($"[LagDiag] Thread pool monitoring enabled.");
        }

        static void Check()
        {
            // Queue a work item and measure how long before it actually executes.
            // On a healthy server this is <1ms. Under starvation it can be 500ms+.
            var queuedAt = Stopwatch.GetTimestamp();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var delayMs = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
                if (delayMs >= SlowOperationTracker.ThresholdMs)
                    SlowOperationTracker.Record("ThreadPool", "SchedulingDelay", TimeSpan.FromMilliseconds(delayMs));
            });

            // Check pending work item count — high values indicate starvation
            var pending = ThreadPool.PendingWorkItemCount;
            ThreadPool.GetAvailableThreads(out var workerAvail, out var ioAvail);
            ThreadPool.GetMaxThreads(out var workerMax, out var ioMax);
            var workerBusy = workerMax - workerAvail;

            if (pending > 50)
            {
                var now = Environment.TickCount;
                if (now - lastStarvationWarning > 10_000) // Max once per 10 seconds
                {
                    lastStarvationWarning = now;
                    SlowOperationTracker.Record("ThreadPool", $"Starvation: pending={pending}, busy={workerBusy}/{workerMax}", TimeSpan.Zero);
                }
            }
        }
    }
}
