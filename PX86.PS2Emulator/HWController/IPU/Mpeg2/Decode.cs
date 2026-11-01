using PX86;
using System;

namespace PX86.PS2Emulator.HWController.Mpeg2
{
    internal sealed partial class Mpeg2Decoder
    {
        public void Bdec(uint command)
        {
            // First entry: decode the macroblock into staging. Re-entry after a DMA3 drain
            // (commandEmitting) skips straight to FlushStaging. Re-entry after an input stall
            // (!commandEmitting) re-decodes from the rolled-back bit position with more data.
            if (!commandEmitting)
            {
                InputStalled = false;
                bool intra = (command & (1u << 27)) != 0;
                bool dcReset = (command & (1u << 26)) != 0;
                // DT (bit 25) = the dct_type the EE already consumed from the stream:
                // 1 = field DCT, luma block rows interleave into alternating field lines.
                fieldDct = (command & (1u << 25)) != 0;
                int qscale = QScale((int)(command >> 16));

                if (dcReset)
                    ResetDcPredictors();

                if (!FbConsumed)
                {
                    r.SkipBitsUnchecked((int)(command & 0x3Fu));
                    FbConsumed = true;
                }
                // Checkpoint so a mid-macroblock input-FIFO underflow can be undone and retried
                // once the toIPU DMA feeds more (the 8-qword FIFO can't hold a whole MB).
                r.Checkpoint();
                int dc0 = dcPred[0], dc1 = dcPred[1], dc2 = dcPred[2];
                DecodeSixBlocks(intra, qscale);

                if (regs.Error && !r.Underflowed)
                {
                    r.AcceptCheckpoint();
                    ClearStaging();
                    commandEmitting = false;
                    LastCodedBlockPattern = 0;
                    regs.SetBitPointer(r.BitPointer);
                    regs.SetError(true);
                    // Finish from the failed decode position, without rewinding bytes
                    // that have already left the hardware input window.
                    return;
                }

                if (r.Underflowed)
                {
                    r.RollbackForRetry();
                    dcPred[0] = dc0; dcPred[1] = dc1; dcPred[2] = dc2;
                    regs.SetError(false);   // discard any error from the incomplete decode
                    regs.SetBusy(true);     // stay BUSY; retry on the next feed
                    InputStalled = true;
                    return;
                }
                r.AcceptCheckpoint();

                EmitMacroblock();
                regs.SetBitPointer(r.BitPointer);
                commandEmitting = true;
            }
            FlushStaging();
        }

        // Decode the 6 blocks (Y0-3, Cb, Cr) of one macroblock into the working mb[].
        private int DecodeSixBlocks(bool intra, int qscale)
        {
            IsIntraMb = intra;
            mb.Clear();

            if (intra)
            {
                ReadOnlySpan<byte> w = intraMatrix;
                // Intra VLC table one is MPEG2-only: IVF selects table B-15, while MPEG1
                // always uses the MPEG1/B-14 syntax regardless of the IVF bit.
                bool table1 = regs.IntraVlcFormat && !regs.Mpeg1;
                for (int b = 0; b < 6; b++)
                    DecodeIntraBlock(b, w, qscale, table1);
                LastCodedBlockPattern = 0x3F;
                return LastCodedBlockPattern;
            }
            else
            {
                ReadOnlySpan<byte> w = nonIntraMatrix;
                int cbp = DecodeCbp();
                for (int b = 0; b < 6; b++)
                {
                    if ((cbp & (1 << (5 - b))) != 0)
                        DecodeNonIntraBlock(b, w, qscale);
                }
                LastCodedBlockPattern = cbp & 0x3F;
                return LastCodedBlockPattern;
            }
        }

        private int DecodeCbp()
        {
            if (!Mpeg2Tables.Decode(r, Mpeg2Tables.CodedBlockPatternLut, out short cbp, out _))
                return 0;
            return cbp;
        }

        // IDEC: decode a run of intra macroblocks straight to RGB, stopping at the next
        // start code (the slice/picture boundary). command bits: QSC 16-20, DTE 26
        // (dither), OFM 27 (0=RGBA32, 1=RGBA16).
        public void Idec(uint command)
        {
            bool rgb16 = (command & (1u << 27)) != 0;
            bool dither = (command & (1u << 26)) != 0;
            bool sgn = (command & (1u << 25)) != 0;
            bool dtd = (command & (1u << 24)) != 0;
            InputStalled = false;
            OutputStalled = false;

            if (idecPhase == IdecPhase.Start)
            {
                r.SkipBitsUnchecked((int)(command & 0x3Fu));
                ResetDcPredictors();
                idecQscale = (int)((command >> 16) & 0x1Fu);
                idecPhase = IdecPhase.Macroblock;
            }

            for (;;)
            {
                if (idecPhase == IdecPhase.Macroblock)
                {
                    // The EE has already consumed the first address increment. Later
                    // increments belong between emitted macroblocks, not before this one.
                    r.Checkpoint();
                    int dc0 = dcPred[0], dc1 = dcPred[1], dc2 = dcPred[2];
                    int oldQscale = idecQscale;
                    int mbType = DecodeIntraMbType();
                    if (!r.Underflowed)
                        fieldDct = dtd && r.ReadBits(1) == 1;
                    if (!r.Underflowed && (mbType & Mpeg2Tables.MB_QUANT) != 0)
                        idecQscale = QScale((int)r.ReadBits(5));
                    if (!r.Underflowed && mbType != 0)
                        LastCodedBlockPattern = DecodeSixBlocks(intra: true, idecQscale);
                    if (r.Underflowed)
                    {
                        dcPred[0] = dc0; dcPred[1] = dc1; dcPred[2] = dc2;
                        idecQscale = oldQscale;
                        StallInputWithRetry();
                        return;
                    }
                    r.AcceptCheckpoint();
                    if (mbType == 0 || regs.Error)
                    {
                        idecPhase = IdecPhase.Start;
                        regs.SetError(true);
                        return;
                    }
                    CscEmit(rgb16, dither, sgn);
                    idecPhase = IdecPhase.Output;
                }

                if (idecPhase == IdecPhase.Output)
                {
                    if (!DrainStaging()) return;
                    idecPhase = IdecPhase.AddressIncrement;
                }

                r.Checkpoint();
                if (!r.HasBits(16)) { StallInputWithRetry(); return; }
                int increment = DecodeMacroblockAddressIncrement();
                if (r.Underflowed) { StallInputWithRetry(); return; }
                r.AcceptCheckpoint();
                if (increment <= 0)
                {
                    // The command owner performs the resumable SCD/ECD and TOP scan.
                    regs.SetError(false);
                    regs.SetBusy(false);
                    idecPhase = IdecPhase.Start;
                    return;
                }
                if (increment > 1) ResetDcPredictors();
                idecPhase = IdecPhase.Macroblock;
            }
        }

        private void StallInputWithRetry()
        {
            r.RollbackForRetry();
            StallInput();
        }

        private void StallInput()
        {
            InputStalled = true;
            regs.SetError(false);
            regs.SetBusy(true);
        }

    }
}
