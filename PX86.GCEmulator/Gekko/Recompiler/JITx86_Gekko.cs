using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    // Gekko x64 compiler. The live game runner uses the native chain in
    // X86Chain.cs; this file also retains the isolated register-block test API.
    // No interpreter dispatch exists in recompiler mode.
    public static unsafe partial class JITx86_Gekko
    {
        public static int DefaultLinearScanLimit = 2048;
        private const uint CommitReserve = 0x3000, CommitOnly = 0x1000, ReserveOnly = 0x2000, Decommit = 0x4000;
        private const uint PageNoAccess = 0x01;
        private const uint PageReadWrite = 0x04;
        private const uint PageExecuteRead = 0x20;
        private const uint PageExecuteReadWrite = 0x40;
        private const uint Release = 0x8000;
        // One executable arena, reserved when the native chain is created and
        // committed in steps as it fills (CommitArena). A full arena flushes
        // the code cache from the dispatcher (no compiled block is running).
        private const int ExecutableArenaSize = 512 * 1024 * 1024;
        private const int ExecutableAlignment = 16;
        private static nint executableArena;
        private static int executableArenaUsed, coldArenaUsed;
        private static bool executableArenaFull;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint VirtualAlloc(nint address, nuint bytes, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualProtect(nint address, nuint bytes, uint protect, out uint oldProtect);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(nint address, nuint bytes, uint type);

        // x64 code that adjusts RSP or calls another function is non-leaf code.
        // Windows requires a registered RUNTIME_FUNCTION/UNWIND_INFO to unwind
        // through generated frames (exceptions, stack walks and reverse P/Invoke).
        [DllImport("kernel32.dll", EntryPoint = "RtlAddFunctionTable")]
        private static extern byte RtlAddFunctionTable(nint functionTable, uint count, ulong baseAddress);
        [DllImport("kernel32.dll", EntryPoint = "RtlDeleteFunctionTable")]
        private static extern byte RtlDeleteFunctionTable(nint functionTable);

        // Only allocation and disposal touch this table; it is not part of
        // instruction execution or the native resolver's fast path.
        private static readonly Dictionary<nint, nint> unwindTables = new();

        public sealed class NativeBlock : IDisposable
        {
            private nint executable;
            private readonly bool pooled;
            private readonly uint[] source;
            public readonly uint Address;
            public readonly uint PhysicalPage;
            public readonly int BackingIndex;
            internal nint Entry => executable;
            public readonly int Count;
            internal NativeBlock(uint address, uint[] words, nint entry, uint physicalPage = uint.MaxValue,
                int backingIndex = -1, bool pooled = false, int count = -1)
            {
                this.pooled = pooled;
                Address = address;
                PhysicalPage = physicalPage;
                BackingIndex = backingIndex;
                Count = count < 0 ? words.Length : count;
                // Only standalone comparison tests retain source words. The
                // native chain uses instruction-cache validity and retains no
                // per-block copy or pinned snapshot of its source instructions.
                source = pooled ? Array.Empty<uint>() : words;
                executable = entry;
            }

            public bool Matches(ReadOnlySpan<uint> code)
            {
                if (pooled || code.Length < source.Length) return false;
                return code.Slice(0, source.Length).SequenceEqual(source);
            }

            public bool Matches(Assembly.ICacheEntry[] decoded)
            {
                if (pooled || decoded.Length < source.Length) return false;
                for (int i = 0; i < source.Length; i++)
                    if (decoded[i].Raw32 != source[i]) return false;
                return true;
            }

            // Can be used for native-vs-interpreter arithmetic tests. Execution
            // changes the architectural registers (GPR/CR0 as appropriate),
            // but does NOT retire guest cycles,
            // advance the PC, or process interrupts. The production chain will
            // own those side effects at instruction-accurate boundaries.
            public int ExecuteRegisters(Gekko cpu)
            {
                if (executable == 0 || cpu.GPr == null)
                    return Gekko.HardwareUnavailable;
                ((delegate* unmanaged<nint, void>)executable)((nint)cpu.GPr);
                return 0;
            }

            public void Dispose()
            {
                if (executable != 0)
                {
                    // A pooled entry lives inside a slab and is retired only
                    // after all CPU ICache heads have been cleared at stop/reset.
                    if (!pooled) FreeExecutable(executable);
                    executable = 0;
                }
            }
        }

        public static int CompileIntegerBlock(Gekko cpu, uint address, out NativeBlock? block)
        {
            block = null;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return Gekko.HardwareUnavailable;
            int scanned = X86BlockScanner.Scan(cpu, address, 64, out X86BlockScanner.Block? scan);
            if (scanned != 0 || scan == null)
                return scanned;
            X64Emitter emitter = new();
            // Standalone blocks keep a balanced Win64 prologue/epilogue
            // (RBX/R12 saved) around the integer body.
            emitter.BeginStandalone();
            // A native register block is complete or unavailable. Never
            // publish a prefix of decoded instructions and silently drop the rest.
            for (int i = 0; i < scan.Instructions.Length; i++)
            {
                Assembly.ICacheEntry op = scan.Instructions[i];
                if (!emitter.EmitInteger(ref op))
                {
                    cpu.LastError = $"Gekko JIT register block unavailable (-2) at 0x{unchecked(address + (uint)(i * 4)):X8}: 0x{op.Raw32:X8}.";
                    return Gekko.HardwareUnavailable;
                }
            }
            emitter.FinishStandalone();
            nint memory = AllocateCode(emitter.Code.ToArray());
            if (memory == 0)
                return Gekko.HardwareUnavailable;
            block = new NativeBlock(address, scan.SourceWords, memory);
            return 0;
        }
    }
}
