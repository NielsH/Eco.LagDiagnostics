namespace Eco.LagDiagnostics
{
    using Eco.Gameplay.Players;
    using Eco.Gameplay.Systems.Chat;
    using Eco.Gameplay.Systems.Messaging.Chat.Commands;

    [ChatCommandHandler]
    static class LagDiagnosticsCommands
    {
        [ChatCommand("Lag diagnostics and slow operation monitoring", ChatAuthorizationLevel.Admin)]
        public static void LagDiag(IChatClient client) { }

        [ChatSubCommand("LagDiag", "Show slow operation summary", "lagstatus", ChatAuthorizationLevel.Admin)]
        public static void Status(User user)
        {
            user.MsgLocStr(SlowOperationTracker.GetReport());
        }

        [ChatSubCommand("LagDiag", "Set slow operation threshold in milliseconds (default: 50)", "lagthreshold", ChatAuthorizationLevel.Admin)]
        public static void Threshold(User user, int ms = 50)
        {
            SlowOperationTracker.ThresholdMs = ms;
            user.MsgLocStr($"Lag diagnostics threshold set to {ms}ms.");
        }

        [ChatSubCommand("LagDiag", "Clear all collected diagnostics data", "lagclear", ChatAuthorizationLevel.Admin)]
        public static void Clear(User user)
        {
            SlowOperationTracker.Clear();
            user.MsgLocStr("Lag diagnostics data cleared.");
        }

        [ChatSubCommand("LagDiag", "Enable real-time slow operation alerts in chat", "lagwatch", ChatAuthorizationLevel.Admin)]
        public static void Watch(User user)
        {
            if (SlowOperationTracker.AddWatcher(user))
                user.MsgLocStr($"Lag watch enabled. You'll see alerts for operations exceeding {SlowOperationTracker.ThresholdMs}ms.");
            else
                user.MsgLocStr("Lag watch is already enabled for you.");
        }

        [ChatSubCommand("LagDiag", "Disable real-time slow operation alerts", "lagunwatch", ChatAuthorizationLevel.Admin)]
        public static void Unwatch(User user)
        {
            if (SlowOperationTracker.RemoveWatcher(user))
                user.MsgLocStr("Lag watch disabled.");
            else
                user.MsgLocStr("Lag watch was not enabled for you.");
        }

        [ChatSubCommand("LagDiag", "Inject a fake slow operation to verify logging and alerts work", "lagtest", ChatAuthorizationLevel.Admin)]
        public static void Test(User user, int ms = 200)
        {
            SlowOperationTracker.Record("TEST", "SyntheticSlowOperation", System.TimeSpan.FromMilliseconds(ms));
            user.MsgLocStr($"Injected a fake {ms}ms slow operation. Check /lagdiag status and the log file.");
        }
    }
}
