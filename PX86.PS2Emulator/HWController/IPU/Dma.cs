using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.Mpeg2;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class IPU
    {
        // IPU FIFO ports are 128-bit-only hardware. Narrow MMIO accesses are rejected by
        // RegistersIO/IPU.Write64 and must never be promoted into synthetic qwords here.

        public void WriteFifo128(ulong lo, ulong hi)
        {
            bool ok = inputFifo.Push128(lo, hi);
            if (ok) MarkInputWriteAccepted();
            Commit();
            ResumePendingCommandSync();
        }

        private static bool TryReadInputDmaQword(uint address, out ulong lo, out ulong hi)
        {
            lo = hi = 0;
            if (!Dmac.TryResolveDeviceMemory(4, address, out uint[]? memory, out uint offset, out _))
                return false;
            if (memory != null)
            {
                lo = memory[offset >> 2] | ((ulong)memory[(offset + 4u) >> 2] << 32);
                hi = memory[(offset + 8u) >> 2] | ((ulong)memory[(offset + 12u) >> 2] << 32);
            }
            return true;
        }

        public bool DmaToIpu(uint madr, uint qwc, uint chcr, uint qwcBudget)
        {
            if (RunX86Mode)
            {

                uint x86Addr = Dmac.IncrementDmaAddress(madr, 0);
                uint x86Remaining = qwc;
                uint x86StepRemaining = Math.Min(qwc, qwcBudget);
                bool x86Faulted = false;

                if (x86StepRemaining != 0)
                {
                    ulong* zeroQwords = stackalloc ulong[16];
                    for (int i = 0; i < 16; i++)
                        zeroQwords[i] = 0;

                    while (x86StepRemaining != 0 && x86Remaining != 0)
                    {
                        if (!Dmac.TryResolveDeviceMemory(4, x86Addr, out uint[]? memory, out uint offset, out uint availableBytes))
                        {
                            x86Faulted = true;
                            break;
                        }

                        uint contiguousQwc = availableBytes >> 4;
                        if (contiguousQwc == 0)
                        {
                            x86Faulted = true;
                            break;
                        }

                        uint chunk = Math.Min(Math.Min(x86Remaining, x86StepRemaining), contiguousQwc);
                        uint moved;

                        if (memory != null)
                        {
                            fixed (uint* memoryBase = memory)
                                moved = X86DmaTo(state, (byte*)memoryBase + offset, chunk, x86StepRemaining);
                        }
                        else
                        {
                            // Unpopulated EE memory reads as zero. The physical IPU FIFO is
                            // eight qwords, so no native feed can consume more than eight at once.
                            chunk = Math.Min(chunk, 8u);
                            moved = X86DmaTo(state, (byte*)zeroQwords, chunk, x86StepRemaining);
                        }

                        if (moved == 0)
                            break;

                        x86Addr = Dmac.IncrementDmaAddress(x86Addr, moved << 4);
                        x86Remaining -= moved;
                        x86StepRemaining -= moved;
                    }
                }

                RAM.HW_REGS[(DMA4_TO_IPU_BASE + 0x10) >> 2] = x86Addr;
                RAM.HW_REGS[(DMA4_TO_IPU_BASE + 0x20) >> 2] = x86Remaining;

                uint events = state->EventFlags;
                if (events != 0)
                {
                    state->EventFlags = 0;
                    if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                    if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                    if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
                }

                return !x86Faulted && x86Remaining == 0;
            }
            if (!inputDataRequested)
                return false;

            uint addr = Dmac.IncrementDmaAddress(madr, 0);
            uint remaining = qwc;
            bool faulted = false;
            uint stepRemaining = Math.Min(qwc, qwcBudget);
            if (stepRemaining == 0)
                return false;

            while (stepRemaining != 0 && remaining != 0)
            {
                if (!TryReadInputDmaQword(addr, out ulong lo, out ulong hi))
                {
                    faulted = true;
                    break;
                }

                if (!inputFifo.Push128(lo, hi))
                    break;

                MarkInputWriteAccepted();


                addr = Dmac.IncrementDmaAddress(addr, 16u);
                remaining--;
                stepRemaining--;
            }

            RAM.HW_REGS[(DMA4_TO_IPU_BASE + 0x10) >> 2] = addr;
            RAM.HW_REGS[(DMA4_TO_IPU_BASE + 0x20) >> 2] = remaining;
            Commit();
            // Only kick the decoder if we actually delivered new bitstream. When the input FIFO
            // was already full (nothing pushed), the decoder is output-stalled and resuming it just
            // logs a wasted RESTALL + Commit — pure spin while the fromIPU DMA drains the output.
            if (!faulted && remaining != qwc)
                ResumePendingCommandSync();
            // remaining>0 means the input FIFO filled before the whole burst was delivered.
            // Report incomplete so the DMAC reschedules and feeds the rest as the decoder drains.
            return !faulted && remaining == 0;
        }

        public bool DmaFromIpu(uint madr, uint qwc, uint chcr, uint qwcBudget)
        {
            // A zero-QWC start is expanded by DMAC to 0x10000. It underflows only
            // if output is already buffered; decoding here must not create that first
            // transfer and leave a 1 MiB DMA armed against the caller's destination.
            if (qwc == 0x10000u && state->OutputCount == 0)
            {
                RAM.HW_REGS[(DMA3_FROM_IPU_BASE + 0x20) >> 2] = 0;
                state->FromIpuReady = 0;
                return true;
            }

            if (RunX86Mode)
            {

                uint x86Addr = Dmac.IncrementDmaAddress(madr, 0);
                uint x86Remaining = qwc;
                uint x86StepRemaining = Math.Min(qwc, qwcBudget);
                bool x86Faulted = false;
                uint x86RamStart = uint.MaxValue;
                uint x86RamEnd = 0;

                if (x86StepRemaining != 0)
                {
                    ulong* discardQwords = stackalloc ulong[16];

                    while (x86StepRemaining != 0 && x86Remaining != 0)
                    {
                        if (!Dmac.TryResolveDeviceMemory(3, x86Addr, out uint[]? memory, out uint offset, out uint availableBytes))
                        {
                            x86Faulted = true;
                            break;
                        }

                        uint contiguousQwc = availableBytes >> 4;
                        if (contiguousQwc == 0)
                        {
                            x86Faulted = true;
                            break;
                        }

                        uint chunk = Math.Min(Math.Min(x86Remaining, x86StepRemaining), contiguousQwc);
                        uint moved;

                        if (memory != null)
                        {
                            fixed (uint* memoryBase = memory)
                                moved = X86DmaFrom(state, (byte*)memoryBase + offset, chunk, x86StepRemaining);

                            if (Diagnostics.IpuTraceDmaWrites && moved != 0) // DIAG
                                Diagnostics.IpuDmaWrite(memory, offset, moved, x86Addr, x86Remaining, chcr, state->PendingCommand, RunX86Mode); // DIAG

                            if (moved != 0 && ReferenceEquals(memory, RAM.EE))
                            {
                                x86RamStart = Math.Min(x86RamStart, offset);
                                uint end = offset + (moved << 4);
                                if (end > x86RamEnd) x86RamEnd = end;
                            }
                        }
                        else
                        {
                            // Writes to an unpopulated EE region are discarded, but the IPU
                            // still has to drain exactly the same number of output qwords.
                            chunk = Math.Min(chunk, 8u);
                            moved = X86DmaFrom(state, (byte*)discardQwords, chunk, x86StepRemaining);
                        }

                        if (moved == 0)
                            break;

                        x86Addr = Dmac.IncrementDmaAddress(x86Addr, moved << 4);
                        x86Remaining -= moved;
                        x86StepRemaining -= moved;
                    }
                }

                if (x86RamStart < x86RamEnd)
                    PX86.PS2Emulator.HWController.X86.NativeHelpers.InvalidateEeRam(x86RamStart >> 2, (x86RamEnd - x86RamStart + 3u) >> 2);

                RAM.HW_REGS[(DMA3_FROM_IPU_BASE + 0x10) >> 2] = x86Addr;
                RAM.HW_REGS[(DMA3_FROM_IPU_BASE + 0x20) >> 2] = x86Remaining;
                if (x86Faulted || x86Remaining == 0)
                    state->FromIpuReady = 0;

                uint events = state->EventFlags;
                if (events != 0)
                {
                    state->EventFlags = 0;
                    if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                    if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                    if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
                }

                return !x86Faulted && x86Remaining == 0;
            }
            int available = outputFifo.Count;
            if (available == 0)
            {
                // An output-side retry cannot satisfy an input stall without new input.
                if (decoder.InputStalled && inputFifo.Count == 0)
                    return false;
                ResumePendingCommandSync();
                available = outputFifo.Count;
                if (available == 0)
                    return false;
            }

            uint readsize = Math.Min(Math.Min(qwc, qwcBudget), (uint)available);
            if (readsize == 0)
                return false;

            uint addr = Dmac.IncrementDmaAddress(madr, 0);
            uint remaining = qwc;
            bool faulted = false;
            uint ramStart = uint.MaxValue, ramEnd = 0;

            while (readsize != 0)
            {
                if (!Dmac.TryResolveDeviceMemory(3, addr, out uint[]? memory, out uint offset, out _))
                {
                    faulted = true;
                    break;
                }
                if (!outputFifo.TryPop128(out ulong lo, out ulong hi))
                    break;

                if (memory != null)
                {
                    if (Diagnostics.IpuTraceDmaWrites) Diagnostics.IpuDmaQword(memory, offset, addr, remaining, chcr, state->PendingCommand, RunX86Mode); // DIAG
                    memory[offset >> 2] = (uint)lo;
                    memory[(offset + 4u) >> 2] = (uint)(lo >> 32);
                    memory[(offset + 8u) >> 2] = (uint)hi;
                    memory[(offset + 12u) >> 2] = (uint)(hi >> 32);
                    if (ReferenceEquals(memory, RAM.EE))
                    {
                        ramStart = Math.Min(ramStart, offset);
                        ramEnd = offset + 16u;
                    }
                }
                addr = Dmac.IncrementDmaAddress(addr, 16u);
                remaining--;
                readsize--;
            }

            if (Diagnostics.IpuTraceDmaWrites) Diagnostics.IpuDmaFlush(chcr, state->PendingCommand, RunX86Mode); // DIAG

            if (ramStart < ramEnd)
                PX86.PS2Emulator.HWController.X86.NativeHelpers.InvalidateEeRam(ramStart >> 2, (ramEnd - ramStart + 3u) >> 2);

            // Write back the advanced MADR and the qwc STILL owed so a scheduled resume picks
            // up exactly where this left off once the decoder has produced more.
            RAM.HW_REGS[(DMA3_FROM_IPU_BASE + 0x10) >> 2] = addr;
            RAM.HW_REGS[(DMA3_FROM_IPU_BASE + 0x20) >> 2] = remaining;
            Commit();

            // Room freed -> restart a core parked on a full output FIFO, but only now that the
            // registers above are committed, never from inside the drain loop.
            ResumePendingCommandSync();

            return !faulted && remaining == 0;
        }

    }
}
