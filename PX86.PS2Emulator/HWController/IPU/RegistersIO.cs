using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.Mpeg2;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class IPU
    {
        public uint ReadRegister(uint offset)
        {
            offset &= 0xFFFFu;

            uint value = offset switch
            {
                CMD => ReadCmdDynamic(),
                CMD + 4 => registers.CmdBusy ? 0x80000000u : 0u,
                CTRL => registers.Read(CTRL, EffectiveIfc, outputFifo.Count),
                BP => ReadBpDynamic(),
                TOP => ReadTop32(),
                TOP + 4 => registers.TopBusy ? 0x80000000u : 0u,
                // Hardware FIFOs are 128-bit only. Narrow reads must not drain an output qword.
                FIFO_OUT => 0u,
                _ => RAM.HW_REGS[offset >> 2]
            };
            return value;
        }

        private uint ReadCmdDynamic()
        {
            if (lastCmdOp != 0x3u && lastCmdOp != 0x4u && bitReader.TryReadHardwareWindow(out uint value))
                registers.SetCommandResult(value);
            Commit();
            return registers.Command;
        }

        private uint ReadBpDynamic()
            => (bitReader.BitPointer & 0x7Fu)
             | (((uint)EffectiveIfc & 0xFu) << 8)
             | ((bitReader.FifoPointer & 0x3u) << 16);

        public void WriteRegister(uint offset, uint value)
        {
            offset &= 0xFFFFu;

            switch (offset)
            {
                case CMD:
                    WriteCommand(value);
                    return;

                case CTRL:
                    WriteControl(value);
                    return;

                case FIFO_IN:
                case FIFO_IN + 0x04:
                case FIFO_IN + 0x08:
                case FIFO_IN + 0x0C:
                    // Hardware FIFOs are 128-bit only. A SW/SWC1-style access must not
                    // manufacture a complete qword and advance IFC.
                    return;

                default:
                    RAM.HW_REGS[offset >> 2] = value;
                    return;
            }
        }

        private static bool CommandUsesFbAdvance(uint op)
            => op == 0x1u || op == 0x2u || op == 0x3u || op == 0x4u || op == 0x5u;

        public void WriteCommand(uint value)
        {
            bdecFinishPending = decodeTopPending = vdecTopPending = false;
            fbConsumed = false;
            decoder.FbConsumed = false;
            decoder.ResetEmit();
            bitReader.BeginCommand();
            lastCmdOp = value >> 28;
            registers.LatchCommand(value);   // sets BUSY=1

            uint op = value >> 28;

            // IDEC is an intra-picture decode command. Accepting it forces CTRL.PCT to I_TYPE
            // so subsequent VDEC macroblock-mode decoding observes the hardware picture type.
            if (op == 0x1u)
                registers.SetPictureType(1);

            // Latch the per-command status bits the EE polls through IPU_CMD bit63 /
            // IPU_TOP bit63. IDEC/BDEC mark TOP busy; VDEC/FDEC mark both, since those two
            // also hand back a decoded symbol through IPU_CMD's data word. Cleared together
            // when the command completes (see SignalIpuCommandComplete).
            if (op == 0x1u || op == 0x2u)
                registers.SetTopBusy();
            else if (op == 0x3u || op == 0x4u)
                registers.SetDataBusy();

            Commit();
            // Command state is latched before execution. Most commands may still execute
            // immediately, but IDEC/BDEC are intentionally deferred to the next hardware
            // scheduler tick so decode-engine work never recurses out of the IPU_CMD MMIO
            // store itself. FIFO/DMA wakeups during that one-tick gap may move data, but the
            // deferred-start latch prevents them from starting the decode early.
            //
            // The command is marked pending before either path runs so subsequent FIFO/DMA
            // activity always sees the accepted command and BUSY state.
            pendingCommand = value;
            commandPending = true;
            // IDEC/BDEC begin as normal IPU commands. DMA3 readiness is not a prerequisite
            // for starting decode; output backpressure is handled by the real output FIFO/staging
            // path when the command actually reaches a point that needs output space. Gating the
            // whole command here creates a circular dependency (IPU waits for DMA3 before it can
            // produce anything, while software may wait for IPU progress before arming DMA3).
            decodeGatedOnOutput = false;

            deferredDecodeStart = op == 0x1u || op == 0x2u;
            if (deferredDecodeStart)
            {
                hw.ScheduleEvent(1, resumeDeferredDecodeStart);
                return;
            }

            ResumePendingCommandSync();
        }

        private void SignalIpuCommandComplete()
        {
            // A completing command drops the IPU_CMD/IPU_TOP busy status bits before the IRQ
            // goes out, so an ISR that reads them immediately sees the finished state. Stalls
            // never reach here, which is exactly right -- they stay busy until they finish.
            registers.ClearDecodeBusy();
            Intc.SetInterrupt(Intc.IRQ.IPU);
        }

        private void ResumeDeferredDecodeStart()
        {
            // A newer command/reset may have superseded the event before it fired.
            if (!deferredDecodeStart)
                return;

            deferredDecodeStart = false;

            if (!commandPending)
                return;

            uint op = pendingCommand >> 28;
            if (op != 0x1u && op != 0x2u)
                return;

            if (!RunX86Mode)
            {
                ResumePendingCommandSync();
                return;
            }

            uint events = X86ResumeCommand(state);
            if (events != 0)
            {
                state->EventFlags = 0;
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
        }

        // Re-attempt a command that stalled on FIFO underflow, now that more bitstream has
        // arrived. Called after every input-FIFO feed (FIFO_IN MMIO writes and DMA4).
        public static void NotifyIpuFromDmaReady()
        {
            IPU ipu = instance;
            if (ipu == null)
                return;

            if (!ipu.RunX86Mode)
            {
                ipu.ResumePendingCommandSync();
                return;
            }


            uint events = ipu.X86NotifyFromReady(ipu.state);
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
        }

        // Synchronous resume. Feeds (FIFO_IN writes, DMA4) and drains (DMA3) call this
        // directly; the core runs on the caller's stack, no scheduler event. The re-entrancy
        // that used to make this unsafe -- the core's own output push waking DMA3 inline,
        // DMA3 draining and calling back in here while the decode is mid-flight -- is
        // absorbed by the latch: a nested call only records that another pass is wanted,
        // and the outer pass loops until the command completes, stalls with nothing new
        // to do, or is gated on the output side.
        private void ResumePendingCommandSync()
        {
            // DMA/FIFO activity may occur between the command MMIO write and the scheduled
            // IDEC/BDEC start. It may feed/drain data, but it must not collapse the intended
            // next-tick command-start ordering by executing the decoder early.
            if (deferredDecodeStart)
                return;

            if (inResume)
            {
                resumeRequested = true;
                return;
            }

            inResume = true;
            do
            {
                resumeRequested = false;
                ResumePendingCommand();
            }
            while (resumeRequested && commandPending);
            inResume = false;
        }

        private void ResumePendingCommand()
        {
            if (!commandPending)
                return;

            commandStalled = false;
            ExecuteCommand(pendingCommand);

            if (!commandStalled)
            {
                commandPending = false;
                SignalIpuCommandComplete();
            }
            Commit();
        }

        public void WriteControl(uint value)
        {
            registers.WriteControl(value, EffectiveIfc, outputFifo.Count);

            if ((value & 0x40000000u) != 0)
            {
                Reset();
                return;
            }

            Commit();
        }

    }
}
