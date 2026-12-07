using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    public unsafe partial class IOPTimers
    {
        private readonly HWController hw;
        public static IOPTimers instance;

        private const bool DEBUG_TIMERS = false;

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

        private const uint MODE_ENABLE_GATE = 0x0001;
        private const uint MODE_GATE_MASK = 0x0006;
        private const uint MODE_RESET_ON_TARGET = 0x0008;
        private const uint MODE_IRQ_ON_TARGET = 0x0010;
        private const uint MODE_IRQ_ON_OVERFLOW = 0x0020;
        private const uint MODE_IRQ_REPEAT = 0x0040;
        private const uint MODE_IRQ_TOGGLE = 0x0080;
        private const uint MODE_ALT_SOURCE = 0x0100;
        private const uint MODE_CLOCK_MASK_16 = 0x0300;
        private const uint MODE_CLOCK_MASK_32 = 0x6000;
        private const uint MODE_IRQ_FLAG = 0x0400;
        private const uint MODE_TARGET_REACHED = 0x0800;
        private const uint MODE_OVERFLOW_REACHED = 0x1000;

        private const uint MODE_WRITABLE_MASK_16 = 0x03FF;
        private const uint MODE_WRITABLE_MASK_32 = 0x63FF;
        private const uint MODE_FLAG_MASK = MODE_IRQ_FLAG | MODE_TARGET_REACHED | MODE_OVERFLOW_REACHED;
        private const uint MODE_READ_MASK_16 = 0x1FFF;
        private const uint MODE_READ_MASK_32 = 0x7FFF;
        private const uint IopDirectClockDivider = 1;
        private const uint IopPixelClockDivider = 3; 
        private const uint IopTimer2PrescaleDivider = 8;
        private const uint IopTimer45Clock0Divider = 1;
        private const uint IopTimer45Clock1Divider = 8;
        private const uint IopTimer45Clock2Divider = 16;
        private const uint IopTimer45Clock3Divider = 256;
        private const uint IopTimerCycleScaleNumerator = 1;
        private const uint IopTimerCycleScaleDenominator = 1;
        private readonly TimerState[] timers = new TimerState[6];
        private uint cycleActiveMask;
        private bool hBlanking;
        private bool vBlanking;
        private uint iopTimerCycleRemainder;
        // IOP COUNT the timers were last brought up to. Time between hw.Advance calls is
        // owed to the timers as COUNT - LastIOPCount, so a register access in the middle
        // of an IOP slice sees the true time instead of the slice-start value. Unmanaged,
        // because MTC0 r9 (interpreter and recompiled) moves it by the same jump.
        private static readonly uint* LastIOPCount = (uint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(4);
        internal static ulong LastIOPCountAddress => (ulong)LastIOPCount;
        // Monotonic IOP cycle clock: every COUNT delta Advance takes, summed. COUNT
        // itself is not monotonic -- the guest writes r9 (BDAM) -- but the deltas are,
        // because MTC0 r9 moves LastIOPCount by the same jump. Devices that time
        // themselves in IOP cycles (the CDVD drive) read this, never raw COUNT.
        private ulong iopCycleClock;

        public ulong IopCycleClock
        {
            get
            {
                Advance();
                return iopCycleClock;
            }
        }

        public bool HasActiveCycleTimers => cycleActiveMask != 0;

        private struct TimerState
        {
            public int CountOff;
            public int ModeOff;
            public int TargetOff;
            public IOP_Intc.IRQBit Irq;
            public bool Is32Bit;

            public uint DividerCounter;
            // MODE bits 6 (repeat) and 7 (toggle) as latched by the last MODE read, or by
            // a MODE write that found no IRQ condition pending. The IRQ logic runs off
            // these, not off the live MODE bits.
            public bool LatchedRepeat;
            public bool LatchedToggle;
            public bool Stopped;
        }

        public IOPTimers(HWController HW)
        {
            hw = HW;
            instance = this;

            timers[0] = new TimerState { CountOff = T0_COUNT, ModeOff = T0_MODE, TargetOff = T0_TARGET, Irq = IOP_Intc.IRQBit.RTC0, Is32Bit = false };
            timers[1] = new TimerState { CountOff = T1_COUNT, ModeOff = T1_MODE, TargetOff = T1_TARGET, Irq = IOP_Intc.IRQBit.RTC1, Is32Bit = false };
            timers[2] = new TimerState { CountOff = T2_COUNT, ModeOff = T2_MODE, TargetOff = T2_TARGET, Irq = IOP_Intc.IRQBit.RTC2, Is32Bit = false };
            timers[3] = new TimerState { CountOff = T3_COUNT, ModeOff = T3_MODE, TargetOff = T3_TARGET, Irq = IOP_Intc.IRQBit.RTC3, Is32Bit = true };
            timers[4] = new TimerState { CountOff = T4_COUNT, ModeOff = T4_MODE, TargetOff = T4_TARGET, Irq = IOP_Intc.IRQBit.RTC4, Is32Bit = true };
            timers[5] = new TimerState { CountOff = T5_COUNT, ModeOff = T5_MODE, TargetOff = T5_TARGET, Irq = IOP_Intc.IRQBit.RTC5, Is32Bit = true };

            Reset();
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
            RefreshCycleActiveMask();

            if (DEBUG_TIMERS)
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, "[IOP TIMERS] Reset");
        }

        // size: 0=byte, 1=halfword, 2=word.
        public static uint ReadStatic(uint offset, int size)
        {
            return instance.Read(offset, size);
        }

        public static void WriteStatic(uint offset, uint value, int size)
        {
            instance.Write(offset, value, size);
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

        public uint Read(uint offset, int size)
        {
            offset &= 0x7FFu;

            int timer = GetTimerIndex(offset, out int reg);
            if (timer < 0)
                return ReadRaw((int)(offset & ~3u));

            // COUNT or TARGET while the time owed still holds no event (AdvanceSlice's
            // limit): nothing an advance would do now can be seen but this COUNT, so it is
            // read as the advance would leave it and the time stays owed.
            if (reg != 1)
            {
                uint now = hw.iop.CPr[9];
                uint cycles = now - *LastIOPCount;
                uint total = deferredCycles + cycles;
                if (total < deferLimit)
                {
                    *LastIOPCount = now;
                    iopCycleClock += cycles;
                    deferredCycles = total;
                    ref TimerState d = ref timers[timer];
                    uint max = MaskFor(d);
                    uint value;
                    if (reg == 2)
                        value = ReadRaw(d.TargetOff) & max;
                    else if (reg == 0)
                    {
                        value = ReadRaw(d.CountOff) & max;
                        if ((cycleActiveMask & (1u << timer)) != 0)
                        {
                            uint div = DecodeClockDiv(timer, ReadRaw(d.ModeOff));
                            if (div == 0)
                                div = 1;
                            value = (value + (uint)(((ulong)d.DividerCounter + total) / div)) & max;
                        }
                    }
                    else
                        value = 0;
                    return ExtractBySize(value, offset, size);
                }
            }

            // The IOP published COUNT before this access: count the time since the last
            // advance first, so COUNT and the target/overflow bits read as of now.
            Advance();
            ref TimerState t = ref timers[timer];

            uint raw;

            switch (reg)
            {
                case 0:
                    raw = ReadRaw(t.CountOff) & MaskFor(t);
                    break;

                case 1:
                    raw = ReadRaw(t.ModeOff) & ModeReadMaskFor(t);

                    // A MODE read acknowledges the counter: the target/overflow flags clear,
                    // the IRQ flag goes back high (armed), and repeat/toggle are re-latched.
                    // This is what re-arms a one-shot IRQ.
                    SetNewIntrMode(ref t);
                    break;

                case 2:
                    raw = ReadRaw(t.TargetOff) & MaskFor(t);
                    break;

                default:
                    raw = 0;
                    break;
            }

            uint result = ExtractBySize(raw, offset, size);

            if (DEBUG_TIMERS && reg == 1)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                    $"[IOP TIMER{timer} READ {RegName(reg)}:{SizeName(size)}] off=0x{offset:X4} val=0x{result:X8} raw=0x{raw:X8} nextMode=0x{ReadRaw(t.ModeOff):X8}");
            }

            return result;
        }

        public void Write(uint offset, uint value, int size)
        {
            offset &= 0x7FFu;

            int timer = GetTimerIndex(offset, out int reg);
            if (timer < 0)
            {
                MergeRaw((int)offset, value, size);
                return;
            }

            // Time before the write belongs to the old register values.
            Advance();
            ref TimerState t = ref timers[timer];
            uint old;
            uint merged;

            switch (reg)
            {
                case 0:
                    old = ReadRaw(t.CountOff);
                    merged = MergeValue(old, offset, value, size);
                    WriteRaw(t.CountOff, merged & MaskFor(t));

                    if (DEBUG_TIMERS)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                            $"[IOP TIMER{timer} WRITE COUNT:{SizeName(size)}] off=0x{offset:X4} value=0x{value:X8} old=0x{old:X8} next=0x{(merged & MaskFor(t)):X8}");
                    }

                    return;

                case 1:
                    old = ReadRaw(t.ModeOff);
                    merged = MergeValue(old, offset, value, size);

                    if (DEBUG_TIMERS)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                            $"[IOP TIMER{timer} WRITE MODE:{SizeName(size)}] off=0x{offset:X4} value=0x{value:X8} old=0x{old:X8} merged=0x{merged:X8}");
                    }

                    WriteMode(timer, merged);
                    return;

                case 2:
                    old = ReadRaw(t.TargetOff);
                    merged = MergeValue(old, offset, value, size);
                    WriteRaw(t.TargetOff, merged & MaskFor(t));

                    if (DEBUG_TIMERS)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                            $"[IOP TIMER{timer} WRITE TARGET:{SizeName(size)}] off=0x{offset:X4} value=0x{value:X8} old=0x{old:X8} next=0x{(merged & MaskFor(t)):X8}");
                    }

                    return;
            }
        }

        // Brings every counting timer up to the IOP's current COUNT. The COUNT is taken
        // even with no timer counting, so a timer started later counts from its start.
        public void Advance()
        {
            uint now = hw.iop.CPr[9];
            uint cycles = now - *LastIOPCount;
            *LastIOPCount = now;
            iopCycleClock += cycles;
            uint total = deferredCycles + cycles;
            deferredCycles = 0;
            deferLimit = 0;
            uint mask = cycleActiveMask;
            if (total == 0 || mask == 0)
                return;
            TickActive(mask, total);
        }

        // The emulation loop's once-a-slice advance. A slice whose cycles, added to those
        // held back, still reach no counting timer's target or overflow is held back
        // (deferredCycles) instead of ticked: counting N slices at once is the same as one
        // at a time when none of them holds an event -- the prescaler carries its remainder
        // and the counters only add. Held only while every counting timer is ungated (no
        // blanking edge changes whether it counts), and applied before anything else looks
        // at or changes timer state: register access (Advance), blanking edges and a save
        // (Settle). The limit is worked out after every tick and dropped by any other change.
        public void AdvanceSlice()
        {
            uint now = hw.iop.CPr[9];
            uint cycles = now - *LastIOPCount;
            *LastIOPCount = now;
            iopCycleClock += cycles;
            uint mask = cycleActiveMask;
            if (cycles == 0 || mask == 0)
                return;
            uint total = deferredCycles + cycles;
            if (total < deferLimit)
            {
                deferredCycles = total;
                return;
            }
            deferredCycles = 0;
            TickActive(mask, total);
            deferLimit = DeferLimit(cycleActiveMask);
        }

        // The cycles held back, applied: what the slices that held them would have ticked.
        internal void Settle()
        {
            uint total = deferredCycles;
            deferredCycles = 0;
            deferLimit = 0;
            uint mask = cycleActiveMask;
            if (total == 0 || mask == 0)
                return;
            TickActive(mask, total);
        }

        private uint deferredCycles;
        private uint deferLimit;

        // IOP cycles the counting timers can take without one reaching its target or
        // overflowing (AdvanceCounter's tests), 0 when any of them is gated.
        private uint DeferLimit(uint mask)
        {
            ulong limit = uint.MaxValue;
            for (int i = 0; i < timers.Length; i++)
            {
                if ((mask & (1u << i)) == 0)
                    continue;
                ref TimerState t = ref timers[i];
                uint mode = ReadRaw(t.ModeOff) & ModeReadMaskFor(t);
                if ((mode & MODE_ENABLE_GATE) != 0 || t.Stopped)
                    return 0;
                uint div = DecodeClockDiv(i, mode);
                if (div == 0)
                    div = 1;
                uint max = MaskFor(t);
                ulong period = (ulong)max + 1UL;
                uint count = ReadRaw(t.CountOff) & max;
                uint target = ReadRaw(t.TargetOff) & max;
                ulong ticks = period - count;                         // to the overflow
                ulong toTarget = count < target ? target - count : period - count + target;
                if (toTarget < ticks)
                    ticks = toTarget;
                ulong cycles = ticks * div - t.DividerCounter;
                if (cycles < limit)
                    limit = cycles;
            }
            return (uint)limit;
        }

        private void TickActive(uint mask, uint cycles)
        {
            if ((mask & 0x01u) != 0) TickTimer(0, cycles);
            if ((mask & 0x02u) != 0) TickTimer(1, cycles);
            if ((mask & 0x04u) != 0) TickTimer(2, cycles);
            if ((mask & 0x08u) != 0) TickTimer(3, cycles);
            if ((mask & 0x10u) != 0) TickTimer(4, cycles);
            if ((mask & 0x20u) != 0) TickTimer(5, cycles);
        }

        // Legacy EE-tick entry: the IOP's own COUNT is the timers' clock.
        public void AdvanceSynchronized(uint eeCycles)
        {
            Advance();
        }

        // Video blanking edges come from GS/PCRTC callbacks, so this only advances the
        // IOP root-counter cycle source, to the IOP's COUNT.
        public void AdvanceSynchronized(uint eeCycles, uint iopCycles)
        {
            Advance();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void RefreshCycleActiveBit(int timerIndex)
        {
            ref TimerState t = ref timers[timerIndex];
            uint mode = ReadRaw(t.ModeOff);
            bool externalHBlank = (timerIndex == 1 || timerIndex == 3) && (mode & MODE_ALT_SOURCE) != 0;
            uint bit = 1u << timerIndex;

            if (!externalHBlank && CanCount(timerIndex, mode))
                cycleActiveMask |= bit;
            else
                cycleActiveMask &= ~bit;
        }

        private void RefreshCycleActiveMask()
        {
            cycleActiveMask = 0;
            for (int i = 0; i < timers.Length; i++)
                RefreshCycleActiveBit(i);
        }

        public void Tick(uint cycles = 1)
        {
            Advance();
        }

        private void TickTimer(int timerIndex, uint cycles)
        {
            ref TimerState t = ref timers[timerIndex];

            uint mode = ReadRaw(t.ModeOff);

            if (!CanCount(timerIndex, mode))
                return;

            // Counter 1/3 alternate source is stepped by HBlank edges, not normal IOP cycles.
            // Counter 0 alternate source is the pixel clock, represented as a cycle prescaler.
            if ((timerIndex == 1 || timerIndex == 3) && (mode & MODE_ALT_SOURCE) != 0)
                return;

            uint div = DecodeClockDiv(timerIndex, mode);
            if (div == 0)
                div = 1;

            ulong inputCycles = ScaleIopTimerCycles(cycles);
            ulong scaled = (ulong)t.DividerCounter + inputCycles;
            ulong ticks;
            // Every prescaler but the pixel clock's is a power of two: shift and mask.
            if ((div & (div - 1)) == 0)
            {
                ticks = scaled >> System.Numerics.BitOperations.TrailingZeroCount(div);
                t.DividerCounter = (uint)(scaled & (div - 1));
            }
            else
            {
                ticks = scaled / div;
                t.DividerCounter = (uint)(scaled % div);
            }

            if (ticks == 0)
                return;

            AdvanceCounter(timerIndex, ref t, ticks);
        }

        private static ulong ScaleIopTimerCycles(uint cycles)
        {
            return ((ulong)cycles * IopTimerCycleScaleNumerator) / IopTimerCycleScaleDenominator;
        }

        private void StepCounter(int timerIndex)
        {
            ref TimerState t = ref timers[timerIndex];
            AdvanceCounter(timerIndex, ref t, 1);
        }

        private void StepCounter(ref TimerState t, int timerIndex)
        {
            AdvanceCounter(timerIndex, ref t, 1);
        }

        private void AdvanceCounter(int timerIndex, ref TimerState t, ulong ticks)
        {
            if (ticks == 0)
                return;

            uint count = ReadRaw(t.CountOff) & MaskFor(t);
            uint originalCount = count;
            uint mode = ReadRaw(t.ModeOff) & ModeReadMaskFor(t);
            uint target = ReadRaw(t.TargetOff) & MaskFor(t);
            uint max = MaskFor(t);
            ulong period = (ulong)max + 1UL;

            bool targetHit = false;
            bool overflowHit = false;

            // Repeat-pulse IRQs drop the IRQ flag when they fire and raise it again a few
            // cycles later; re-arm before testing an event.
            if (t.LatchedRepeat && !t.LatchedToggle)
                mode |= MODE_IRQ_FLAG;

            if ((mode & MODE_RESET_ON_TARGET) != 0 && target != 0)
            {
                ulong firstTargetDistance;

                if (count < target)
                    firstTargetDistance = target - count;
                else
                    firstTargetDistance = period - count + target;

                if (ticks < firstTargetDistance)
                {
                    ulong next = (ulong)count + ticks;
                    overflowHit = next > max;
                    count = (uint)(next & max);
                }
                else
                {
                    targetHit = true;
                    overflowHit = count >= target;

                    ulong remaining = ticks - firstTargetDistance;
                    count = (uint)(remaining % target);
                }
            }
            else
            {
                ulong next = (ulong)count + ticks;
                count = (uint)(next & max);
                overflowHit = next > max;

                if (ticks >= period)
                {
                    targetHit = true;
                }
                else if (originalCount <= count)
                {
                    targetHit = target > originalCount && target <= count;
                }
                else
                {
                    targetHit = target > originalCount || target <= count;
                }
            }

            // Overflow is tested before target, and each IRQ is decided before its own
            // flag is set: a one-shot IRQ fires only while that flag is still clear.
            if (overflowHit)
            {
                if ((mode & MODE_IRQ_ON_OVERFLOW) != 0)
                {
                    if (DEBUG_TIMERS)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                            $"[IOP TIMER{timerIndex} OVERFLOW IRQ] count=0x{count:X8} mode=0x{mode:X8}");
                    }

                    FireTimerIRQ(timerIndex, ref mode, MODE_OVERFLOW_REACHED);
                }

                mode |= MODE_OVERFLOW_REACHED;
            }

            if (targetHit)
            {
                if (DEBUG_TIMERS)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                        $"[IOP TIMER{timerIndex} TARGET] count=0x{count:X8} target=0x{target:X8} mode=0x{mode:X8}");
                }

                if ((mode & MODE_IRQ_ON_TARGET) != 0)
                    FireTimerIRQ(timerIndex, ref mode, MODE_TARGET_REACHED);

                mode |= MODE_TARGET_REACHED;
            }

            WriteRaw(t.CountOff, count & max);
            WriteRaw(t.ModeOff, mode & ModeReadMaskFor(t));
        }

        private void HBlankStart()
        {
            Settle();
            StepHBlankCounter(1);
            StepHBlankCounter(3);
            CheckStartGate(0);
            hBlanking = true;
            RefreshCycleActiveBit(0);
        }

        private void HBlankEnd()
        {
            Settle();
            CheckEndGate(0);
            hBlanking = false;
            RefreshCycleActiveBit(0);
        }

        private void VBlankStart()
        {
            Settle();
            CheckStartGate(1);
            CheckStartGate(3);
            vBlanking = true;
            RefreshCycleActiveBit(1);
            RefreshCycleActiveBit(3);
        }

        private void VBlankEnd()
        {
            Settle();
            CheckEndGate(1);
            CheckEndGate(3);
            vBlanking = false;
            RefreshCycleActiveBit(1);
            RefreshCycleActiveBit(3);
        }

        private void StepHBlankCounter(int timerIndex)
        {
            ref TimerState t = ref timers[timerIndex];
            uint mode = ReadRaw(t.ModeOff);

            if ((mode & MODE_ALT_SOURCE) == 0)
                return;

            if (!CanCount(timerIndex))
                return;

            AdvanceCounter(timerIndex, ref t, 1ul);
        }

        private void CheckStartGate(int timerIndex)
        {
            ref TimerState t = ref timers[timerIndex];
            uint mode = ReadRaw(t.ModeOff);

            if ((mode & MODE_ENABLE_GATE) == 0)
                return;

            switch (GateMode(mode))
            {
                case 2:
                    WriteRaw(t.CountOff, 0);
                    t.DividerCounter = 0;
                    t.Stopped = false;
                    break;
            }

            RefreshCycleActiveBit(timerIndex);
        }

        private void CheckEndGate(int timerIndex)
        {
            ref TimerState t = ref timers[timerIndex];
            uint mode = ReadRaw(t.ModeOff);

            if ((mode & MODE_ENABLE_GATE) == 0)
                return;

            switch (GateMode(mode))
            {
                case 1:
                case 2:
                    WriteRaw(t.CountOff, 0);
                    t.DividerCounter = 0;
                    break;

                case 3:
                    if (t.Stopped)
                    {
                        t.Stopped = false;
                    }
                    break;
            }

            RefreshCycleActiveBit(timerIndex);
        }

        // eventFlag is the flag this event sets afterwards (target or overflow reached).
        // With the IRQ flag high (armed), a repeat IRQ always fires and a one-shot IRQ
        // fires only while eventFlag is still clear, i.e. once per acknowledging MODE read.
        // Afterwards a toggle IRQ inverts the IRQ flag; a repeat pulse drops it until the
        // next re-arm.
        private void FireTimerIRQ(int timerIndex, ref uint mode, uint eventFlag)
        {
            ref TimerState t = ref timers[timerIndex];

            bool updateIntr = t.LatchedRepeat;

            if ((mode & MODE_IRQ_FLAG) != 0)
            {
                if (updateIntr || (mode & eventFlag) == 0)
                {
                    if (DEBUG_TIMERS)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                            $"[IOP TIMER{timerIndex} IRQ] irq={t.Irq} mode=0x{mode:X8} repeat={t.LatchedRepeat} toggle={t.LatchedToggle}");
                    }

                    IOP_Intc.SetInterrupt(t.Irq);
                }

                updateIntr |= t.LatchedToggle;
            }

            if (updateIntr)
            {
                if (t.LatchedToggle)
                    mode ^= MODE_IRQ_FLAG;
                else
                    mode &= ~MODE_IRQ_FLAG;
            }
        }

        // Acknowledge: clear the event flags, re-arm the IRQ flag and latch the IRQ
        // repeat/toggle behaviour from MODE.
        private static void SetNewIntrMode(ref TimerState t)
        {
            uint mode = ReadRaw(t.ModeOff);
            mode = (mode & ~(MODE_TARGET_REACHED | MODE_OVERFLOW_REACHED)) | MODE_IRQ_FLAG;
            WriteRaw(t.ModeOff, mode);
            t.LatchedRepeat = (mode & MODE_IRQ_REPEAT) != 0;
            t.LatchedToggle = (mode & MODE_IRQ_TOGGLE) != 0;
        }

        private void WriteMode(int timerIndex, uint value)
        {
            ref TimerState t = ref timers[timerIndex];

            // Writing MODE resets COUNT. The IRQ/target/overflow flags (bits 10-12) are not
            // writable and carry over. They are acknowledged (cleared, IRQ re-armed, IRQ
            // mode re-latched) unless an enabled target/overflow condition is still pending.
            // The 32-bit counters keep their 0x6000 clock select bits; masking them off
            // makes timers 4/5 run at the wrong rate and can starve BIOS waits.
            uint old = ReadRaw(t.ModeOff);
            uint mode = (value & ModeWritableMaskFor(t)) | (old & MODE_FLAG_MASK);

            WriteRaw(t.CountOff, 0);
            WriteRaw(t.ModeOff, mode);

            bool pendingFlag = (old & (MODE_TARGET_REACHED | MODE_OVERFLOW_REACHED)) != 0;
            bool pendingIrq = (old & (MODE_IRQ_ON_TARGET | MODE_IRQ_ON_OVERFLOW)) != 0;
            if (!(pendingFlag && pendingIrq))
                SetNewIntrMode(ref t);

            t.DividerCounter = 0;
            t.Stopped = ShouldStartStopped(timerIndex, mode);
            RefreshCycleActiveBit(timerIndex);

            if (DEBUG_TIMERS)
            {
                uint div = DecodeClockDiv(timerIndex, mode);
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                    $"[IOP TIMER{timerIndex} MODE SET] mode=0x{mode:X8} target=0x{ReadRaw(t.TargetOff):X8} div={div}");
            }
        }

        private static uint DecodeClockDiv(int timerIndex, uint mode)
        {
            if (timerIndex == 0)
                return (mode & MODE_ALT_SOURCE) != 0 ? IopPixelClockDivider : IopDirectClockDivider;

            if (timerIndex == 2)
                return (mode & 0x0200u) != 0 ? IopTimer2PrescaleDivider : IopDirectClockDivider;

            if (timerIndex >= 4)
            {
                switch (mode & MODE_CLOCK_MASK_32)
                {
                    case 0x0000: return IopTimer45Clock0Divider;
                    case 0x2000: return IopTimer45Clock1Divider;
                    case 0x4000: return IopTimer45Clock2Divider;
                    case 0x6000: return IopTimer45Clock3Divider;
                    default: return IopDirectClockDivider;
                }
            }

            return IopDirectClockDivider;
        }

        private static bool ShouldStartStopped(int timerIndex, uint mode)
        {
            if ((mode & MODE_ENABLE_GATE) == 0)
                return false;

            uint gateMode = GateMode(mode);

            if (timerIndex == 0 || timerIndex == 1 || timerIndex == 3)
                return gateMode >= 2;

            if (timerIndex == 2 || timerIndex == 4 || timerIndex == 5)
                return (gateMode & 1u) == 0;

            return false;
        }

        private bool CanCount(int timerIndex) => CanCount(timerIndex, ReadRaw(timers[timerIndex].ModeOff));

        private bool CanCount(int timerIndex, uint mode)
        {
            ref TimerState t = ref timers[timerIndex];

            if (t.Stopped)
                return false;

            if ((mode & MODE_ENABLE_GATE) == 0)
                return true;

            uint gateMode = GateMode(mode);

            if (timerIndex == 2 || timerIndex == 4 || timerIndex == 5)
                return (gateMode & 1u) != 0;

            bool blanking = timerIndex == 0 ? hBlanking : vBlanking;
            if (gateMode == 0 && blanking)
                return false;
            if (gateMode == 2 && !blanking)
                return false;

            return true;
        }

        private static uint GateMode(uint mode)
        {
            return (mode & MODE_GATE_MASK) >> 1;
        }

        private static int GetTimerIndex(uint off, out int reg)
        {
            reg = -1;

            switch (off & ~3u)
            {
                case T0_COUNT: reg = 0; return 0;
                case T0_MODE: reg = 1; return 0;
                case T0_TARGET: reg = 2; return 0;

                case T1_COUNT: reg = 0; return 1;
                case T1_MODE: reg = 1; return 1;
                case T1_TARGET: reg = 2; return 1;

                case T2_COUNT: reg = 0; return 2;
                case T2_MODE: reg = 1; return 2;
                case T2_TARGET: reg = 2; return 2;

                case T3_COUNT: reg = 0; return 3;
                case T3_MODE: reg = 1; return 3;
                case T3_TARGET: reg = 2; return 3;

                case T4_COUNT: reg = 0; return 4;
                case T4_MODE: reg = 1; return 4;
                case T4_TARGET: reg = 2; return 4;

                case T5_COUNT: reg = 0; return 5;
                case T5_MODE: reg = 1; return 5;
                case T5_TARGET: reg = 2; return 5;

                default:
                    return -1;
            }
        }

        private static uint MaskFor(TimerState t)
        {
            return t.Is32Bit ? 0xFFFFFFFFu : 0xFFFFu;
        }

        private static uint ModeWritableMaskFor(TimerState t)
        {
            return t.Is32Bit ? MODE_WRITABLE_MASK_32 : MODE_WRITABLE_MASK_16;
        }

        private static uint ModeReadMaskFor(TimerState t)
        {
            return t.Is32Bit ? MODE_READ_MASK_32 : MODE_READ_MASK_16;
        }

        private static uint ExtractBySize(uint raw, uint off, int size)
        {
            int shift = (int)((off & 3u) * 8u);

            switch (size)
            {
                case 0:
                    return (raw >> shift) & 0xFFu;

                case 1:
                    return (raw >> (shift & 16)) & 0xFFFFu;

                default:
                    return raw;
            }
        }

        private static uint MergeValue(uint old, uint off, uint value, int size)
        {
            int shift = (int)((off & 3u) * 8u);

            switch (size)
            {
                case 0:
                    {
                        uint mask = 0xFFu << shift;
                        return (old & ~mask) | ((value & 0xFFu) << shift);
                    }

                case 1:
                    {
                        shift &= 16;
                        uint mask = 0xFFFFu << shift;
                        return (old & ~mask) | ((value & 0xFFFFu) << shift);
                    }

                default:
                    return value;
            }
        }

        private static void MergeRaw(int off, uint value, int size)
        {
            off &= ~3;
            uint old = ReadRaw(off);
            WriteRaw(off, MergeValue(old, (uint)off, value, size));
        }

        private static uint ReadRaw(int off)
        {
            return RAM.IOP_HW_REGS[IDX(off)];
        }

        private static void WriteRaw(int off, uint value)
        {
            RAM.IOP_HW_REGS[IDX(off)] = value;
        }
        private static string RegName(int reg)
        {
            switch (reg)
            {
                case 0: return "COUNT";
                case 1: return "MODE";
                case 2: return "TARGET";
                default: return "?";
            }
        }

        private static string SizeName(int size)
        {
            switch (size)
            {
                case 0: return "8";
                case 1: return "16";
                case 2: return "32";
                default: return "?";
            }
        }


    }
}
