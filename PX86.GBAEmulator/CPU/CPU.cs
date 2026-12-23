using System.Runtime.InteropServices;
using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU : IDisposable
    {
        public const int HardwareUnavailable = -2;
        public const int SP = 13, LR = 14, PC = 15, DATA = 16, TMP = 17, DMA = 18;
        public const uint N = 0x80000000, Z = 0x40000000, C = 0x20000000, V = 0x10000000;
        public const uint I = 0x80, F = 0x40, T = 0x20;

        public readonly Bus bus;
        public bool UseBIOS;
        public string LastError = string.Empty;
        private readonly NoBios noBios;
        private const uint CacheIWRAM = 0x40000;
        internal const uint CacheEntries = CacheIWRAM + 0x8000;
        private const uint NoCache = uint.MaxValue;
        private ARM7TDMI.ICacheEntry* decodeCache;
        // The breakpoint cache (MemoryLayout.BREAKPOINT_*), read only while any is set.
        public BreakpointEntry* Breakpoints;
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        // A memory watch hit by this CPU (or the firmware acting for it): RunX holds right after
        // the instruction (Debugger.MemoryWatches).
        internal bool WatchHold;
        // Only nested firmware callbacks use a stop address inside BIOS space.
        private uint activeRunStopAddress = uint.MaxValue;

        // Called by instructions that actually write PC, never by sequential instruction execution.
        private int DispatchFirmwareBranch(uint sourceAddress)
        {
            uint target = runState->Address;
            if (!UseBIOS && target < 0x4000 && target != activeRunStopAddress)
            {
                if (!noBios.TryExecuteRedirect(target, out int redirectResult))
                {
                    LastError = $"GBA BIOS HLE: unmapped firmware branch 0x{target:X8} from 0x{sourceAddress:X8}, opcode 0x{runState->Opcode:X8}, LR 0x{GPr[LR].u32:X8}.";
                    return HardwareUnavailable;
                }
                else if (redirectResult < 0)
                {
                    return redirectResult;
                }
            }

            runState->GlobalIndex = RAMIndex(runState->Address);
            return 0;
        }


        // GlobalIndex is a physical RAM byte index, or NoCache for ROM/MMIO/BIOS.
        private static uint RAMIndex(uint address)
        {
            return (address >> 24) switch
            {
                2 => address & 0x3ffffu,
                3 => CacheIWRAM + (address & 0x7fffu),
                _ => NoCache
            };
        }

        public long DecodeMisses;
        public delegate* managed<CPU, ref ARM7TDMI.ICacheEntry, int>[] ExecTable = null!;
        private GCHandle registerPin;
        private uint* banked;
        internal uint* SPSR;

        public Register* GPr;
        public uint* CPSR;
        public RuntimeState* runState;
        public uint Position { get => runState->Address; set => runState->Address = value; }

        public CPU(Bus memory)
        {
            bus = memory;
            noBios = new NoBios(this);
        }

        public void Dispose()
        {
            if (runState != null)
                NativeMemory.Free(runState);

            runState = null;
            decodeCache = null;
            if (registerPin.IsAllocated)
                registerPin.Free();

            GPr = null;
            CPSR = null;
            banked = null;
            SPSR = null;
        }
    }
}
