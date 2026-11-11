using PX86;
using System;

namespace PX86.PS2Emulator.HWController.Mpeg2
{
    internal sealed unsafe partial class Mpeg2Decoder
    {
        private int DecodeMacroblockAddressIncrement()
        {
            int total = 0;
            for (int g = 0; g < 64; g++)
            {
                if (!Mpeg2Tables.Decode(r, Mpeg2Tables.MbAddrIncLut, out short v, out _))
                { regs.SetError(true); return total; }
                if (v == Mpeg2Tables.MBA_STUFFING) continue;
                if (v == Mpeg2Tables.MBA_ESCAPE) { total += 33; continue; }
                total += v; break;
            }
            return total;
        }

        private int DecodeIntraMbType()
        {
            Mpeg2Tables.Decode(r, Mpeg2Tables.MbTypeILut, out short v, out _);
            return v;
        }

        private void DecodeIntraBlock(int blockIndex, ReadOnlySpan<byte> w, int qscale, bool table1)
        {
            block.Clear();
            int cc = blockIndex < 4 ? 0 : (blockIndex == 4 ? 1 : 2);

            // DC: differential against the per-component predictor.
            int dcSize = DecodeDcSize(cc);
            int dcDiff = ReadDcDifferential(dcSize);
            dcPred[cc] += dcDiff;
            // Intra DC is not weighted: F[0][0] = dc * (8 >> intra_dc_precision).
            block[0] = dcPred[cc] << (3 - regs.IntraDcPrecision);

            ushort[] lut = table1 ? Mpeg2DctTables.Lut1 : Mpeg2DctTables.Lut0;
            ushort eobCode = table1 ? Mpeg2DctTables.Eob1Code : Mpeg2DctTables.Eob0Code;
            int eobLen = table1 ? Mpeg2DctTables.Eob1Len : Mpeg2DctTables.Eob0Len;

            byte[] scan = regs.AlternateScan ? Mpeg2Tables.AlternateScan : Mpeg2Tables.ZigZagScan;

            int n = 1; // AC start (DC already placed)
            DecodeAcRunLevels(lut, eobCode, eobLen, scan, w, qscale, intra: true, ref n);
            FinishBlock(blockIndex);
        }

        private void DecodeNonIntraBlock(int blockIndex, ReadOnlySpan<byte> w, int qscale)
        {
            block.Clear();

            byte[] scan = regs.AlternateScan ? Mpeg2Tables.AlternateScan : Mpeg2Tables.ZigZagScan;

            int n = 0;
            // First coefficient: the code '1s' means (run 0, level +/-1); EOB ('10')
            // cannot occur as the first coefficient.
            if (r.PeekBits(1) == 1)
            {
                r.SkipBits(1);
                int level = r.ReadBit() == 1 ? -1 : 1;
                PlaceNonIntra(scan[0], 0, level, w, qscale);
                n = 1;
            }

            DecodeAcRunLevels(Mpeg2DctTables.Lut0, Mpeg2DctTables.Eob0Code, Mpeg2DctTables.Eob0Len,
                scan, w, qscale, intra: false, ref n);
            FinishBlock(blockIndex);
        }

        private void DecodeAcRunLevels(ushort[] lut, ushort eobCode, int eobLen, byte[] scan, ReadOnlySpan<byte> w,
            int qscale, bool intra, ref int n)
        {
            const int maxLen = Mpeg2DctTables.Table0MaxLen;
            // Escape is the same code (0x1, 6 bits) in both B-14 and B-15.
            const ushort escCode = Mpeg2DctTables.Esc0Code;
            const int escLen = Mpeg2DctTables.Esc0Len;
            for (int guard = 0; guard < 64; guard++)
            {
                uint window = r.PeekBits(maxLen);

                if ((window >> (maxLen - eobLen)) == eobCode)
                {
                    r.SkipBits(eobLen);
                    return;
                }

                int run, level;
                bool mpeg2Escape = false;
                if ((window >> (maxLen - escLen)) == escCode)
                {
                    r.SkipBits(escLen);
                    run = (int)r.ReadBits(6);
                    // Escape level format: an IVF=1 stream is MPEG-2 syntax and its escapes
                    // carry a 12-bit level regardless of the MP1 bit (a stream can be decoded
                    // with CTRL MP1=1 AND IVF=1 over a pure MPEG-2 stream; the 8-bit MPEG-1 form
                    // desynced it by 4 bits, reproduced offline bit-exact). Only a genuine
                    // MPEG-1 stream (MP1=1, IVF=0) uses the 8/16-bit form.
                    mpeg2Escape = !(regs.Mpeg1 && !regs.IntraVlcFormat);
                    level = mpeg2Escape ? SignExtend(r.ReadBits(12), 12) : ReadMpeg1EscapeLevel();
                }
                else
                {
                    int e = lut[window];
                    if (e == 0)
                    {
                        return;
                    }
                    r.SkipBits(e & Mpeg2DctTables.LutLengthMask);
                    run = (e >> Mpeg2DctTables.LutRunShift) & Mpeg2DctTables.LutRunMask;
                    level = e >> Mpeg2DctTables.LutLevelShift;
                    if (r.ReadBit() == 1)
                        level = -level;
                }

                n += run;
                if (n >= 64)
                {
                    return;
                }
                int rp = scan[n];
                if (intra)
                {
                    if (mpeg2Escape)
                        PlaceIntraEscape(rp, n, level, w, qscale);
                    else
                        PlaceIntra(rp, n, level, w, qscale);
                }
                else if (mpeg2Escape) PlaceNonIntraEscape(rp, n, level, w, qscale);
                else PlaceNonIntra(rp, n, level, w, qscale);
                n++;
            }
        }

