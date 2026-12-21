using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    // The IOP timers (root counters 0-5). The whole device runs as native code
    // (IopTimerNative): register access, the time advance, prescalers, events, IRQs, gates
    // and the blanking edges. This class constructs and resets that state, saves and loads
    // it, and calls the native entries for the managed callers (the main loop's slice
    // advance, the GS blanking callbacks, the managed register paths, the cycle clock).
    public unsafe partial class IOPTimers
    {
        private readonly HWController hw;
        public static IOPTimers instance;

        private static int IDX(int off) => off >> 2;

        // IOP HW base = 0x1F801000
        private const int T0_COUNT = 0x0100;
        private const int T0_MODE = 0x0104;
        private const int T0_TARGET = 0x0108;

        private const int T1_COUNT = 0x0110;
        private const int T1_MODE = 0x0114;
        private const int T1_TARGET = 0x0118;

        private const int T2_COUNT = 0x0120;
        private const int T2_MODE = 0x0124;
        private const int T2_TARGET = 0x0128;

        private const int T3_COUNT = 0x0480;
        private const int T3_MODE = 0x0484;
        private const int T3_TARGET = 0x0488;

        private const int T4_COUNT = 0x0490;
        private const int T4_MODE = 0x0494;
        private const int T4_TARGET = 0x0498;

        private const int T5_COUNT = 0x04A0;
        private const int T5_MODE = 0x04A4;
        private const int T5_TARGET = 0x04A8;

        private const uint MODE_IRQ_REPEAT = 0x0040;
        private const uint MODE_IRQ_TOGGLE = 0x0080;
        private const uint MODE_IRQ_FLAG = 0x0400;

        private static IopTimerNative.State* N => IopTimerNative.Ptr;

        private readonly TimerState[] timers = new TimerState[6];
        // Kept for the save format; nothing uses it.
        private uint iopTimerCycleRemainder;

        // IOP COUNT the timers were last brought up to; MTC0 r9 (interpreter and recompiled)
        // moves it by the same jump as COUNT.
        private static readonly uint* LastIOPCount = &IopTimerNative.Ptr->LastCount;
        internal static ulong LastIOPCountAddress => (ulong)LastIOPCount;

        private uint cycleActiveMask { get => N->ActiveMask; set => N->ActiveMask = value; }
        private bool hBlanking { get => N->HBlanking != 0; set => N->HBlanking = (byte)(value ? 1 : 0); }
        private bool vBlanking { get => N->VBlanking != 0; set => N->VBlanking = (byte)(value ? 1 : 0); }
        private uint deferredCycles { get => N->Deferred; set => N->Deferred = value; }
        private uint deferLimit { get => N->DeferLimit; set => N->DeferLimit = value; }
        // Monotonic IOP cycle clock: every COUNT delta the timers take, summed. Devices that
        // time themselves in IOP cycles (the CDVD drive) read this, never raw COUNT.
        private ulong iopCycleClock { get => N->CycleClock; set => N->CycleClock = value; }

        public ulong IopCycleClock
        {
            get
            {
                IopTimerNative.Advance();
                return iopCycleClock;
            }
        }

        public bool HasActiveCycleTimers => cycleActiveMask != 0;

        // A timer's register offsets; its prescaler remainder, latched IRQ mode and gate stop
        // are views of the native state.
        private struct TimerState
        {
            public int Index;
            public int CountOff;
            public int ModeOff;
            public int TargetOff;

            public uint DividerCounter
            {
                readonly get => N->Divider[Index];
                set => N->Divider[Index] = value;
            }
            public bool LatchedRepeat
            {
                readonly get => N->Repeat[Index] != 0;
                set => N->Repeat[Index] = (byte)(value ? 1 : 0);
            }
            public bool LatchedToggle
            {
                readonly get => N->Toggle[Index] != 0;
                set => N->Toggle[Index] = (byte)(value ? 1 : 0);
            }
            public bool Stopped
            {
                readonly get => N->Stopped[Index] != 0;
                set => N->Stopped[Index] = (byte)(value ? 1 : 0);
            }
        }

        public IOPTimers(HWController HW)
        {
            hw = HW;
            instance = this;
            IopTimerNative.Build();
            N->IopCount = (ulong)(hw.iop.CPr + 9);

            int[] countOff = { T0_COUNT, T1_COUNT, T2_COUNT, T3_COUNT, T4_COUNT, T5_COUNT };
            for (int i = 0; i < timers.Length; i++)
                timers[i] = new TimerState { Index = i, CountOff = countOff[i], ModeOff = countOff[i] + 4, TargetOff = countOff[i] + 8 };

            Reset();
            N->Ready = 1;
        }

        public void Reset()
        {
            for (int i = 0; i < timers.Length; i++)
            {
                WriteRaw(timers[i].CountOff, 0);
                WriteRaw(timers[i].ModeOff, MODE_IRQ_FLAG);
                WriteRaw(timers[i].TargetOff, 0);

                timers[i].DividerCounter = 0;
                timers[i].LatchedRepeat = false;
                timers[i].LatchedToggle = false;
                timers[i].Stopped = false;
            }

            hBlanking = false;
            vBlanking = false;
            iopTimerCycleRemainder = 0;
            iopCycleClock = 0;
            *LastIOPCount = hw.iop.CPr[9];
            deferredCycles = 0;
            deferLimit = 0;
            IopTimerNative.RefreshActive();
        }

        // size: 0=byte, 1=halfword, 2=word. The managed register paths: the timer word's own
        // address only (any other offset is plain storage there).
        public static uint ReadStatic(uint offset, int size)
        {
            int cls = RegisterClass(offset);
            if (cls < 0)
                return ReadRaw((int)(offset & 0x7FCu));
            uint value = IopTimerNative.Read((uint)cls);
            return size == 0 ? value & 0xFFu : size == 1 ? value & 0xFFFFu : value;
        }

        public static void WriteStatic(uint offset, uint value, int size)
        {
            int cls = RegisterClass(offset);
            if (cls < 0)
            {
                int off = (int)(offset & 0x7FCu);
                int shift = (int)((offset & 3u) * 8u);
                uint mask = size == 0 ? 0xFFu << shift : size == 1 ? 0xFFFFu << (shift & 16) : 0xFFFFFFFFu;
                uint lane = size == 0 ? (value & 0xFFu) << shift : size == 1 ? (value & 0xFFFFu) << (shift & 16) : value;
                WriteRaw(off, (ReadRaw(off) & ~mask) | lane);
                return;
            }
            IopTimerNative.Write((uint)cls, value, size);
        }

        // 0x20 + timer * 4 + register for a timer word's own address, -1 otherwise.
        private static int RegisterClass(uint offset)
        {
            offset &= 0x7FFu;
            int group = offset >= 0x100 && offset < 0x130 ? (int)(offset - 0x100) >> 4
                : offset >= 0x480 && offset < 0x4B0 ? 3 + ((int)(offset - 0x480) >> 4) : -1;
            int reg = (int)(offset >> 2) & 3;
            if (group < 0 || reg == 3 || (offset & 3u) != 0)
                return -1;
            return 0x20 + group * 4 + reg;
        }

        public static void HBlankStartStatic()
        {
            if (instance != null) IopTimerNative.HBlankStart();
        }

        public static void HBlankEndStatic()
        {
            if (instance != null) IopTimerNative.HBlankEnd();
        }

        public static void VBlankStartStatic()
        {
            if (instance != null) IopTimerNative.VBlankStart();
        }

        public static void VBlankEndStatic()
        {
            if (instance != null) IopTimerNative.VBlankEnd();
        }

        public uint Read(uint offset, int size) => ReadStatic(offset, size);

        public void Write(uint offset, uint value, int size) => WriteStatic(offset, value, size);

        // Brings every counting timer up to the IOP's current COUNT.
        public void Advance() => IopTimerNative.Advance();

        // The emulation loop's once-a-slice advance (cycles without an event in them are held
        // back and applied later, exactly as if ticked slice by slice).
        public void AdvanceSlice() => IopTimerNative.AdvanceSlice();

        // The cycles held back, applied.
        internal void Settle() => IopTimerNative.Settle();

        // Legacy EE-tick entries: the IOP's own COUNT is the timers' clock.
        public void AdvanceSynchronized(uint eeCycles) => IopTimerNative.Advance();

        public void AdvanceSynchronized(uint eeCycles, uint iopCycles) => IopTimerNative.Advance();

        public void Tick(uint cycles = 1) => IopTimerNative.Advance();

        private static uint ReadRaw(int off)
        {
            return RAM.IOP_HW_REGS[IDX(off)];
        }

        private static void WriteRaw(int off, uint value)
        {
            RAM.IOP_HW_REGS[IDX(off)] = value;
        }
    }
}
