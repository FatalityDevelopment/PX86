using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class EETimers
    {
        public static EETimers instance;

        // Toggle this when you want proof logs for timer register activity/IRQs.
        private const bool DEBUG_TIMERS = false;

        // EE timer register layout from 0x10000000 HW base.
        // Timer0: 0x0000, Timer1: 0x0800, Timer2: 0x1000, Timer3: 0x1800
        public const uint TIMER0_BASE = 0x0000;
        public const uint TIMER1_BASE = 0x0800;
        public const uint TIMER2_BASE = 0x1000;
        public const uint TIMER3_BASE = 0x1800;

        public const uint COUNT = 0x00;
        public const uint MODE = 0x10;
        public const uint COMP = 0x20;
        public const uint HOLD = 0x30;

        // MODE bits used by EE timers.
        private const uint MODE_CLKS_MASK = 0x00000003u; // clock select
        private const uint MODE_GATE = 0x00000004u;
        private const uint MODE_GATS_MASK = 0x00000008u; // 0=hblank gate, 1=vblank gate
        private const uint MODE_GATM_MASK = 0x00000030u; // gate mode
        private const uint MODE_ZRET = 0x00000040u; // reset count on target, commonly used
        private const uint MODE_CUE = 0x00000080u; // count up enable
        private const uint MODE_CMPE = 0x00000100u; // compare interrupt enable
        private const uint MODE_OVFE = 0x00000200u; // overflow interrupt enable
        private const uint MODE_EQUF = 0x00000400u; // compare flag
        private const uint MODE_OVFF = 0x00000800u; // overflow flag

        private const uint MODE_WRITABLE_MASK = 0x000003FFu;
        private const uint MODE_FLAG_MASK = MODE_EQUF | MODE_OVFF;
        private const uint COUNT_MASK = 0x0000FFFFu;
        private const uint COMP_MASK = 0x0000FFFFu;
        private const uint HOLD_MASK = 0x0000FFFFu;
        private const ulong CyclesPerScanline = PX86.PS2Emulator.EmulatedTiming.EeCyclesPerScanline;
        private const ulong EeCoreClockHz = PX86.PS2Emulator.EmulatedTiming.EeCyclesPerSecond;
        private const ulong TimerInputClockHz = EeCoreClockHz;
        private const ulong EeTimerClock0Hz = EeCoreClockHz;
        private const ulong EeTimerClock1Hz = EeCoreClockHz / 16ul;
        private const ulong EeTimerClock2Hz = EeCoreClockHz / 256ul;

        private readonly HWController hw;
        private readonly TimerUnit[] timers = new TimerUnit[4];
        private uint activeMask;
        // EE COUNT the timers were last brought up to. Time between hw.Advance calls is
        // owed to the timers as COUNT - LastEECount, so a register access in the middle
        // of an EE slice sees the true time instead of the slice-start value. Unmanaged,
        // because MTC0 COUNT (interpreter and recompiled) moves it by the same jump.
        private static readonly uint* LastEECount = (uint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(4);
        internal static ulong LastEECountAddress => (ulong)LastEECount;
        private bool hBlanking;
        private bool vBlanking;

        public bool HasActiveCycleTimers => activeMask != 0;

        public EETimers(HWController HW)
        {
            hw = HW;
            instance = this;

            timers[0] = new TimerUnit(this, 0, TIMER0_BASE, Intc.IRQ.TIMER0);
            timers[1] = new TimerUnit(this, 1, TIMER1_BASE, Intc.IRQ.TIMER1);
            timers[2] = new TimerUnit(this, 2, TIMER2_BASE, Intc.IRQ.TIMER2);
            timers[3] = new TimerUnit(this, 3, TIMER3_BASE, Intc.IRQ.TIMER3);

            Reset();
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
        public void Advance()
        {
            uint now = hw.ee.CPr[9];
            uint cycles = now - *LastEECount;
            *LastEECount = now;
            uint total = deferredCycles + cycles;
            deferredCycles = 0;
            deferLimit = 0;
            uint mask = activeMask;
            if (total == 0 || mask == 0)
                return;
            AdvanceActive(mask, total);
        }

        // The emulation loop's once-a-slice advance: IOPTimers.AdvanceSlice's scheme. A
        // slice that, with the cycles already held back, brings no counting timer to its
        // compare value or past 0xFFFF is held back; N slices counted at once equal one at
        // a time when none holds an event (the prescaler carries its remainder, the count
        // only adds). Held only while every counting timer is ungated, and applied before
        // a register access (Advance), a blanking edge or a save (Settle).
        public void AdvanceSlice()
        {
            uint now = hw.ee.CPr[9];
            uint cycles = now - *LastEECount;
            *LastEECount = now;
            uint mask = activeMask;
            if (cycles == 0 || mask == 0)
                return;
            uint total = deferredCycles + cycles;
            if (total < deferLimit)
            {
                deferredCycles = total;
                return;
            }
            deferredCycles = 0;
            AdvanceActive(mask, total);
            deferLimit = DeferLimit(activeMask);
        }

        // The cycles held back, applied: what the slices that held them would have ticked.
        internal void Settle()
        {
            uint total = deferredCycles;
            deferredCycles = 0;
            deferLimit = 0;
            uint mask = activeMask;
            if (total == 0 || mask == 0)
                return;
            AdvanceActive(mask, total);
        }

        private uint deferredCycles;
        private uint deferLimit;

        private uint DeferLimit(uint mask)
        {
            ulong limit = uint.MaxValue;
            for (int i = 0; i < timers.Length; i++)
            {
                if ((mask & (1u << i)) == 0)
                    continue;
                ulong cycles = timers[i].CyclesToEvent();
                if (cycles < limit)
                    limit = cycles;
            }
            return (uint)limit;
        }

        private void AdvanceActive(uint mask, uint cycles)
        {
            if ((mask & 0x1u) != 0) timers[0].Advance(cycles);
            if ((mask & 0x2u) != 0) timers[1].Advance(cycles);
            if ((mask & 0x4u) != 0) timers[2].Advance(cycles);
            if ((mask & 0x8u) != 0) timers[3].Advance(cycles);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void SetTimerActive(int id, bool active)
        {
            uint bit = 1u << id;
            if (active)
                activeMask |= bit;
            else
                activeMask &= ~bit;
        }

        public void Tick()
        {
            Advance();
        }

        public static uint Read32(uint offset)
        {
            return instance?.ReadRegister(offset) ?? 0u;
        }

        public static void Write32(uint offset, uint value)
        {
            instance?.WriteRegister(offset, value);
        }

        public static void HBlankStartStatic()
        {
            instance?.HBlankStart();
        }

        public static void HBlankEndStatic()
        {
            instance?.HBlankEnd();
        }

        public static void VBlankStartStatic()
        {
            instance?.VBlankStart();
        }

        public static void VBlankEndStatic()
        {
            instance?.VBlankEnd();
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

        public uint ReadRegister(uint offset)
        {
            offset &= 0xFFFFu;

            TimerUnit t = GetTimer(offset, out uint reg);
            if (t == null)
                return RAM.HW_REGS[offset >> 2];

            // While the time owed still holds no event (AdvanceSlice's limit), nothing an
            // advance would do now can be seen but COUNT: it is read as the advance would
            // leave it and the time stays owed.
            uint now = hw.ee.CPr[9];
            uint cycles = now - *LastEECount;
            uint total = deferredCycles + cycles;
            if (total < deferLimit)
            {
                *LastEECount = now;
                deferredCycles = total;
                if (reg == COUNT)
                    return t.PeekCount((activeMask & (1u << t.Id)) != 0 ? total : 0u);
                return t.Read32(reg);
            }

            // The EE published COUNT before this access: count the time since the last
            // advance first, so COUNT and the EQUF/OVFF flags read as of now.
            Advance();
            return t.Read32(reg);
        }

        public void WriteRegister(uint offset, uint value)
        {
            offset &= 0xFFFFu;

            TimerUnit t = GetTimer(offset, out uint reg);
            if (t == null)
            {
                RAM.HW_REGS[offset >> 2] = value;
                return;
            }

            // Time before the write belongs to the old register values.
            Advance();
            t.Write32(reg, value);
        }

        private TimerUnit GetTimer(uint offset, out uint reg)
        {
            uint baseOffset = offset & 0xF800u;
            reg = offset & 0x07FFu;

            if (reg != COUNT && reg != MODE && reg != COMP && reg != HOLD)
                return null;

            return baseOffset switch
            {
                TIMER0_BASE => timers[0],
                TIMER1_BASE => timers[1],
                TIMER2_BASE => timers[2],
                TIMER3_BASE => timers[3],
                _ => null
            };
        }

        private void HBlankStart()
        {
            Settle();
            uint mask = activeMask;
            if ((mask & 0x1u) != 0) timers[0].AdvanceHBlank();
            if ((mask & 0x2u) != 0) timers[1].AdvanceHBlank();
            if ((mask & 0x4u) != 0) timers[2].AdvanceHBlank();
            if ((mask & 0x8u) != 0) timers[3].AdvanceHBlank();

            hBlanking = true;
            for (int i = 0; i < timers.Length; i++)
                timers[i].StartGate(false);
        }

        private void HBlankEnd()
        {
            Settle();
            hBlanking = false;
            for (int i = 0; i < timers.Length; i++)
                timers[i].EndGate(false);
        }

        private void VBlankStart()
        {
            Settle();
            vBlanking = true;
            for (int i = 0; i < timers.Length; i++)
                timers[i].StartGate(true);
        }

        private void VBlankEnd()
        {
            Settle();
            vBlanking = false;
            for (int i = 0; i < timers.Length; i++)
                timers[i].EndGate(true);
        }

        private class TimerUnit
        {
            private readonly EETimers parent;
            private readonly int id;
            private readonly uint baseOffset;
            private readonly Intc.IRQ irq;

            private uint count;
            private uint mode;
            private uint comp;
            private uint hold;
            private uint prescaleCounter;

            public TimerUnit(EETimers parent, int id, uint baseOffset, Intc.IRQ irq)
            {
                this.parent = parent;
                this.id = id;
                this.baseOffset = baseOffset;
                this.irq = irq;
            }

            public void Reset()
            {
                count = 0;
                mode = 0;
                comp = 0;
                hold = 0;
                prescaleCounter = 0;
                Commit();
            }

            public uint Read32(uint reg)
            {
                uint value = reg switch
                {
                    COUNT => count & COUNT_MASK,
                    MODE => mode,
                    COMP => comp & COMP_MASK,
                    HOLD => hold & HOLD_MASK,
                    _ => 0u
                };
                return value;
            }

            public void Write32(uint reg, uint value)
            {
                switch (reg)
                {
                    case COUNT:
                        count = value & COUNT_MASK;
                        prescaleCounter = 0;
                        break;

                    case MODE:
                        WriteMode(value);
                        break;

                    case COMP:
                        comp = value & COMP_MASK;
                        break;

                    case HOLD:
                        hold = value & HOLD_MASK;
                        break;
                }

                Commit();
            }

            private void WriteMode(uint value)
            {
                // Status flags are cleared by writing 1 to EQUF/OVFF positions.
                uint clearFlags = value & MODE_FLAG_MASK;
                uint preservedFlags = mode & MODE_FLAG_MASK;
                preservedFlags &= ~clearFlags;

                mode = (value & MODE_WRITABLE_MASK) | preservedFlags;
                prescaleCounter = 0;
                parent.SetTimerActive(id, CanCount());
            }

            public void Advance(uint cycles)
            {
                if (cycles == 0)
                    return;

                if ((mode & MODE_CUE) == 0)
                    return;

                if (!CanCount())
                    return;

                if (ClockSource() == 3)
                    return;

                // Every divider is a power of two (2, 32, 512, or 1), so this was a
                // 64-bit divide AND a 64-bit modulo per active timer per slice to
                // compute what a shift and a mask give exactly.
                int shift = GetClockDividerShift();
                ulong scaled = (ulong)prescaleCounter + cycles;
                ulong ticks = scaled >> shift;
                prescaleCounter = (uint)(scaled & ((1UL << shift) - 1UL));

                if (ticks == 0)
                    return;

                uint oldCount = count & COUNT_MASK;
                bool compareHit = false;
                bool overflowHit = false;

                if ((mode & MODE_ZRET) != 0 && comp != 0)
                {
                    uint target = comp & COMP_MASK;
                    ulong firstCompareDistance = oldCount < target
                        ? (ulong)(target - oldCount)
                        : (ulong)(0x10000u - oldCount + target);

                    if (ticks < firstCompareDistance)
                    {
                        ulong next = (ulong)oldCount + ticks;
                        overflowHit = next > COUNT_MASK;
                        count = (uint)(next & COUNT_MASK);
                    }
                    else
                    {
                        compareHit = true;

                        if (oldCount >= target)
                            overflowHit = true;

                        ulong remaining = ticks - firstCompareDistance;
                        count = (uint)(remaining % target);
                    }
                }
                else
                {
                    ulong next = (ulong)oldCount + ticks;
                    count = (uint)(next & COUNT_MASK);
                    overflowHit = next > COUNT_MASK;

                    uint target = comp & COMP_MASK;
                    if (ticks >= 0x10000u)
                    {
                        compareHit = true;
                    }
                    else if (oldCount <= count)
                    {
                        compareHit = target > oldCount && target <= count;
                    }
                    else
                    {
                        compareHit = target > oldCount || target <= count;
                    }
                }

                LatchEvents(compareHit, overflowHit);
                Commit();
            }

            public void Tick()
            {
                Advance(1);
            }

            // EE cycles this timer can count without reaching its compare value or passing
            // 0xFFFF (Advance's tests); 0 when gated (a blanking edge decides whether it
            // counts), unbounded when it does not count EE cycles.
            internal int Id => id;

            // COUNT after cycles more that reach no event (Advance's arithmetic, no wrap).
            public uint PeekCount(uint cycles)
            {
                uint value = count & COUNT_MASK;
                if (cycles == 0 || (mode & MODE_CUE) == 0 || ClockSource() == 3)
                    return value;
                ulong ticks = ((ulong)prescaleCounter + cycles) >> GetClockDividerShift();
                return (uint)(value + ticks) & COUNT_MASK;
            }

            public ulong CyclesToEvent()
            {
                if ((mode & MODE_GATE) != 0)
                    return 0;
                if ((mode & MODE_CUE) == 0 || ClockSource() == 3)
                    return uint.MaxValue;
                uint oldCount = count & COUNT_MASK;
                uint target = comp & COMP_MASK;
                ulong ticks = 0x10000u - oldCount;                       // to the overflow
                ulong toTarget = oldCount < target ? target - oldCount : 0x10000u - oldCount + target;
                if (toTarget < ticks)
                    ticks = toTarget;
                return (ticks << GetClockDividerShift()) - prescaleCounter;
            }

            public void AdvanceHBlank()
            {
                if ((mode & MODE_CUE) == 0)
                    return;

                if (!CanCount())
                    return;

                if (ClockSource() != 3)
                    return;

                Increment();
            }

            private int GetClockDivider()
            {
                return ClockSource() switch
                {
                    0 => 2,
                    1 => 32,
                    2 => 512,
                    _ => 1
                };
            }

            // The same table as GetClockDivider, as the shift it always was. Clock
            // source 3 never reaches here -- Advance returns on it above.
            private int GetClockDividerShift()
            {
                return ClockSource() switch
                {
                    0 => 1,
                    1 => 5,
                    2 => 9,
                    _ => 0
                };
            }

            private uint ClockSource()
            {
                return mode & MODE_CLKS_MASK;
            }

            public void StartGate(bool isVBlank)
            {
                if (!GateApplies(isVBlank))
                    return;

                switch (GateMode())
                {
                    case 0:
                    case 2:
                        parent.SetTimerActive(id, CanCount());
                        break;

                    case 1:
                    case 3:
                        count = 0;
                        comp &= COMP_MASK;
                        prescaleCounter = 0;
                        parent.SetTimerActive(id, CanCount());
                        Commit();
                        break;
                }
            }

            public void EndGate(bool isVBlank)
            {
                if (!GateApplies(isVBlank))
                    return;

                switch (GateMode())
                {
                    case 0:
                    case 1:
                        parent.SetTimerActive(id, CanCount());
                        break;

                    case 2:
                    case 3:
                        count = 0;
                        comp &= COMP_MASK;
                        prescaleCounter = 0;
                        parent.SetTimerActive(id, CanCount());
                        Commit();
                        break;
                }
            }

            private bool CanCount()
            {
                if ((mode & MODE_CUE) == 0)
                    return false;

                if ((mode & MODE_GATE) == 0)
                    return true;

                bool gateSourceIsVBlank = GateSourceIsVBlank();

                if (!gateSourceIsVBlank && ClockSource() == 3)
                    return false;

                if (GateMode() != 0)
                    return true;

                return gateSourceIsVBlank ? !parent.vBlanking : !parent.hBlanking;
            }

            private bool GateApplies(bool isVBlank)
            {
                return (mode & MODE_GATE) != 0 && GateSourceIsVBlank() == isVBlank;
            }

            private bool GateSourceIsVBlank()
            {
                return (mode & MODE_GATS_MASK) != 0;
            }

            private uint GateMode()
            {
                return (mode & MODE_GATM_MASK) >> 4;
            }

            private void Increment()
            {
                uint old = count;
                count = (count + 1u) & COUNT_MASK;

                bool compareHit = count == comp;
                bool overflowHit = old == COUNT_MASK;

                if (compareHit && (mode & MODE_ZRET) != 0)
                    count = 0;

                LatchEvents(compareHit, overflowHit);
                Commit();
            }

            private void LatchEvents(bool compareHit, bool overflowHit)
            {
                // MODE acknowledges/rearms the event source, not the separate INTC latch.
                uint flags = 0;
                if (compareHit && (mode & (MODE_CMPE | MODE_EQUF)) == MODE_CMPE)
                    flags |= MODE_EQUF;
                if (overflowHit && (mode & (MODE_OVFE | MODE_OVFF)) == MODE_OVFE)
                    flags |= MODE_OVFF;
                if (flags != 0)
                {
                    mode |= flags;
                    Intc.SetInterrupt(irq);
                }
            }

            internal void WriteState(byte[] data, ref int offset)
            {
                WriteUInt32(data, ref offset, count);
                WriteUInt32(data, ref offset, mode);
                WriteUInt32(data, ref offset, comp);
                WriteUInt32(data, ref offset, hold);
                WriteUInt32(data, ref offset, prescaleCounter);
            }

            internal void ReadState(byte[] data, ref int offset)
            {
                count = ReadUInt32(data, ref offset);
                mode = ReadUInt32(data, ref offset);
                comp = ReadUInt32(data, ref offset);
                hold = ReadUInt32(data, ref offset);
                prescaleCounter = ReadUInt32(data, ref offset);
                Commit();
            }

            private void Commit()
            {
                RAM.HW_REGS[(baseOffset + COUNT) >> 2] = count & COUNT_MASK;
                RAM.HW_REGS[(baseOffset + MODE) >> 2] = mode;
                RAM.HW_REGS[(baseOffset + COMP) >> 2] = comp & COMP_MASK;
                RAM.HW_REGS[(baseOffset + HOLD) >> 2] = hold & HOLD_MASK;
            }

        }

    }
}