        // Intra AC dequant: f = (q * qscale * W) / 16, saturate to [-2048, 2047].
        // ISO 13818-2 "/" truncates toward ZERO (ffmpeg dequants the magnitude then
        // applies the sign); a plain >>4 floors negatives one step too low, which
        // shifted every negative AC coefficient of content MBs by -1 vs hardware.
        private void PlaceIntra(int rasterPos, int scanIdx, int q, ReadOnlySpan<byte> w, int qscale)
        {
            int mag = q < 0 ? -q : q;
            int f = (mag * qscale * w[scanIdx]) >> 4;
            if (q < 0) f = -f;
            block[rasterPos] = Saturate(f);
        }

        // MPEG2 escaped intra AC dequant: hardware shifts the raw SIGNED 12-bit level
        // directly (f = (q * qscale * W) >> 4 with q possibly negative), which floors
        // toward -infinity rather than truncating toward zero. Only escaped, negative
        // coefficients whose |q|*qscale*W isn't an exact multiple of 16 differ, by 1.
        private void PlaceIntraEscape(int rasterPos, int scanIdx, int q, ReadOnlySpan<byte> w, int qscale)
        {
            int f = (q * qscale * w[scanIdx]) >> 4;
            block[rasterPos] = Saturate(f);
        }

        // Non-intra dequant: f = ((2q + sign(q)) * qscale * W) / 32, saturate.
        private void PlaceNonIntra(int rasterPos, int scanIdx, int q, ReadOnlySpan<byte> w, int qscale)
        {
            int mag = q < 0 ? -q : q;
            int f = ((2 * mag + (mag != 0 ? 1 : 0)) * qscale * w[scanIdx]) >> 5;
            if (q < 0) f = -f;
            block[rasterPos] = Saturate(f);
        }

        private void PlaceNonIntraEscape(int rasterPos, int scanIdx, int q, ReadOnlySpan<byte> w, int qscale)
        {
            int f = ((2 * q + (q < 0 ? -1 : 1)) * qscale * w[scanIdx]) >> 5;
            block[rasterPos] = Saturate(f);
        }

        private static int Saturate(int v) => v < -2048 ? -2048 : (v > 2047 ? 2047 : v);

        private void FinishBlock(int blockIndex)
        {
            Mpeg2Tables.Idct(block);
            PlaceBlockIntoMacroblock(blockIndex);
        }

        // Track whether the macroblock currently being decoded is intra (set by Bdec).
        private bool IsIntraMb { get => s->IsIntraMb != 0; set => s->IsIntraMb = value ? (byte)1 : (byte)0; }

        private bool fieldDct { get => s->FieldDct != 0; set => s->FieldDct = value ? (byte)1 : (byte)0; }

