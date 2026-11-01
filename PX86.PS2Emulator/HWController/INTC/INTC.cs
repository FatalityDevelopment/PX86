using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal partial class Intc
    {
        public static Intc instance;
        private readonly HWController hw;
        private bool interruptCheckScheduled;

        public const int INTC_STAT = (int)(0xF000u >> 2);
        public const int INTC_MASK = (int)(0xF010u >> 2);

        private const uint VALID = 0x7FFFu;

        public enum IRQ : int
        {
            GS = 0,
            SBUS = 1,   // EE INTC bit 1 = SBUS (SIF). The EE DMAC uses IP3, not this bit.
            VBLANK_START = 2,
            VBLANK_END = 3,
            VIF0 = 4,
            VIF1 = 5,
            VU0 = 6,
            VU1 = 7,
            IPU = 8,
            TIMER0 = 9,
            TIMER1 = 10,
            TIMER2 = 11,
            TIMER3 = 12,
            SFIFO = 13,
            VU0_WATCHDOG = 14
        }

        public Intc(HWController HW)
        {
            hw = HW;
            instance = this;
        }

        public void Reset()
        {
            RAM.HW_REGS[INTC_STAT] = 0;
            RAM.HW_REGS[INTC_MASK] = 0;
            interruptCheckScheduled = false;
            SetDmacInterruptLine(false);
            CheckInterrupt();
        }

        // SetInterrupt/ClearInterrupt are called from the EE thread (VBLANK, clock-driven
        // -- see GS.Advance) and, once the GPU work-recording thread lands, will also be
        // called from that thread (GS FINISH, fired when queued GPU work actually
        // completes -- not on a fixed clock, so it belongs on whichever thread finishes
        // the work). Interlocked so both threads can safely raise/clear bits concurrently.
        public static void SetInterrupt(IRQ irq)
        {
            uint bit = 1u << (int)irq;
            System.Threading.Interlocked.Or(ref RAM.HW_REGS[INTC_STAT], bit);

            CheckInterrupt();
        }

        public static void ClearInterrupt(IRQ irq)
        {
            uint bit = 1u << (int)irq;
            System.Threading.Interlocked.And(ref RAM.HW_REGS[INTC_STAT], ~bit);

            CheckInterrupt();

            //ConsoleOutput.PrintLine(ConsoleColor.Red, $"[EE INTC CLEAR] irq={irq} bit={bit:X8} STAT=0x{RAM.HW_REGS[INTC_STAT]:X8} MASK=0x{RAM.HW_REGS[INTC_MASK]:X8}");
        }

        // Guards the read(STAT,MASK)-then-write(CPr[13]) sequence below: two threads
        // computing "should IP2 be active" from a stat/mask snapshot and then applying
        // it to CPr[13] can otherwise interleave so the thread with the newer snapshot
        // gets clobbered by the one with the staler snapshot's write landing after it.
        private static readonly object eeInterruptLineSync = new object();

        public static unsafe void CheckInterrupt()
        {
            if (instance?.hw?.ee == null)
                return;

            lock (eeInterruptLineSync)
            {
                uint stat = RAM.HW_REGS[INTC_STAT] & VALID;
                uint mask = RAM.HW_REGS[INTC_MASK] & VALID;
                SetEeInterruptLine(0x400u, (stat & mask) != 0); // IP2 / INTC
            }
        }

        // EE DMAC is a separate external CPU interrupt line (Cause.IP3), not an
        // INTC_STAT source.  INTC still owns assertion/deassertion of every EE
        // CPU interrupt line and the shared event-test wake flag.
        public static unsafe void SetDmacInterruptLine(bool active)
        {
            lock (eeInterruptLineSync)
            {
                SetEeInterruptLine(0x800u, active); // IP3 / DMAC
            }
        }

        private static unsafe void SetEeInterruptLine(uint causeBit, bool active)
        {
            if (instance?.hw?.ee == null)
                return;

            if (active)
                instance.hw.ee.CPr[13] |= causeBit;
            else
                instance.hw.ee.CPr[13] &= ~causeBit;

            if ((instance.hw.ee.CPr[13] & 0xC00u) != 0)
            {
                // Arm once per pending interrupt: re-evaluations while a line stays active
                // must not push the deadline out again.
                if (!instance.hw.ee.runState->pendingInterrupt)
                {
                    instance.hw.ee.runState->pendingInterrupt = true;
                    instance.hw.ee.runState->InterruptExecCount = unchecked(instance.hw.ee.CPr[9] + 5u);
                }
            }
            else
            {
                // Every line dropped before the deadline (source acked by polling): nothing
                // left to take, so stop every instruction from re-testing it.
                instance.hw.ee.runState->pendingInterrupt = false;
            }

        }


        // INTC_STAT/INTC_MASK live in the shared RAM.HW_REGS array -- dump just
        // this module's own two words, not the whole array (every other module
        // that owns a slice of HW_REGS dumps its own words the same way). The IP3
        // (DMAC) line-active flag is real state too; the EE's own CPr[13] mirror
        // of it is out of scope here (EE core isn't part of this save-state pass).
        public byte[] DumpState()
        {
            byte[] data = new byte[8];
            int offset = 0;

            uint stat = RAM.HW_REGS[INTC_STAT];
            data[offset++] = (byte)stat;
            data[offset++] = (byte)(stat >> 8);
            data[offset++] = (byte)(stat >> 16);
            data[offset++] = (byte)(stat >> 24);

            uint mask = RAM.HW_REGS[INTC_MASK];
            data[offset++] = (byte)mask;
            data[offset++] = (byte)(mask >> 8);
            data[offset++] = (byte)(mask >> 16);
            data[offset++] = (byte)(mask >> 24);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            RAM.HW_REGS[INTC_STAT] = (uint)(stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24));
            offset += 4;

            RAM.HW_REGS[INTC_MASK] = (uint)(stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24));
        }
    }
}
