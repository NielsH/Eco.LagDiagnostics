namespace Eco.LagDiagnostics
{
    using Eco.Core.Plugins.Interfaces;
    using Eco.Core.Utils;
    using Eco.LagDiagnostics.Monitors;
    using Eco.Shared.Localization;
    using Eco.Shared.Logging;
    using Eco.Shared.Utils;

    [Localized(false, true)]
    public class LagDiagnosticsPlugin : Singleton<LagDiagnosticsPlugin>, IModKitPlugin, IInitializablePlugin
    {
        public string GetCategory() => Localizer.DoStr("Mods");

        public override string ToString() => "Lag Diagnostics";

        string IServerPlugin.GetStatus() => $"Monitoring (threshold: {SlowOperationTracker.ThresholdMs}ms, watchers: {SlowOperationTracker.WatcherCount})";

        public void Initialize(TimedTask timer)
        {
            SlowOperationTracker.Initialize();
            RpcPollingMonitor.Start();
            GCMonitor.Start();
            ThreadPoolMonitor.Start();

            Log.WriteLineLoc($"[LagDiag] Initialized. Monitoring: RPCs, GC pauses, thread pool. Threshold={SlowOperationTracker.ThresholdMs}ms.");
            Log.WriteLineLoc($"[LagDiag] Commands: /lagdiag status | /lagdiag threshold <ms> | /lagdiag watch | /lagdiag clear | /lagdiag test");
        }
    }
}
