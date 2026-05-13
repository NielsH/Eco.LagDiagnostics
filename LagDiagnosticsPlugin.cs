namespace Eco.LagDiagnostics
{
    using Eco.Core.Plugins.Interfaces;
    using Eco.Core.Utils;
    using Eco.LagDiagnostics.Detour;
    using Eco.LagDiagnostics.Monitors;
    using Eco.Shared.Localization;
    using Eco.Shared.Logging;
    using Eco.Shared.Utils;

    [Localized(false, true)]
    public class LagDiagnosticsPlugin : Singleton<LagDiagnosticsPlugin>, IModKitPlugin, IInitializablePlugin
    {
        public string GetCategory() => Localizer.DoStr("Mods");

        public override string ToString() => "Lag Diagnostics";

        string IServerPlugin.GetStatus() => $"Monitoring (threshold: {SlowOperationTracker.ThresholdMs}ms, watchers: {SlowOperationTracker.WatcherCount}, detours: {(RpcTimingPatch.IsActive ? "active" : "polling")})";

        public void Initialize(TimedTask timer)
        {
            SlowOperationTracker.Initialize();

            // Try native detours first — gives full RPC execution timing + ViewRPC method names.
            // Falls back to RPCLogger polling if detours fail (e.g., incompatible runtime).
            if (RpcTimingPatch.TryApply())
                RpcTimingPatch.ScheduleRepatchChecks(); // monitor for tiered compilation and re-patch
            else
                RpcPollingMonitor.Start();

            GCMonitor.Start();
            ThreadPoolMonitor.Start();

            var mode = RpcTimingPatch.IsActive ? "native detours (full execution timing)" : "RPCLogger polling (serialization timing only)";
            Log.WriteLineLoc($"[LagDiag] Initialized. RPC mode: {mode}, threshold={SlowOperationTracker.ThresholdMs}ms.");
            Log.WriteLineLoc($"[LagDiag] Commands: /lagdiag status | /lagdiag threshold <ms> | /lagdiag watch | /lagdiag clear | /lagdiag test");
        }
    }
}
