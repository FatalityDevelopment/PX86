using System.Runtime.InteropServices;
using PX86;
using PX86.NESEmulator.Memory;

namespace PX86.NESEmulator.CPU
{
    public unsafe sealed partial class CPU : IDisposable
    {
        public const byte Carry = 1, Zero = 2, Interrupt = 4, Decimal = 8;
        public const byte Break = 16, Unused = 32, Overflow = 64, Negative = 128;

        public readonly Bus bus;
        public byte A, X, Y, SP, P;
        public RuntimeState* runState;
        public ushort PC { get => runState->Address; set => runState->Address = value; }
        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            public ushort Address;
            public uint GlobalIndex;
        }
        public bool Jammed;
        private int irqMaskAtPoll = -1;
        private int extraCycles;
        private bool pageCrossed;
        private byte currentMode;
        private bool immediateMode;
        private bool accumulatorMode;
        private byte immediateValue;
        private readonly byte[] instructionBytes = new byte[3];
        private readonly byte[] instructionWidths = new byte[256];
        private M6502.ICacheEntry* decodeCache;
        // The breakpoint cache (MemoryLayout.BREAKPOINT_*), read only while any is set.
        public BreakpointEntry* Breakpoints;
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;

        public void Dispose()
        {
            if (runState != null) NativeMemory.Free(runState);
            decodeCache = null;
            Breakpoints = BreakpointResume = null;
            runState = null;
        }

        public CPU(Bus memory)
        {
            bus = memory;
        }

        public void Init()
        {
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            decodeCache = (M6502.ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.ICACHE);
            Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.BREAKPOINTS);
            InitializeExecTable();
            // Use the authoritative assembly decoder once to cache instruction widths.
            byte[] probe = new byte[3];
            for (int opcode = 0; opcode < 256; opcode++)
            {
                int index = M6502.Fetch((byte)opcode);
                if (index < 0)
                    continue;
                probe[0] = (byte)opcode;
                M6502.ICacheEntry entry = default;
                if (M6502.FetchRegs(probe, 0, index, &entry) >= 0)
                    instructionWidths[opcode] = (byte)entry.Width;
            }
        }

        public void Reset()
        {

            A = X = Y = 0;
            SP = 0xFD;
            P = Interrupt | Unused;
            Jammed = false;
            irqMaskAtPoll = -1;
            pageCrossed = immediateMode = accumulatorMode = false;
            extraCycles = 0;
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = Debugger.Trace.Held(0);
            BreakpointResume = null;
            bus.Advance(7);
            runState->Address = (ushort)(bus.Read(0xFFFC) | (bus.Read(0xFFFD) << 8));
            runState->GlobalIndex = runState->Address;
        }
    }
}
