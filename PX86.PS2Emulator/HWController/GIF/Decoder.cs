using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Gif
    {
        private void WriteQword(uint w0, uint w1, uint w2, uint w3, int path)
        {
            GifPathState ps = paths[path];
            if (stopped)
            {
                if (fifoQwc < FIFO_QWC_CAPACITY) fifoQwc++;
                SetPathQueued(path, true);
                return;
            }

            activePath = path;
            if (fifoQwc < FIFO_QWC_CAPACITY) fifoQwc++;

            if (ps.ExpectingTag || ps.Nloop == 0)
            {
                CaptureTagWords(w0, w1, w2, w3);

                DecodeGifTag(ps, w0, w1, path);

                if (ps.Nloop == 0)
                {
                    if (fifoQwc > 0) fifoQwc--;
                    CompletePathPayload(path);
                    CommitStat();
                    return;
                }
            }
            else
            {
                ConsumeGifPayloadQword(ps, w0, w1, w2, w3, path);
            }

            if (fifoQwc > 0) fifoQwc--;

            if (ps.Nloop == 0)
                CompletePathPayload(path);

            CommitStat();
        }

        private void DecodeGifTag(GifPathState ps, uint w0, uint w1, int path)
        {
            if (Diagnostics.GifTrace.On) // DIAG
                Diagnostics.GifTrace.Add($"TAG p{path} fmt{(w1 >> 26) & 3} nloop {w0 & 0x7FFF} eop {(w0 >> 15) & 1} prim {((w1 >> 14) & 1) != 0} mode {mode:X}");
            ps.Nloop = w0 & 0x7FFFu;
            ps.Eop = (w0 & 0x00008000u) != 0;
            ps.Format = (w1 >> 26) & 0x3u;
            ps.Regs = (w1 >> 28) & 0xFu;

            if (ps.Regs == 0)
                ps.Regs = 16;

            ps.RegList = ((ulong)tag[3] << 32) | tag[2];
            ps.RegIndex = 0;
            ps.RegsConsumedInLoop = 0;

            // Decode the 4-bit register descriptors once per distinct register list.
            // A VU1 program kicks the same PACKED layout packet after packet, so the
            // descriptors and the batchable test are only derived when they change.
            uint regsFormat = ps.Regs | (ps.Format << 8);
            if (!ps.DecodeKeyValid || ps.DecodeKeyRegList != ps.RegList || ps.DecodeKeyRegsFormat != regsFormat)
                DecodeGifRegisterList(ps, regsFormat);

            if (ps.Nloop != 0)
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.BeginGifTag();

            if (ps.Nloop != 0 && ps.Format == 0 && (w1 & 0x00004000u) != 0)
            {
                ulong tagPrim = (w1 >> 15) & 0x7FFu;

                PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifRegister(0x00, tagPrim);
            }

            cnt = ps.Nloop;
            if (path == 3)
                p3cnt = ps.Nloop;
            ps.ExpectingTag = ps.Nloop == 0;
        }

        private static void DecodeGifRegisterList(GifPathState ps, uint regsFormat)
        {
            ps.DecodeKeyValid = true;
            ps.DecodeKeyRegList = ps.RegList;
            ps.DecodeKeyRegsFormat = regsFormat;

            ulong regList = ps.RegList;
            for (int i = 0; i < 16; i++)
            {
                ps.DecodedRegs[i] = (byte)(regList & 0xFu);
                regList >>= 4;
            }
            ps.SingleReg = ps.DecodedRegs[0];
            ps.AllAdPattern = ps.Format == 0 && ps.Regs >= 2 && ps.Regs <= 16;
            for (uint i = 0; i < ps.Regs && ps.AllAdPattern; i++)
                ps.AllAdPattern = ps.DecodedRegs[i] == 0xE;
            ps.BatchablePackedPattern = ps.Format == 0;
            if (ps.BatchablePackedPattern)
            {
                // Compute this once per GIFtag, not once per physical FIFO slice. A
                // large PACKED tag is commonly drained through many contiguous slices.
                for (uint i = 0; i < ps.Regs; i++)
                {
                    switch (ps.DecodedRegs[i])
                    {
                        // PRIM and NOP are handled identically by the GS bulk path
                        // (WritePackedRegisterQwords) and the per-qword dispatcher, so a
                        // tag carrying a packed PRIM or NOP padding slot still batches.
                        case 0x0:
                        case 0xF:
                        case 0x1:
                        case 0x2:
                        case 0x3:
                        case 0x4:
                        case 0x5:
                        case 0xA:
                        case 0xC:
                        case 0xD:
                            break;
                        default:
                            ps.BatchablePackedPattern = false;
                            i = ps.Regs;
                            break;
                    }
                }
            }
        }

        private void ConsumeGifPayloadQword(GifPathState ps, uint w0, uint w1, uint w2, uint w3, int path)
        {
            ConsumeGifPayloadQword128(ps, ((ulong)w1 << 32) | w0, ((ulong)w3 << 32) | w2, path);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void ConsumeGifPayloadQword128(GifPathState ps, ulong lo, ulong hi, int path)
        {

            if (ps.Nloop == 0)
            {
                ps.ExpectingTag = true;
                cnt = 0;
                if (path == 3)
                    p3cnt = 0;
                return;
            }

            switch (ps.Format)
            {
                case 0: // PACKED
                    ConsumePackedQword(ps, lo, hi);
                    break;

                case 1: // REGLIST
                    ConsumeReglistQword(ps, lo, hi);
                    break;

                case 2: // IMAGE
                case 3: // IMAGE2

                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifImageQword(lo, hi);
                    if (ps.Nloop != 0)
                        ps.Nloop--;
                    break;

                default:
                    AdvanceGifRegisterSlot(ps);
                    break;
            }

            cnt = ps.Nloop;
            if (path == 3)
                p3cnt = ps.Nloop;

            if (ps.Nloop == 0)
                ps.ExpectingTag = true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void DispatchPackedRegister(uint reg, ulong lo, ulong hi)
        {

            switch (reg)
            {
                case GIF_REG_A_D:
                    if (DispatchAd(hi, lo))
                        signalStalled = true;
                    return;

                case GIF_REG_NOP:
                    return;

                default:
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.WritePackedRegister128(reg, lo, hi);
                    return;
            }
        }

        private void ConsumePackedQword(GifPathState ps, ulong lo, ulong hi)
        {

            // Single-register PACKED tags are dominant and consume one NLOOP per qword.
            if (ps.Regs == 1)
            {
                DispatchPackedRegister(ps.SingleReg, lo, hi);
                ps.Nloop--;
                return;
            }

            // Menu/UI macro traffic commonly uses compact 2/3/4-register PACKED
            // loops. Keep these on a direct rollover path instead of calling the
            // generic slot-state helper for every qword.
            uint regIndex = ps.RegIndex;
            DispatchPackedRegister(ps.DecodedRegs[regIndex], lo, hi);

            switch (ps.Regs)
            {
                case 2:
                    if (++regIndex == 2)
                    {
                        ps.RegIndex = 0;
                        ps.RegsConsumedInLoop = 0;
                        ps.Nloop--;
                    }
                    else
                    {
                        ps.RegIndex = regIndex;
                        ps.RegsConsumedInLoop = regIndex;
                    }
                    return;

                case 3:
                    if (++regIndex == 3)
                    {
                        ps.RegIndex = 0;
                        ps.RegsConsumedInLoop = 0;
                        ps.Nloop--;
                    }
                    else
                    {
                        ps.RegIndex = regIndex;
                        ps.RegsConsumedInLoop = regIndex;
                    }
                    return;

                case 4:
                    if (++regIndex == 4)
                    {
                        ps.RegIndex = 0;
                        ps.RegsConsumedInLoop = 0;
                        ps.Nloop--;
                    }
                    else
                    {
                        ps.RegIndex = regIndex;
                        ps.RegsConsumedInLoop = regIndex;
                    }
                    return;

                default:
                    ps.RegIndex = regIndex;
                    ps.RegsConsumedInLoop = regIndex;
                    AdvanceGifRegisterSlot(ps);
                    return;
            }
        }

        private void ConsumeReglistQword(GifPathState ps, ulong lo, ulong hi)
        {
            uint reg = GetCurrentGifReg(ps);

            if (reg != GIF_REG_NOP)
            {
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifRegister(reg, lo);
            }

            AdvanceGifRegisterSlot(ps);

            if (ps.Nloop != 0)
            {
                reg = GetCurrentGifReg(ps);

                if (reg != GIF_REG_NOP)
                {
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifRegister(reg, hi);
                }

                AdvanceGifRegisterSlot(ps);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint GetCurrentGifReg(GifPathState ps) => ps.DecodedRegs[ps.RegIndex];

        private void AdvanceGifRegisterSlot(GifPathState ps)
        {
            if (ps.Nloop == 0)
                return;

            ps.RegIndex++;
            ps.RegsConsumedInLoop++;

            if (ps.RegsConsumedInLoop >= ps.Regs)
            {
                ps.RegsConsumedInLoop = 0;
                ps.RegIndex = 0;

                if (ps.Nloop != 0)
                    ps.Nloop--;
            }
        }

        private bool DispatchAd(ulong addrField, ulong data)
        {
            uint gsReg = (uint)(addrField & 0x7FUL);

            ulong mask = (data >> 32) & 0xFFFFFFFFUL;

            // GIF-local gifdump.txt tracking: BITBLTBUF/TRXREG/TRXDIR flow through this
            // exact dispatch on their way to GS via the default case below like any
            // other register, so GIF can track its own copy of the destination/format
            // for an in-progress IMAGE upload purely by observing values it already
            // sees -- no need to read anything back from GS.

            switch (gsReg)
            {
                case GS_REG_SIGNAL:
                {
                    PX86.PS2Emulator.GS.PS2Vulkan gs = PX86.PS2Emulator.GS.PS2Vulkan.instance;
                    int stall = gs?.GifSignalReturnStall((mask << 32) | (data & 0xFFFFFFFFUL)) ?? 0;
                    if (stall == 0)
                    {
                        // Fresh SIGNAL is visible immediately in GS CSR, but the EE and
                        // GIF are concurrent devices. End this synchronous GIF slice so
                        // the EE can observe/ack it before another SIGNAL is consumed.
                        signalSchedulerYieldPending = true;
                        return false;
                    }

                    // A SIGNAL collision stalls GIF until the EE acknowledges the
                    // already-pending CSR.SIGNAL.  The EE/GS side runs independently,
                    // so that acknowledge can race between GifSignalReturnStall()
                    // publishing signalPending and this GIF-side stall publication.
                    // If that happened, WriteCSR already promoted the pending SIGNAL
                    // and its ReleaseSignalStall() call necessarily arrived before
                    // signalStalled became visible.  Do not strand the GIF by arming
                    // a stall after its release edge has already happened.
                    signalStalled = true;
                    RefreshStoppedState();
                    CommitStat();

                    if (gs != null && !gs.SignalQueued)
                    {
                        signalStalled = false;
                        RefreshStoppedState();
                        CommitStat();
                        return false;
                    }

                    return true;
                }

                case GS_REG_FINISH:
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.QueueGifFinish();
                    return false;

                case GS_REG_LABEL:
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.GifLabel(data, mask);
                    return false;

                default:
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifRegister(gsReg, data);
                    return false;
            }
        }

    }
}
