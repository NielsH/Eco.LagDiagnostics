namespace Eco.LagDiagnostics
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using Eco.Gameplay.Players;
    using Eco.Shared.Localization;
    using Eco.Shared.Logging;

    record struct SlowOperation(string Category, string Detail, double DurationMs, DateTime TimeUtc, int ThreadId, string? ThreadName);

    static class SlowOperationTracker
    {
        const int    MaxRecentOperations = 1000;
        const string LogSubDirectory     = "Mods/LagDiagnostics";
        const string LogFileName         = "slow_operations.log";

        static readonly ConcurrentQueue<SlowOperation>                    recentOps     = new();
        static readonly ConcurrentDictionary<string, CategoryStats>       categoryStats = new();
        static readonly ConcurrentDictionary<string, User>                watchers      = new();
        static readonly object                                            logLock       = new();

        static volatile int thresholdMs = 50;
        static string?      logFilePath;

        public static int ThresholdMs
        {
            get => thresholdMs;
            set => thresholdMs = Math.Max(0, value);
        }

        public static void Initialize()
        {
            try
            {
                var baseDir = Environment.CurrentDirectory;
                var logDir  = Path.Combine(baseDir, LogSubDirectory);
                Directory.CreateDirectory(logDir);
                logFilePath = Path.Combine(logDir, LogFileName);
                Log.WriteLineLoc($"[LagDiag] Log file: {logFilePath}");
            }
            catch (Exception e) { Log.WriteErrorLineLocStr($"[LagDiag] Failed to create log directory: {e.Message}"); }
        }

        public static void Record(string category, string detail, TimeSpan duration)
        {
            var ms = duration.TotalMilliseconds;
            if (ms < thresholdMs) return;

            var thread = System.Threading.Thread.CurrentThread;
            var op = new SlowOperation(category, detail, ms, DateTime.UtcNow, thread.ManagedThreadId, thread.Name);

            recentOps.Enqueue(op);
            while (recentOps.Count > MaxRecentOperations)
                recentOps.TryDequeue(out _);

            var key = $"{category}:{detail}";
            categoryStats.AddOrUpdate(key,
                _ => new CategoryStats(category, detail, 1, ms, ms, ms),
                (_, existing) => existing.Update(ms));

            LogToFile(op);
            NotifyWatchers(op);
        }

        public static string GetReport(int topN = 20)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== Lag Diagnostics Report (threshold: {thresholdMs}ms) ===");
            sb.AppendLine($"Monitoring: RPC (result serialization), GC pauses, ThreadPool health");
            sb.AppendLine($"Total slow operations tracked: {categoryStats.Values.Sum(c => c.Count)}");
            sb.AppendLine();

            var sorted = categoryStats.Values.OrderByDescending(c => c.MaxMs).Take(topN).ToList();
            if (sorted.Count == 0)
            {
                sb.AppendLine("No slow operations recorded yet.");
                return sb.ToString();
            }

            sb.AppendLine($"{"Category",-20} {"Detail",-35} {"Count",7} {"Max ms",10} {"Avg ms",10}");
            sb.AppendLine(new string('-', 86));
            foreach (var s in sorted)
                sb.AppendLine($"{s.Category,-20} {Truncate(s.Detail, 35),-35} {s.Count,7} {s.MaxMs,10:F3} {s.AvgMs,10:F3}");

            sb.AppendLine();
            sb.AppendLine("--- Recent slow operations (last 10) ---");
            foreach (var op in recentOps.Reverse().Take(10))
                sb.AppendLine($"  [{op.TimeUtc:HH:mm:ss.fff}] {op.Category}/{op.Detail} = {op.DurationMs:F3}ms (thread: {op.ThreadName ?? op.ThreadId.ToString()})");

            return sb.ToString();
        }

        public static void Clear()
        {
            while (recentOps.TryDequeue(out _)) { }
            categoryStats.Clear();
        }

        public static bool AddWatcher(User user)    => watchers.TryAdd(user.Name, user);
        public static bool RemoveWatcher(User user)  => watchers.TryRemove(user.Name, out _);
        public static int  WatcherCount              => watchers.Count;

        static void NotifyWatchers(SlowOperation op)
        {
            if (watchers.IsEmpty) return;
            foreach (var user in watchers.Values)
            {
                try { user.MsgLocStr($"[LagDiag] {op.Category}/{op.Detail} = {op.DurationMs:F3}ms (thread: {op.ThreadName ?? op.ThreadId.ToString()})"); }
                catch { watchers.TryRemove(user.Name, out _); }
            }
        }

        static volatile bool logErrorReported;

        static void LogToFile(SlowOperation op)
        {
            if (logFilePath == null) return;
            var line = $"{op.TimeUtc:yyyy-MM-dd HH:mm:ss.fff} | {op.Category,-20} | {op.Detail,-40} | {op.DurationMs,10:F3}ms | thread={op.ThreadName ?? op.ThreadId.ToString()}\n";
            try { lock (logLock) File.AppendAllText(logFilePath, line); }
            catch (Exception e)
            {
                if (!logErrorReported)
                {
                    logErrorReported = true;
                    Log.WriteErrorLineLocStr($"[LagDiag] Failed to write log file at '{logFilePath}': {e.Message}");
                }
            }
        }

        static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 3)] + "...";
    }

    class CategoryStats
    {
        public string Category { get; }
        public string Detail   { get; }
        public int    Count    { get; private set; }
        public double MaxMs    { get; private set; }
        public double MinMs    { get; private set; }
        public double TotalMs  { get; private set; }
        public double AvgMs    => this.Count > 0 ? this.TotalMs / this.Count : 0;

        public CategoryStats(string category, string detail, int count, double maxMs, double minMs, double totalMs)
        {
            this.Category = category;
            this.Detail   = detail;
            this.Count    = count;
            this.MaxMs    = maxMs;
            this.MinMs    = minMs;
            this.TotalMs  = totalMs;
        }

        public CategoryStats Update(double ms)
        {
            this.Count++;
            this.TotalMs += ms;
            if (ms > this.MaxMs) this.MaxMs = ms;
            if (ms < this.MinMs) this.MinMs = ms;
            return this;
        }
    }
}
