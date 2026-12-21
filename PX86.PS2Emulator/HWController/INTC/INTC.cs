using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Intc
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
            IntcNative.Install(hw.ee);
        }

        public void Reset()
        {
            RAM.HW_REGS[INTC_STAT] = 0;
            RAM.HW_REGS[INTC_MASK] = 0;
            interruptCheckScheduled = false;
            SetDmacInterruptLine(false);
            CheckInterrupt();
        }

        // The controller runs as native code (IntcNative): raises and acknowledges are atomic
        // on INTC_STAT, and the EE's interrupt lines are updated under the native lock every
        // raiser (the EE thread, VU1 on its own thread) meets in.
        public static void SetInterrupt(IRQ irq) => IntcNative.Raise(1u << (int)irq);

        public static void ClearInterrupt(IRQ irq) => IntcNative.Clear(1u << (int)irq);

        // Cause.IP2 from INTC_STAT & INTC_MASK.
        public static void CheckInterrupt() => IntcNative.Check();

        // EE DMAC is a separate external CPU interrupt line (Cause.IP3), not an INTC_STAT
        // source.
        public static void SetDmacInterruptLine(bool active) => IntcNative.DmacLine(active ? 1 : 0);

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
