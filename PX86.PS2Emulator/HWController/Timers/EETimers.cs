using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    // The EE timers 0-3. The whole device runs as native code (EeTimerNative): register
    // access, the time advance, prescalers, events and their interrupts, H-blank counting,
    // gates and the blanking edges. This class constructs and resets that state, saves and
    // loads it, and calls the native entries for the managed callers (the main loop's slice
    // advance, the GS blanking callbacks, the managed register paths).
    public sealed unsafe partial class EETimers
    {
        public static EETimers instance;

        // EE timer register layout from 0x10000000 HW base.
        public const uint TIMER0_BASE = 0x0000;
        public const uint TIMER1_BASE = 0x0800;
        public const uint TIMER2_BASE = 0x1000;
        public const uint TIMER3_BASE = 0x1800;

        public const uint COUNT = 0x00;
        public const uint MODE = 0x10;
        public const uint COMP = 0x20;
        public const uint HOLD = 0x30;

        private static EeTimerNative.State* N => EeTimerNative.Ptr;

        private readonly HWController hw;
        private readonly TimerUnit[] timers = new TimerUnit[4];

        // EE COUNT the timers were last brought up to; MTC0 COUNT (interpreter and
        // recompiled) moves it by the same jump as COUNT.
        private static readonly uint* LastEECount = &EeTimerNative.Ptr->LastCount;
        internal static ulong LastEECountAddress => (ulong)LastEECount;

        private uint activeMask { get => N->ActiveMask; set => N->ActiveMask = value; }
        private bool hBlanking { get => N->HBlanking != 0; set => N->HBlanking = (byte)(value ? 1 : 0); }
        private bool vBlanking { get => N->VBlanking != 0; set => N->VBlanking = (byte)(value ? 1 : 0); }
        private uint deferredCycles { get => N->Deferred; set => N->Deferred = value; }
        private uint deferLimit { get => N->DeferLimit; set => N->DeferLimit = value; }

        public bool HasActiveCycleTimers => activeMask != 0;

        public EETimers(HWController HW)
        {
            hw = HW;
            instance = this;
            EeTimerNative.Build();
            N->EeCount = (ulong)(hw.ee.CPr + 9);

            timers[0] = new TimerUnit(0, TIMER0_BASE);
            timers[1] = new TimerUnit(1, TIMER1_BASE);
            timers[2] = new TimerUnit(2, TIMER2_BASE);
            timers[3] = new TimerUnit(3, TIMER3_BASE);

            Reset();
            N->Ready = 1;
        }

        public void Reset()
        {
            *LastEECount = hw.ee.CPr[9];
            deferredCycles = 0;
            deferLimit = 0;
            activeMask = 0;
            hBlanking = false;
            vBlanking = false;
            for (int i = 0; i < timers.Length; i++)
                timers[i].Reset();
        }

        // Brings every counting timer up to the EE's current COUNT.
        public void Advance() => EeTimerNative.Advance();

        // The emulation loop's once-a-slice advance (cycles without an event in them are held
        // back and applied later, exactly as if ticked slice by slice).
        public void AdvanceSlice() => EeTimerNative.AdvanceSlice();

        // The cycles held back, applied.
        internal void Settle() => EeTimerNative.Settle();

        public void Tick() => EeTimerNative.Advance();

        // A timer register's class (0x20 + timer * 4 + register), -1 for any other offset.
        private static int RegisterClass(uint offset)
        {
            offset &= 0xFFFFu;
            uint reg = offset & 0x07FFu;
            if ((offset & 0xE000u) != 0 || (reg != COUNT && reg != MODE && reg != COMP && reg != HOLD))
                return -1;
            return 0x20 + (int)(offset >> 11) * 4 + (int)(reg >> 4);
        }

        public static uint Read32(uint offset)
        {
            if (instance == null)
                return 0u;
            int cls = RegisterClass(offset);
            return cls < 0 ? RAM.HW_REGS[(offset & 0xFFFFu) >> 2] : EeTimerNative.Read((uint)cls);
        }

        public static void Write32(uint offset, uint value)
        {
            if (instance == null)
                return;
            int cls = RegisterClass(offset);
            if (cls < 0)
                RAM.HW_REGS[(offset & 0xFFFFu) >> 2] = value;
            else
                EeTimerNative.Write((uint)cls, value);
        }

        public static void HBlankStartStatic()
        {
            if (instance != null) EeTimerNative.HBlankStart();
        }

        public static void HBlankEndStatic()
        {
            if (instance != null) EeTimerNative.HBlankEnd();
        }

        public static void VBlankStartStatic()
        {
            if (instance != null) EeTimerNative.VBlankStart();
        }

        public static void VBlankEndStatic()
        {
            if (instance != null) EeTimerNative.VBlankEnd();
        }

        public static ushort Read16(uint offset)
        {
            return (ushort)(Read32(offset & ~3u) >> (int)((offset & 2u) * 8u));
        }

        public static void Write16(uint offset, ushort value)
        {
            uint aligned = offset & ~3u;
            int shift = (int)((offset & 2u) * 8u);
            uint old = Read32(aligned);
            uint next = (old & ~(0xFFFFu << shift)) | ((uint)value << shift);
            Write32(aligned, next);
        }

        public uint ReadRegister(uint offset) => Read32(offset);

        public void WriteRegister(uint offset, uint value) => Write32(offset, value);

        // A timer's registers (in the EE register file) and its prescaler (native state),
        // for reset and save/load.
        private sealed class TimerUnit
        {
            private readonly int id;
            private readonly uint baseOffset;

            public TimerUnit(int id, uint baseOffset)
            {
                this.id = id;
                this.baseOffset = baseOffset;
            }

            private uint prescaleCounter
            {
                get => N->Prescale[id];
                set => N->Prescale[id] = value;
            }

            private ref uint Reg(uint reg) => ref RAM.HW_REGS[(baseOffset + reg) >> 2];

            public void Reset()
            {
                Reg(COUNT) = 0;
                Reg(MODE) = 0;
                Reg(COMP) = 0;
                Reg(HOLD) = 0;
                prescaleCounter = 0;
            }

            internal void WriteState(byte[] data, ref int offset)
            {
                WriteUInt32(data, ref offset, Reg(COUNT));
                WriteUInt32(data, ref offset, Reg(MODE));
                WriteUInt32(data, ref offset, Reg(COMP));
                WriteUInt32(data, ref offset, Reg(HOLD));
                WriteUInt32(data, ref offset, prescaleCounter);
            }

            internal void ReadState(byte[] data, ref int offset)
            {
                Reg(COUNT) = ReadUInt32(data, ref offset) & 0xFFFFu;
                Reg(MODE) = ReadUInt32(data, ref offset);
                Reg(COMP) = ReadUInt32(data, ref offset) & 0xFFFFu;
                Reg(HOLD) = ReadUInt32(data, ref offset) & 0xFFFFu;
                prescaleCounter = ReadUInt32(data, ref offset);
            }
        }
    }
}
