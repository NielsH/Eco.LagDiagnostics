namespace Eco.LagDiagnostics.Detour
{
    using System;
    using System.Reflection;
    using System.Reflection.Emit;
    using System.Runtime.CompilerServices;
    using System.Runtime.InteropServices;

    /// <summary>Redirects calls to one method to another by writing a JMP instruction at the start
    /// of the original method's native code. Creates a trampoline for calling the original.
    /// Supports relocating RIP-relative instructions in the patched prologue.
    /// Works on .NET 8/10 self-contained single-file deployments where Harmony/MonoMod cannot.</summary>
    class NativeDetour : IDisposable
    {
        const int JmpSize = 12; // mov rax, imm64 (10 bytes) + jmp rax (2 bytes)

        readonly IntPtr originalCode;
        readonly byte[] savedBytes;
        readonly int    patchSize;
        IntPtr          trampolineMemory;
        int             trampolineSize;
        bool            applied;

        /// <summary>Delegate that calls the original (unpatched) method via the trampoline.</summary>
        public Delegate CallOriginal { get; }

        /// <summary>The address that was actually patched (may differ from GetFunctionPointer if
        /// a precode redirect was followed to reach the real native code).</summary>
        public IntPtr PatchedAddress { get; }

        /// <summary>The original bytes at the patched address before our JMP was written.</summary>
        public byte[] SavedBytes => (byte[])this.savedBytes.Clone();

        NativeDetour(IntPtr originalCode, byte[] savedBytes, int patchSize,
                     IntPtr trampolineMemory, int trampolineSize, Delegate callOriginal)
        {
            this.originalCode     = originalCode;
            this.PatchedAddress   = originalCode;
            this.savedBytes       = savedBytes;
            this.patchSize        = patchSize;
            this.trampolineMemory = trampolineMemory;
            this.trampolineSize   = trampolineSize;
            this.CallOriginal     = callOriginal;
            this.applied          = true;
        }

        /// <summary>Creates and applies a native detour. <typeparamref name="TDelegate"/> must match the
        /// original method's signature. Returns a NativeDetour whose <see cref="CallOriginal"/> property
        /// is a <typeparamref name="TDelegate"/> that invokes the original method.</summary>
        public static NativeDetour Apply<TDelegate>(MethodInfo original, MethodInfo replacement)
            where TDelegate : Delegate
        {
            // Ensure both methods are JIT-compiled to native code.
            RuntimeHelpers.PrepareMethod(original.MethodHandle);
            RuntimeHelpers.PrepareMethod(replacement.MethodHandle);

            var stableEntry = original.MethodHandle.GetFunctionPointer();
            var replPtr     = replacement.MethodHandle.GetFunctionPointer();

            // GetFunctionPointer() returns the "stable entry point" (precode/stub), which may not be
            // in the actual call path after tiered compilation backpatches call sites. Follow any JMP
            // chain to find the real native code that callers are dispatched to.
            var origPtr = ResolveNativeCode(stableEntry);
            if (origPtr != stableEntry)
                Eco.Shared.Logging.Log.WriteLineLoc(
                    $"[LagDiag] Followed precode 0x{stableEntry:X} → native code 0x{origPtr:X} (delta={origPtr.ToInt64() - stableEntry.ToInt64()})");

            return ApplyAtAddress<TDelegate>(origPtr, replPtr, $"{original.DeclaringType?.Name}.{original.Name}");
        }

        /// <summary>Creates and applies a native detour at an already-resolved native code address.
        /// Use for re-patching after tiered recompilation without calling PrepareMethod on patched methods.</summary>
        public static NativeDetour ApplyAtAddress<TDelegate>(IntPtr nativeCode, IntPtr replacementPtr, string? methodName = null)
            where TDelegate : Delegate
        {
            // Find a safe patch boundary, tracking any RIP-relative instructions for relocation.
            var patchResult = X64Decoder.FindPatchBoundary(nativeCode, JmpSize);
            if (patchResult == null)
                throw new InvalidOperationException(
                    $"Cannot detour {methodName ?? "method"} at 0x{nativeCode:X}: " +
                    $"unrelocatable instruction in the first {JmpSize} bytes. " +
                    $"Bytes: {X64Decoder.DumpHex(nativeCode, 32)}");

            int patchSize = patchResult.Value.TotalBytes;
            var relocations = patchResult.Value.Relocations;

            // Save original bytes before we overwrite them.
            byte[] savedBytes = new byte[patchSize];
            Marshal.Copy(nativeCode, savedBytes, 0, patchSize);

            // Build trampoline: saved prologue bytes + JMP back to (original + patchSize).
            // When relocations exist, allocate near original code so 32-bit displacements still reach.
            int trampolineSize = patchSize + JmpSize;
            var trampoline = relocations.Length > 0
                ? MemoryHelper.AllocateExecutableNear(nativeCode, trampolineSize)
                : MemoryHelper.AllocateExecutable(trampolineSize);
            try
            {
                // Copy the saved prologue to the trampoline.
                Marshal.Copy(savedBytes, 0, trampoline, patchSize);

                // Adjust RIP-relative displacements for the trampoline's address.
                foreach (var reloc in relocations)
                    RelocateRipRelative(nativeCode, trampoline, reloc);

                // Append absolute JMP back to the rest of the original method.
                WriteAbsoluteJmp(trampoline + patchSize, nativeCode + patchSize);

                // Create a managed delegate that calls the trampoline via IL calli.
                var callOriginal = CreateCalliDelegate<TDelegate>(trampoline);

                // Overwrite the method's start with a JMP to our replacement.
                MemoryHelper.MakeWritable(nativeCode, patchSize);
                WriteAbsoluteJmp(nativeCode, replacementPtr);
                for (int i = JmpSize; i < patchSize; i++)
                    Marshal.WriteByte(nativeCode + i, 0x90); // NOP-fill for clean disassembly

                return new NativeDetour(nativeCode, savedBytes, patchSize, trampoline, trampolineSize, callOriginal);
            }
            catch
            {
                MemoryHelper.FreeExecutable(trampoline, trampolineSize);
                throw;
            }
        }

        /// <summary>Removes the detour and restores the original method.</summary>
        public void Dispose()
        {
            if (!this.applied) return;
            this.applied = false;

            MemoryHelper.MakeWritable(this.originalCode, this.patchSize);
            Marshal.Copy(this.savedBytes, 0, this.originalCode, this.patchSize);

            if (this.trampolineMemory != IntPtr.Zero)
            {
                MemoryHelper.FreeExecutable(this.trampolineMemory, this.trampolineSize);
                this.trampolineMemory = IntPtr.Zero;
            }
        }

        /// <summary>Writes: mov rax, imm64; jmp rax (12 bytes total).</summary>
        static unsafe void WriteAbsoluteJmp(IntPtr site, IntPtr target)
        {
            byte* p = (byte*)site;
            p[0] = 0x48; p[1] = 0xB8;                   // REX.W mov rax, imm64
            *(long*)(p + 2) = target.ToInt64();
            p[10] = 0xFF; p[11] = 0xE0;                  // jmp rax
        }

        /// <summary>Adjusts a RIP-relative 32-bit displacement in the trampoline so it points to the
        /// same absolute target as the original instruction at a different address.</summary>
        static unsafe void RelocateRipRelative(IntPtr origBase, IntPtr trampolineBase, Relocation reloc)
        {
            // Read the original 32-bit displacement.
            int origDisp = *(int*)(origBase + reloc.InstrOffset + reloc.DispOffset);

            // RIP-relative target = instruction end address + displacement.
            long origInstrEnd   = (origBase + reloc.InstrOffset + reloc.InstrLength).ToInt64();
            long absoluteTarget = origInstrEnd + origDisp;

            // New displacement from the trampoline's copy of the instruction.
            long newInstrEnd = (trampolineBase + reloc.InstrOffset + reloc.InstrLength).ToInt64();
            long newDisp     = absoluteTarget - newInstrEnd;

            if (newDisp > int.MaxValue || newDisp < int.MinValue)
                throw new InvalidOperationException(
                    $"RIP-relative relocation overflow: target 0x{absoluteTarget:X} unreachable " +
                    $"from trampoline at 0x{newInstrEnd:X} (delta=0x{newDisp:X}). " +
                    "Trampoline is too far from original code.");

            *(int*)(trampolineBase + reloc.InstrOffset + reloc.DispOffset) = (int)newDisp;
        }

        /// <summary>Follows JMP chains from a stable entry point (precode/stub) to find the actual native
        /// code that callers are dispatched to after tiered compilation backpatching.
        /// Handles: E9 rel32, EB rel8, 48 B8 imm64 + FF E0, FF 25 [rip+disp32].</summary>
        public static IntPtr ResolveNativeCode(IntPtr entryPoint, int maxHops = 5)
        {
            var current = entryPoint;
            for (int i = 0; i < maxHops; i++)
            {
                var target = TryFollowJmp(current);
                if (target == IntPtr.Zero || target == current) break;
                current = target;
            }
            return current;
        }

        /// <summary>If the code at <paramref name="addr"/> starts with a JMP instruction, returns
        /// the target address. Otherwise returns IntPtr.Zero.</summary>
        public static IntPtr TryFollowJmp(IntPtr addr)
        {
            var bytes = new byte[16];
            Marshal.Copy(addr, bytes, 0, 16);

            // E9 rel32 (JMP near)
            if (bytes[0] == 0xE9)
                return addr + 5 + BitConverter.ToInt32(bytes, 1);

            // EB rel8 (JMP short)
            if (bytes[0] == 0xEB)
                return addr + 2 + (sbyte)bytes[1];

            // 48 B8 imm64; FF E0 (MOV RAX, imm64; JMP RAX)
            if (bytes[0] == 0x48 && bytes[1] == 0xB8 && bytes[10] == 0xFF && bytes[11] == 0xE0)
                return new IntPtr(BitConverter.ToInt64(bytes, 2));

            // FF 25 disp32 (JMP [RIP+disp32] — indirect through memory slot)
            if (bytes[0] == 0xFF && bytes[1] == 0x25)
            {
                int disp  = BitConverter.ToInt32(bytes, 2);
                var slot  = addr + 6 + disp;
                return Marshal.ReadIntPtr(slot);
            }

            // 49 BB imm64; 41 FF E3 (MOV R11, imm64; JMP R11) — common CoreCLR stub pattern
            if (bytes[0] == 0x49 && bytes[1] == 0xBB && bytes[10] == 0x41 && bytes[11] == 0xFF && bytes[12] == 0xE3)
                return new IntPtr(BitConverter.ToInt64(bytes, 2));

            // 49 BA imm64; 41 FF E2 (MOV R10, imm64; JMP R10) — CoreCLR StubPrecode pattern
            if (bytes[0] == 0x49 && bytes[1] == 0xBA && bytes[10] == 0x41 && bytes[11] == 0xFF && bytes[12] == 0xE2)
                return new IntPtr(BitConverter.ToInt64(bytes, 2));

            return IntPtr.Zero; // not a recognized JMP — this is actual code
        }

        /// <summary>Creates a managed delegate that calls the native trampoline using DynamicMethod + calli.
        /// The calli uses managed calling convention so the JIT emits a simple call instruction.</summary>
        static TDelegate CreateCalliDelegate<TDelegate>(IntPtr target) where TDelegate : Delegate
        {
            var invoke     = typeof(TDelegate).GetMethod("Invoke")!;
            var returnType = invoke.ReturnType;
            var paramTypes = Array.ConvertAll(invoke.GetParameters(), p => p.ParameterType);

            var dm = new DynamicMethod("NativeTrampoline", returnType, paramTypes,
                typeof(NativeDetour).Module, skipVisibility: true);
            var il = dm.GetILGenerator();

            for (int i = 0; i < paramTypes.Length; i++)
                il.Emit(OpCodes.Ldarg, i);

            il.Emit(OpCodes.Ldc_I8, target.ToInt64());
            il.Emit(OpCodes.Conv_I);
            il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, returnType, paramTypes, null);
            il.Emit(OpCodes.Ret);

            return dm.CreateDelegate<TDelegate>();
        }
    }

    /// <summary>Cross-platform memory protection and executable memory allocation.</summary>
    static class MemoryHelper
    {
        /// <summary>Makes a region of memory readable, writable, and executable.</summary>
        public static void MakeWritable(IntPtr address, int size)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                WindowsMakeWritable(address, size);
            else
                LinuxMakeWritable(address, size);
        }

        /// <summary>Allocates a block of executable memory.</summary>
        public static IntPtr AllocateExecutable(int size)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return WindowsAllocExecutable(size);
            else
                return LinuxAllocExecutable(size);
        }

        /// <summary>Allocates executable memory within ~2GB of <paramref name="nearTarget"/> so that
        /// 32-bit RIP-relative displacements can still reach their original targets.</summary>
        public static IntPtr AllocateExecutableNear(IntPtr nearTarget, int size)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return WindowsAllocExecutableNear(nearTarget, size);
            else
                return LinuxAllocExecutableNear(nearTarget, size);
        }

        /// <summary>Frees a block of executable memory.</summary>
        public static void FreeExecutable(IntPtr address, int size)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                WindowsFreeExecutable(address);
            else
                LinuxFreeExecutable(address, size);
        }

        // --- Near-allocation helpers ---

        const long MaxRelocDistance = 0x7FFF_0000L; // ~2GB minus safety margin

        static IntPtr LinuxAllocExecutableNear(IntPtr nearTarget, int size)
        {
            long target   = nearTarget.ToInt64();
            long pageSize = 4096;

            // Try hint addresses at increasing distances from target. The Linux kernel
            // usually honors mmap hints when the virtual address region is free.
            long[] deltas = { 0x1000, 0x10000, 0x100000, 0x1000000,
                              0x10000000, 0x20000000, 0x40000000 };
            foreach (long delta in deltas)
            {
                foreach (long sign in new long[] { -1, 1 })
                {
                    long hint = (target + sign * delta) & ~(pageSize - 1);
                    if (hint < pageSize) continue;

                    var ptr = mmap(new IntPtr(hint), (nuint)size, PROT_READ | PROT_WRITE | PROT_EXEC,
                        MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
                    if (ptr == new IntPtr(-1)) continue;
                    if (Math.Abs(ptr.ToInt64() - target) < MaxRelocDistance) return ptr;
                    munmap(ptr, (nuint)size); // kernel didn't honor hint, too far
                }
            }

            // Fallback: allocate anywhere — RelocateRipRelative will validate displacement range.
            return LinuxAllocExecutable(size);
        }

        static IntPtr WindowsAllocExecutableNear(IntPtr nearTarget, int size)
        {
            long target      = nearTarget.ToInt64();
            long granularity = 0x10000; // 64KB allocation granularity on Windows

            long[] deltas = { 0x10000, 0x100000, 0x1000000,
                              0x10000000, 0x20000000, 0x40000000 };
            foreach (long delta in deltas)
            {
                foreach (long sign in new long[] { -1, 1 })
                {
                    long candidate = (target + sign * delta) & ~(granularity - 1);
                    if (candidate < granularity) continue;

                    var ptr = VirtualAlloc(new IntPtr(candidate), (nuint)size,
                        MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                    if (ptr == IntPtr.Zero) continue;
                    if (Math.Abs(ptr.ToInt64() - target) < MaxRelocDistance) return ptr;
                    VirtualFree(ptr, 0, MEM_RELEASE); // too far
                }
            }

            // Fallback
            return WindowsAllocExecutable(size);
        }

        // --- Linux (mmap / mprotect / munmap) ---

        const int PROT_READ  = 0x1, PROT_WRITE = 0x2, PROT_EXEC = 0x4;
        const int MAP_PRIVATE = 0x02, MAP_ANONYMOUS = 0x20;

        [DllImport("libc", SetLastError = true)]
        static extern int mprotect(IntPtr addr, nuint len, int prot);

        [DllImport("libc", SetLastError = true)]
        static extern IntPtr mmap(IntPtr addr, nuint length, int prot, int flags, int fd, long offset);

        [DllImport("libc", SetLastError = true)]
        static extern int munmap(IntPtr addr, nuint length);

        static void LinuxMakeWritable(IntPtr address, int size)
        {
            long pageSize = 4096;
            long addr     = address.ToInt64();
            long aligned  = addr & ~(pageSize - 1);
            long end      = (addr + size + pageSize - 1) & ~(pageSize - 1);
            int result    = mprotect(new IntPtr(aligned), (nuint)(end - aligned), PROT_READ | PROT_WRITE | PROT_EXEC);
            if (result != 0)
                throw new InvalidOperationException($"mprotect failed at 0x{aligned:X} with errno {Marshal.GetLastPInvokeError()}");
        }

        static IntPtr LinuxAllocExecutable(int size)
        {
            var ptr = mmap(IntPtr.Zero, (nuint)size, PROT_READ | PROT_WRITE | PROT_EXEC,
                MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
            if (ptr == new IntPtr(-1))
                throw new InvalidOperationException($"mmap failed with errno {Marshal.GetLastPInvokeError()}");
            return ptr;
        }

        static void LinuxFreeExecutable(IntPtr address, int size) => munmap(address, (nuint)size);

        // --- Windows (VirtualProtect / VirtualAlloc / VirtualFree) ---

        const uint PAGE_EXECUTE_READWRITE = 0x40;
        const uint MEM_COMMIT  = 0x1000, MEM_RESERVE = 0x2000;
        const uint MEM_RELEASE = 0x8000;

        [DllImport("kernel32", SetLastError = true)]
        static extern bool VirtualProtect(IntPtr lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect);

        [DllImport("kernel32", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32", SetLastError = true)]
        static extern bool VirtualFree(IntPtr lpAddress, nuint dwSize, uint dwFreeType);

        static void WindowsMakeWritable(IntPtr address, int size)
        {
            if (!VirtualProtect(address, (nuint)size, PAGE_EXECUTE_READWRITE, out _))
                throw new InvalidOperationException($"VirtualProtect failed with error {Marshal.GetLastWin32Error()}");
        }

        static IntPtr WindowsAllocExecutable(int size)
        {
            var ptr = VirtualAlloc(IntPtr.Zero, (nuint)size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (ptr == IntPtr.Zero)
                throw new InvalidOperationException($"VirtualAlloc failed with error {Marshal.GetLastWin32Error()}");
            return ptr;
        }

        static void WindowsFreeExecutable(IntPtr address) => VirtualFree(address, 0, MEM_RELEASE);
    }
}
