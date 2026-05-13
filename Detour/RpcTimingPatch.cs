namespace Eco.LagDiagnostics.Detour
{
    using System;
    using System.Diagnostics;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Runtime.InteropServices;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Eco.Core.Controller;
    using Eco.Shared.Logging;
    using Eco.Shared.Networking;
    using Eco.Shared.Serialization;

    /// <summary>Native detours for HandleReceiveRPC and HandleViewRPC that measure actual execution time
    /// and capture inner ViewRPC method names. Bypasses Harmony/MonoMod entirely.</summary>
    static class RpcTimingPatch
    {
        delegate Task HandleReceiveRPCDelegate(INetClient client, BSONObject bson);
        delegate object? HandleViewRPCDelegate(INetClient client, int universalID, string methodIdOrName, BSONObject bson);

        static HandleReceiveRPCDelegate? callOriginalHandleRPC;
        static HandleViewRPCDelegate?    callOriginalHandleViewRPC;
        static NativeDetour?             rpcDetour;
        static NativeDetour?             viewRpcDetour;

        // Stored during initial setup — never call PrepareMethod/GetFunctionPointer on patched methods.
        static IntPtr rpcStableEntry;     // GetFunctionPointer() result (precode/stub)
        static IntPtr rpcPatchedAt;       // actual address we patched (after following precode)
        static IntPtr viewRpcStableEntry;
        static IntPtr viewRpcPatchedAt;

        // For re-patching after tiered compilation promotes Tier-0 → Tier-1.
        // We detect recompilation by following the precode JMP — when tiered compilation updates the
        // precode to jump to Tier-1 code instead of our patched Tier-0, we re-apply the detour there.
        static IntPtr rpcWrapperPtr;                // our wrapper's stable entry (precode), reused for re-patching
        static IntPtr viewRpcWrapperPtr;
        static volatile int repatchCount;

        // Call counters — if these stay at 0, the detour is being bypassed.
        static volatile int rpcInterceptCount;
        static volatile int viewRpcInterceptCount;

        /// <summary>Whether the native detours are active (vs. falling back to polling).</summary>
        public static bool IsActive => rpcDetour != null;

        /// <summary>Total calls intercepted by the HandleReceiveRPC wrapper.</summary>
        public static int RpcInterceptCount => rpcInterceptCount;

        /// <summary>Total calls intercepted by the HandleViewRPC wrapper.</summary>
        public static int ViewRpcInterceptCount => viewRpcInterceptCount;

        /// <summary>Number of times detours have been re-applied after tiered recompilation.</summary>
        public static int RepatchCount => repatchCount;

        /// <summary>Follows the full JMP chain from a precode to determine if the dispatch target has changed.
        /// Returns the new target address if recompilation was detected, or IntPtr.Zero if still in sync.
        /// Handles: precode → stubs → patched code → our wrapper (all recognized as "still in sync"),
        /// vs. precode → stubs → NEW code (recognized as "needs re-patch").</summary>
        static IntPtr FindRecompilationTarget(IntPtr stableEntry, IntPtr patchedAt, IntPtr wrapperPtr)
        {
            if (stableEntry == IntPtr.Zero) return IntPtr.Zero;

            // Follow the full JMP chain from the precode.
            var resolved = NativeDetour.ResolveNativeCode(stableEntry);

            // Couldn't follow any JMPs — precode format unrecognized, can't detect.
            if (resolved == stableEntry) return IntPtr.Zero;

            // Resolution ends at our patched address → still in sync.
            if (resolved == patchedAt) return IntPtr.Zero;

            // Resolution may have gone through our patch and ended at our wrapper's code.
            // (path: precode → [stubs] → patchedAt [our JMP] → wrapper precode → wrapper code)
            // This means callers DO go through our detour — no re-patching needed.
            var wrapperResolved = NativeDetour.ResolveNativeCode(wrapperPtr);
            if (resolved == wrapperResolved) return IntPtr.Zero;

            // Also check: the first hop from precode still leads to our patched address?
            var firstHop = NativeDetour.TryFollowJmp(stableEntry);
            if (firstHop == patchedAt) return IntPtr.Zero;

            // Resolution ended at a completely different address — this is the Tier-1 code.
            return resolved;
        }

        /// <summary>Checks if .NET tiered compilation has recompiled the target methods to new addresses
        /// and re-applies detours at the new Tier-1 code. Safe to call multiple times.
        /// Detection: follows the precode JMP chain — when it no longer leads through our patched
        /// address or our wrapper, the runtime has recompiled and rerouted to new code.</summary>
        public static bool TryRepatchAfterTieredCompilation()
        {
            if (!IsActive) return false;
            bool repatched = false;
            repatched |= TryRepatchRpc();
            repatched |= TryRepatchViewRpc();
            if (repatched) Interlocked.Increment(ref repatchCount);
            return repatched;
        }

        static bool TryRepatchRpc()
        {
            var target = FindRecompilationTarget(rpcStableEntry, rpcPatchedAt, rpcWrapperPtr);
            if (target == IntPtr.Zero) return false;
            try
            {
                Log.WriteLineLoc($"[LagDiag] Tiered recompilation detected for HandleReceiveRPC: precode resolves to 0x{target:X} (was patched at 0x{rpcPatchedAt:X})");

                // Don't dispose old detour — in-flight calls through old trampoline must stay valid.
                var newDetour = NativeDetour.ApplyAtAddress<HandleReceiveRPCDelegate>(target, rpcWrapperPtr, "HandleReceiveRPC");
                rpcDetour             = newDetour;
                rpcPatchedAt          = newDetour.PatchedAddress;
                callOriginalHandleRPC = (HandleReceiveRPCDelegate)newDetour.CallOriginal;

                Log.WriteLineLoc($"[LagDiag] Re-patched HandleReceiveRPC at 0x{rpcPatchedAt:X} (surviving tiered compilation).");
                return true;
            }
            catch (Exception e)
            {
                Log.WriteWarningLineLocStr($"[LagDiag] Failed to re-patch HandleReceiveRPC: {e.Message}");
                return false;
            }
        }

        static bool TryRepatchViewRpc()
        {
            var target = FindRecompilationTarget(viewRpcStableEntry, viewRpcPatchedAt, viewRpcWrapperPtr);
            if (target == IntPtr.Zero) return false;
            try
            {
                Log.WriteLineLoc($"[LagDiag] Tiered recompilation detected for HandleViewRPC: precode resolves to 0x{target:X} (was patched at 0x{viewRpcPatchedAt:X})");

                var newDetour = NativeDetour.ApplyAtAddress<HandleViewRPCDelegate>(target, viewRpcWrapperPtr, "HandleViewRPC");
                viewRpcDetour             = newDetour;
                viewRpcPatchedAt          = newDetour.PatchedAddress;
                callOriginalHandleViewRPC = (HandleViewRPCDelegate)newDetour.CallOriginal;

                Log.WriteLineLoc($"[LagDiag] Re-patched HandleViewRPC at 0x{viewRpcPatchedAt:X} (surviving tiered compilation).");
                return true;
            }
            catch (Exception e)
            {
                Log.WriteWarningLineLocStr($"[LagDiag] Failed to re-patch HandleViewRPC: {e.Message}");
                return false;
            }
        }

        /// <summary>Schedules background checks for tiered recompilation during the first 2 minutes.
        /// Tiered compilation can happen at any point after a method becomes "hot" — the JIT compiles
        /// in the background and updates the precode when ready.</summary>
        public static void ScheduleRepatchChecks()
        {
            if (!IsActive) return;
            Task.Run(async () =>
            {
                // Check frequently in the first 30s (tiered compilation usually happens early),
                // then continue checking every 10s for another 90s to catch late recompilation.
                int[] delaysMs = { 1000, 2000, 2000, 5000, 5000, 5000, 10000, 10000, 10000, 10000,
                                   10000, 10000, 10000, 10000, 10000, 10000, 10000, 10000 };
                foreach (var delay in delaysMs)
                {
                    await Task.Delay(delay);
                    if (TryRepatchAfterTieredCompilation())
                        Log.WriteLineLoc($"[LagDiag] Tiered compilation re-patch succeeded. Intercepts: {rpcInterceptCount} RPC, {viewRpcInterceptCount} ViewRPC.");
                }
                Log.WriteLineLoc($"[LagDiag] Tiered compilation monitoring done. Intercepts: {rpcInterceptCount} RPC, {viewRpcInterceptCount} ViewRPC, repatches: {repatchCount}.");
            });
        }

        /// <summary>Comprehensive diagnostics: intercept counts, precode analysis, patch integrity,
        /// and a reflection-based dispatch test.</summary>
        public static string GetPatchDiagnostics()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"--- Detour Diagnostics ---");
            sb.AppendLine($"RPC intercepts: {rpcInterceptCount}");
            sb.AppendLine($"ViewRPC intercepts: {viewRpcInterceptCount}");
            sb.AppendLine($"Re-patches (tiered compilation): {repatchCount}");
            sb.AppendLine();

            // Precode analysis — shows where the runtime ACTUALLY dispatches calls right now.
            sb.AppendLine("--- Precode Dispatch (where callers actually go) ---");
            CheckPrecodeDispatch(sb, "HandleReceiveRPC", rpcStableEntry, rpcPatchedAt);
            CheckPrecodeDispatch(sb, "HandleViewRPC", viewRpcStableEntry, viewRpcPatchedAt);
            sb.AppendLine();

            CheckPatchIntegrity(sb, "HandleReceiveRPC", rpcStableEntry, rpcPatchedAt);
            CheckPatchIntegrity(sb, "HandleViewRPC", viewRpcStableEntry, viewRpcPatchedAt);

            // Test if a reflection-based call reaches our detour.
            sb.AppendLine();
            sb.AppendLine("--- Dispatch Test ---");
            var rpcMethod = typeof(RPCManager).GetMethod(nameof(RPCManager.HandleReceiveRPC), BindingFlags.Public | BindingFlags.Static)!;
            var countBefore = rpcInterceptCount;
            try { rpcMethod.Invoke(null, new object?[] { null, BSONObject.New }); } catch { }
            var countAfter = rpcInterceptCount;
            sb.AppendLine(countAfter > countBefore
                ? $"Reflection call: intercepts {countBefore} → {countAfter} — DETOUR REACHABLE"
                : $"Reflection call: intercepts {countBefore} → {countAfter} — DETOUR UNREACHABLE (try /lagdiag repatch)");

            return sb.ToString();
        }

        static void CheckPrecodeDispatch(StringBuilder sb, string name, IntPtr stableEntry, IntPtr patchedAt)
        {
            if (stableEntry == IntPtr.Zero) { sb.AppendLine($"{name}: no precode stored"); return; }
            try
            {
                sb.AppendLine($"{name}:");
                sb.AppendLine($"  Precode at:      0x{stableEntry:X}");
                sb.AppendLine($"  Precode bytes:   {X64Decoder.DumpHex(stableEntry, 16)}");

                var firstHop = NativeDetour.TryFollowJmp(stableEntry);
                if (firstHop == IntPtr.Zero)
                {
                    sb.AppendLine($"  Precode target:  UNKNOWN (not a recognized JMP)");
                }
                else if (firstHop == patchedAt)
                {
                    sb.AppendLine($"  Precode target:  0x{firstHop:X} → OUR PATCH (detour active)");
                }
                else
                {
                    sb.AppendLine($"  Precode target:  0x{firstHop:X} → DIFFERENT ADDRESS (tiered recompilation!)");
                    sb.AppendLine($"  Expected:        0x{patchedAt:X}");
                    var resolved = NativeDetour.ResolveNativeCode(firstHop);
                    if (resolved != firstHop)
                        sb.AppendLine($"  Resolved target: 0x{resolved:X}");
                    sb.AppendLine($"  Target bytes:    {X64Decoder.DumpHex(resolved, 16)}");
                }
            }
            catch (Exception e) { sb.AppendLine($"  Error: {e.Message}"); }
        }

        static void CheckPatchIntegrity(StringBuilder sb, string name, IntPtr stableEntry, IntPtr patchedAt)
        {
            if (patchedAt == IntPtr.Zero) { sb.AppendLine($"{name}: no stored pointer"); return; }

            sb.AppendLine($"{name}:");
            sb.AppendLine($"  Stable entry (precode): 0x{stableEntry:X}");
            sb.AppendLine($"  Patched at (resolved):  0x{patchedAt:X}");

            var bytes = new byte[12];
            Marshal.Copy(patchedAt, bytes, 0, 12);
            bool intact = bytes[0] == 0x48 && bytes[1] == 0xB8 && bytes[10] == 0xFF && bytes[11] == 0xE0;
            sb.AppendLine($"  Patch: {(intact ? "INTACT" : "OVERWRITTEN by runtime!")}");
            sb.AppendLine($"  Bytes: {BitConverter.ToString(bytes)}");
        }

        /// <summary>Dumps the first 32 bytes of native code for each target method as hex for debugging.
        /// Uses stored pointers when detours are active — never calls PrepareMethod on patched methods
        /// (tiered recompilation on .NET 10 can invalidate the detour and segfault).</summary>
        public static string DumpTargetMethods()
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== Native Code Dump (first 32 bytes) ===");
            sb.AppendLine($"Detour status: {(IsActive ? "ACTIVE (patched)" : "inactive (polling fallback)")}");
            sb.AppendLine();

            DumpOneMethod(sb, "RPCManager.HandleReceiveRPC", rpcPatchedAt, () =>
            {
                var m = typeof(RPCManager).GetMethod(nameof(RPCManager.HandleReceiveRPC), BindingFlags.Public | BindingFlags.Static)!;
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
                return m.MethodHandle.GetFunctionPointer();
            });

            DumpOneMethod(sb, "ControllerManager.HandleViewRPC", viewRpcPatchedAt, () =>
            {
                var m = typeof(ControllerManager).GetMethod(
                    nameof(ControllerManager.HandleViewRPC), BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(INetClient), typeof(int), typeof(string), typeof(BSONObject) }, null)!;
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
                return m.MethodHandle.GetFunctionPointer();
            });

            return sb.ToString();
        }

        static void DumpOneMethod(StringBuilder sb, string name, IntPtr storedPtr, Func<IntPtr> resolvePtr)
        {
            try
            {
                // Use stored pointer if available (safe). Only call PrepareMethod when detours
                // are NOT active — calling it on a patched method can trigger recompilation → segfault.
                IntPtr ptr;
                if (storedPtr != IntPtr.Zero)
                {
                    ptr = storedPtr;
                    sb.AppendLine($"{name} @ 0x{ptr:X} (stored, {(IsActive ? "patched" : "unpatched")}):");
                }
                else
                {
                    ptr = resolvePtr();
                    sb.AppendLine($"{name} @ 0x{ptr:X} (resolved via reflection):");
                }

                sb.AppendLine($"  {X64Decoder.DumpHex(ptr, 32)}");

                // Only run patch analysis on unpatched code — patched code shows our JMP, not useful.
                if (!IsActive)
                {
                    var patch = X64Decoder.FindPatchBoundary(ptr, 12);
                    sb.AppendLine(patch != null
                        ? $"  Patch boundary: {patch.Value.TotalBytes} bytes, {patch.Value.Relocations.Length} relocations"
                        : "  Patch boundary: FAILED (unrelocatable instruction)");
                }
            }
            catch (Exception e) { sb.AppendLine($"  Error: {e.Message}"); }

            sb.AppendLine();
        }

        /// <summary>Attempts to apply native detours. Returns true if successful.</summary>
        public static bool TryApply()
        {
            try
            {
                ApplyHandleReceiveRPC();
                ApplyHandleViewRPC();
                Log.WriteLineLoc($"[LagDiag] Native detours applied — full RPC execution timing + ViewRPC method names enabled.");
                return true;
            }
            catch (Exception e)
            {
                // Clean up any partially applied patches.
                rpcDetour?.Dispose();
                viewRpcDetour?.Dispose();
                rpcDetour = null;
                viewRpcDetour = null;
                callOriginalHandleRPC = null;
                callOriginalHandleViewRPC = null;
                Log.WriteWarningLineLocStr($"[LagDiag] Native detour failed ({e.GetType().Name}: {e.Message}). Falling back to polling.");
                return false;
            }
        }

        static void ApplyHandleReceiveRPC()
        {
            var original    = typeof(RPCManager).GetMethod(nameof(RPCManager.HandleReceiveRPC), BindingFlags.Public | BindingFlags.Static)!;
            var replacement = typeof(RpcTimingPatch).GetMethod(nameof(HandleReceiveRPC_Wrapper), BindingFlags.NonPublic | BindingFlags.Static)!;

            // Store wrapper pointer for re-patching after tiered compilation.
            RuntimeHelpers.PrepareMethod(replacement.MethodHandle);
            rpcWrapperPtr = replacement.MethodHandle.GetFunctionPointer();

            // Store the stable entry (precode) before patching — used for tiered compilation detection.
            RuntimeHelpers.PrepareMethod(original.MethodHandle);
            rpcStableEntry = original.MethodHandle.GetFunctionPointer();

            rpcDetour = NativeDetour.Apply<HandleReceiveRPCDelegate>(original, replacement);
            callOriginalHandleRPC = (HandleReceiveRPCDelegate)rpcDetour.CallOriginal;
            rpcPatchedAt = rpcDetour.PatchedAddress;

            Log.WriteLineLoc($"[LagDiag] Patched RPCManager.HandleReceiveRPC at 0x{rpcPatchedAt:X} (precode: 0x{rpcStableEntry:X}).");
        }

        static void ApplyHandleViewRPC()
        {
            // Target the 4-parameter overload (the one that does the actual work).
            var original = typeof(ControllerManager).GetMethod(
                nameof(ControllerManager.HandleViewRPC),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(INetClient), typeof(int), typeof(string), typeof(BSONObject) },
                null)!;
            var replacement = typeof(RpcTimingPatch).GetMethod(nameof(HandleViewRPC_Wrapper), BindingFlags.NonPublic | BindingFlags.Static)!;

            RuntimeHelpers.PrepareMethod(replacement.MethodHandle);
            viewRpcWrapperPtr = replacement.MethodHandle.GetFunctionPointer();

            RuntimeHelpers.PrepareMethod(original.MethodHandle);
            viewRpcStableEntry = original.MethodHandle.GetFunctionPointer();

            viewRpcDetour = NativeDetour.Apply<HandleViewRPCDelegate>(original, replacement);
            callOriginalHandleViewRPC = (HandleViewRPCDelegate)viewRpcDetour.CallOriginal;
            viewRpcPatchedAt = viewRpcDetour.PatchedAddress;

            Log.WriteLineLoc($"[LagDiag] Patched ControllerManager.HandleViewRPC at 0x{viewRpcPatchedAt:X} (precode: 0x{viewRpcStableEntry:X}).");
        }

        // --- Player name resolution (Client.Name isn't on any interface we reference) ---

        static Func<INetClient, string?>? resolvePlayerName;

        /// <summary>Extracts the player name from a network client. Uses cached reflection since
        /// Client.Name is a concrete property not exposed on INetClient.</summary>
        static string? GetPlayerName(INetClient? client)
        {
            if (client == null) return null;
            var resolver = resolvePlayerName;
            if (resolver == null)
            {
                var prop = client.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                if (prop == null) { resolvePlayerName = _ => null; return null; }
                resolvePlayerName = resolver = c => { try { return (string?)prop.GetValue(c); } catch { return null; } };
            }
            return resolver(client);
        }

        // --- Wrapper methods (called instead of the originals) ---

        static Task HandleReceiveRPC_Wrapper(INetClient client, BSONObject bson)
        {
            var count = Interlocked.Increment(ref rpcInterceptCount);
            if (count <= 5)
                Log.WriteLineLoc($"[LagDiag] RPC intercepted (#{count})");

            // Extract player name and method name before calling original.
            var player = GetPlayerName(client);

            string methodName = "unknown";
            try { if (bson.TryGetValue("method", out var v)) methodName = v.StringValue ?? "unknown"; } catch { }

            // For ViewRPC/SyncedViewRPC, the method name is just a generic gateway.
            // The actual operation name is in args[1] (the methodIdOrName parameter).
            if (methodName is "ViewRPC" or "SyncedViewRPC")
            {
                try
                {
                    var args = bson["args"]?.ArrayValue;
                    if (args is { Count: >= 2 })
                    {
                        var innerRaw = args[1]?.StringValue;
                        if (innerRaw != null)
                            methodName = $"{methodName}:{RPCManager.ResolveMethodName(innerRaw)}";
                    }
                }
                catch { /* best-effort enrichment */ }
            }

            var start  = Stopwatch.GetTimestamp();
            var result = callOriginalHandleRPC!(client, bson);

            if (result == null || result.IsCompleted)
            {
                // Synchronous completion — record immediately.
                RecordRpc(methodName, start, player);
                return result!;
            }

            // Async — record when the task completes.
            result.ContinueWith(_ => RecordRpc(methodName, start, player), TaskContinuationOptions.ExecuteSynchronously);
            return result;
        }

        static void RecordRpc(string methodName, long startTimestamp, string? player)
        {
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
            SlowOperationTracker.Record("RPC", methodName, elapsed, player);
        }

        static object? HandleViewRPC_Wrapper(INetClient client, int universalID, string methodIdOrName, BSONObject bson)
        {
            var count = Interlocked.Increment(ref viewRpcInterceptCount);
            if (count <= 5)
                Log.WriteLineLoc($"[LagDiag] ViewRPC intercepted (#{count})");

            var player       = GetPlayerName(client);
            var resolvedName = RPCManager.ResolveMethodName(methodIdOrName);
            var start  = Stopwatch.GetTimestamp();
            var result = callOriginalHandleViewRPC!(client, universalID, methodIdOrName, bson);
            var elapsed = Stopwatch.GetElapsedTime(start);

            SlowOperationTracker.Record("ViewRPC", resolvedName, elapsed, player);
            return result;
        }
    }
}
