using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.Mpeg2;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class IPU
    {
        private uint ReadTop32()
        {
            return registers.Top;
        }

        private uint ReadOutput32()
        {
            if (!outputFifo.TryPop128(out ulong lo, out ulong hi))
                return 0;

            // 32-bit fallback read. Full bus code should prefer DMA3/read128 when available.
            if (hi != 0 || (lo >> 32) != 0)
                outputFifo.Push128(lo >> 32, hi);
            Commit();
            return (uint)lo;
        }

        // 64-bit read of the Out FIFO: drain the low 64 bits, keep the upper 64 for the next read.
        public static ulong ReadOutput64Static()
        {
            IPU ipu = instance;
            if (ipu == null)
                return 0UL;
            if (!ipu.RunX86Mode)
                return ipu.ReadOutput64();
            ulong value = ipu.X86Read64(ipu.state, FIFO_OUT);
            uint events = ipu.state->EventFlags;
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
            return value;
        }

        private ulong ReadOutput64()
        {
            if (!outputFifo.TryPop128(out ulong lo, out ulong hi))
                return 0;
            if (hi != 0)
                outputFifo.Push128(hi, 0);
            Commit();
            return lo;
        }

        // IPU Out FIFO (0x10007000) read side: an LQ from the EE drains one decoded output
        // quadword (like DMA3/fromIPU, but via the register). Games that don't use the fromIPU
        // DMA read the CSC/BDEC output straight from here, so it must pull from the device and
        // advance the FIFO, not return a stale HW_REGS snapshot.
        public static void ReadOutput128Static(out ulong lo, out ulong hi)
        {
            IPU ipu = instance;
            if (ipu == null)
            {
                lo = 0;
                hi = 0;
                return;
            }
            if (!ipu.RunX86Mode)
            {
                ipu.ReadOutput128(out lo, out hi);
                return;
            }
            ulong nativeLo = 0;
            ulong nativeHi = 0;
            uint events = ipu.X86Read128(ipu.state, FIFO_OUT, &nativeLo, &nativeHi);
            lo = nativeLo;
            hi = nativeHi;
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
        }

        private void ReadOutput128(out ulong lo, out ulong hi)
        {
            bool ok = outputFifo.TryPop128(out lo, out hi);
            if (!ok) { lo = 0; hi = 0; }
            Commit();
        }

        // IFC counts only the physical FIFO. The reader separately tracks its unread
        // two-qword FP window; consumed bytes retained for retry are in neither count.
        private int EffectiveIfc => inputFifo.Count;

        private void Commit()
        {
            registers.SetBitPointer(bitReader.BitPointer);
            registers.CommitControl(EffectiveIfc, outputFifo.Count);
            RAM.HW_REGS[CMD >> 2] = registers.Command;
            // IPU_CMD high word carries the latched command-busy bit at bit31 (bit63 of the
            // 64-bit register); the SCEI library polls completion here as well as via
            // CTRL.BUSY. This mirrors the same latched bit ReadRegister64(CMD) returns.
            RAM.HW_REGS[(CMD + 4) >> 2] = registers.CmdBusy ? 0x80000000u : 0u;
            RAM.HW_REGS[CTRL >> 2] = registers.Control;
            RAM.HW_REGS[BP >> 2] = ReadBpDynamic();
            RAM.HW_REGS[TOP >> 2] = registers.Top;
            // Keep the raw TOP mirror identical to ReadTop64(): bit63 is the latched TOP busy bit.
            RAM.HW_REGS[(TOP + 4) >> 2] = registers.TopBusy ? 0x80000000u : 0u;
        }

    }
}