        private void PlaceBlockIntoMacroblock(int blockIndex)
        {
            // Y0..Y3 tile the 16x16 luma; Cb/Cr are the 8x8 chroma planes.
            if (blockIndex < 4)
            {
                int colBase = (blockIndex & 1) * 8;
                if (fieldDct)
                {
                    int field = blockIndex >> 1; // 0 = top-field (even lines), 1 = bottom
                    for (int y = 0; y < 8; y++)
                        for (int x = 0; x < 8; x++)
                            mb[(field + y * 2) * 16 + (colBase + x)] = ClampSample(block[y * 8 + x]);
                }
                else
                {
                    int rowBase = (blockIndex >> 1) * 8;
                    for (int y = 0; y < 8; y++)
                        for (int x = 0; x < 8; x++)
                            mb[(rowBase + y) * 16 + (colBase + x)] = ClampSample(block[y * 8 + x]);
                }
            }
            else
            {
                int baseOff = blockIndex == 4 ? 256 : 320;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                        mb[baseOff + y * 8 + x] = ClampSample(block[y * 8 + x]);
            }
        }

        private short ClampSample(int v)
        {
            if (IsIntraMb)
                return (short)Mpeg2Tables.Clamp8(v);
            if (v < short.MinValue) return short.MinValue;
            if (v > short.MaxValue) return short.MaxValue;
            return (short)v;
        }

        private void EmitMacroblock()
        {
            // BDEC hardware-visible output is macroblock_16: 384 signed/zero-extended
            // 16-bit samples.  That is 768 bytes = 48 EE qwords.  Do not confuse this
            // with CSC input, which is macroblock_8 and is read by CSC as 48 u64 chunks
            // from the *input* FIFO.
            for (int i = 0; i < 384; i += 8)
                Stage(PackS16(i), PackS16(i + 4));
        }

        private void Stage(ulong lo, ulong hi)
        {
            int slot = (stagingHead + stagingCount) & (StagingCapacity - 1);
            int q = slot << 1;
            s->Staging[q] = lo;
            s->Staging[q + 1] = hi;
            stagingCount++;
        }

        private void ClearStaging()
        {
            stagingHead = 0;
            stagingCount = 0;
        }

        // Stream staged output into the 8-qword output FIFO. Stops (OutputStalled) when
        // the FIFO is full so the command stays BUSY until the fromIPU DMA drains and
        // resumes it; clears BUSY only when the whole result has left.
        private void FlushStaging()
        {
            if (!DrainStaging()) return;
            commandEmitting = false;
            regs.SetBusy(false);
        }

        private bool DrainStaging()
        {
            OutputStalled = false;
            while (stagingCount != 0)
            {
                int q = stagingHead << 1;
                if (!pushOutput(s->Staging[q], s->Staging[q + 1]))
                {
                    OutputStalled = true;   // FIFO full; resume on the next DMA3 drain
                    return false;
                }
                stagingHead = (stagingHead + 1) & (StagingCapacity - 1);
                stagingCount--;
            }
            return true;
        }

        // Drop any in-flight emit state (IPU reset / BCLR).
        public void ResetEmit()
        {
            ClearStaging();
            commandEmitting = false;
            OutputStalled = false;
            InputStalled = false;
            LastCodedBlockPattern = 0;
            cscM = 0;
            cscMbc = 0;
            cscActive = packActive = false;
            cscInputIndex = packM = packMbc = packInputIndex = 0;
            idecPhase = IdecPhase.Start;
        }

        private ulong PackS16(int idx)
        {
            ulong v = 0;
            for (int k = 0; k < 4; k++)
                v |= (ulong)(ushort)mb[idx + k] << (k * 16);
            return v;
        }

        private int DecodeDcSize(int cc)
        {
            if (cc == 0)
            {
                Mpeg2Tables.Decode(r, Mpeg2Tables.DctDcSizeLumaLut, out short s, out _);
                return s;
            }
            Mpeg2Tables.Decode(r, Mpeg2Tables.DctDcSizeChromaLut, out short c, out _);
            return c;
        }

        private int ReadDcDifferential(int size)
        {
            if (size == 0) return 0;
            uint val = r.ReadBits(size);
            int half = 1 << (size - 1);
            return val >= (uint)half ? (int)val : (int)val - (1 << size) + 1;
        }

        private static int SignExtend(uint value, int bits)
        {
            int shift = 32 - bits;
            return ((int)(value << shift)) >> shift;
        }

        // MPEG1 escape level (ISO 11172-2): an 8-bit code with two forbidden values that
        // signal an extended 8-bit magnitude.
        private int ReadMpeg1EscapeLevel()
        {
            int lc = (int)r.ReadBits(8);
            if (lc == 0x00) return (int)r.ReadBits(8);          // 128..255
            if (lc == 0x80) return (int)r.ReadBits(8) - 256;    // -256..-129
            return SignExtend((uint)lc, 8);                      // -127..127
        }
    }
}
