using PX86;
using System;

namespace PX86.PS2Emulator.HWController.Mpeg2
{
    internal sealed partial class Mpeg2Decoder
    {
        // CSC: convert MBC raw 8-bit YCbCr macroblocks from the input FIFO to RGB.
        // command bits: MBC 0-10, DTE 26 (dither), OFM 27 (0=RGBA32,1=RGBA16).
        public void Csc(uint command)
        {
            InputStalled = false;
            OutputStalled = false;
            if (!cscActive)
            {
                cscActive = true;
                cscMbc = (int)(command & 0x7FFu);
                cscRgb16 = (command & (1u << 27)) != 0;
                cscDither = (command & (1u << 26)) != 0;
                cscM = cscInputIndex = 0;
            }
            while (cscM < cscMbc)
            {
                if (!commandEmitting)
                {
                    while (cscInputIndex < 384)
                    {
                        if (!r.HasBits(8)) { StallInput(); return; }
                        mb[cscInputIndex++] = (short)r.ReadBits(8);
                    }
                    CscEmit(cscRgb16, cscDither);
                    commandEmitting = true;
                }
                if (!DrainStaging()) return;
                commandEmitting = false;
                cscInputIndex = 0;
                cscM++;
            }
            cscActive = false;
            regs.SetBitPointer(r.BitPointer);
            regs.SetBusy(false);
        }

        private const int IpuYCoeff = 0x95;   //  1.1640625
        private const int IpuRcrCoeff = 0xcc; //  1.59375
        private const int IpuGcrCoeff = -0x68; // -0.8125
        private const int IpuGcbCoeff = -0x32; // -0.390625
        private const int IpuBcbCoeff = 0x102; //  2.015625

        private void CscEmit(bool rgb16, bool dither, bool sgn = false)
        {
            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 16; x++)
                {
                    int Y = mb[y * 16 + x];
                    int cidx = 256 + (y >> 1) * 8 + (x >> 1);
                    int Cb = mb[cidx] - 128;
                    int Cr = mb[cidx + 64] - 128;

                    int lum = (IpuYCoeff * Math.Max(0, Y - 16)) >> 6;
                    int rcr = (IpuRcrCoeff * Cr) >> 6;
                    int gcr = (IpuGcrCoeff * Cr) >> 6;
                    int gcb = (IpuGcbCoeff * Cb) >> 6;
                    int bcb = (IpuBcbCoeff * Cb) >> 6;

                    int R = Mpeg2Tables.Clamp8((lum + rcr + 1) >> 1);
                    int G = Mpeg2Tables.Clamp8((lum + gcr + gcb + 1) >> 1);
                    int B = Mpeg2Tables.Clamp8((lum + bcb + 1) >> 1);
                    // PS2 RGBA: byte0=R,1=G,2=B,3=A; alpha from the SETTH threshold rule,
                    // computed from the pre-bias R/G/B (matches hardware ordering: the
                    // threshold pass runs before the SGN bias below).
                    int A = ThresholdAlpha(R, G, B);
                    uint pixel = A == 0 ? 0u : (uint)(R | (G << 8) | (B << 16) | (A << 24));
                    // IDEC's SGN ("Bias=128") field: XOR the top bit of each of R/G/B
                    // (0x00808080 leaves the alpha byte untouched). Only IDEC ever passes
                    // sgn=true here; the CSC command always converts with sgn=false.
                    if (sgn)
                        pixel ^= 0x00808080u;
                    px[y * 16 + x] = pixel;
                }
            }

            if (!rgb16)
            {
                for (int i = 0; i < 256; i += 4)
                    Stage(px[i] | ((ulong)px[i + 1] << 32), px[i + 2] | ((ulong)px[i + 3] << 32));
            }
            else
            {
                for (int i = 0; i < 256; i++)
                    p16[i] = dither ? ToRgba5551Dither(px[i], i & 15, i >> 4) : ToRgba5551(px[i]);
                EmitRgb16(p16);
            }
        }

        // IPU 4x4 ordered-dither matrix (applied to each channel before 8->5 truncation).
        private static readonly int[] DitherMatrix =
        {
            -4,  0, -3,  1,
             2, -2,  3, -1,
            -3,  1, -4,  0,
             3, -1,  2, -2,
        };

        // RGBA32 (0xAABBGGRR in our packing) -> RGBA5551. The alpha bit is NOT "input
        // alpha is opaque" -- real hardware (IPUdither.cpp ipu_dither_reference/_sse2,
        // both the scalar and vectorized paths) sets it only when the source 8-bit
        // alpha is EXACTLY the SETTH "half" tier (0x40); both the fully-transparent
        // (0x00) and fully-opaque (0x80) tiers clear it. Using ">= 0x80" here made
        // ordinary opaque pixels come out with the bit set and half-transparent ones
        // come out clear -- backwards from what a game reading RGBA5551 output expects.
        private static ushort ToRgba5551(uint c)
        {
            int R = (int)(c & 0xFF), G = (int)((c >> 8) & 0xFF), B = (int)((c >> 16) & 0xFF);
            int A = (int)((c >> 24) & 0xFF);
            return (ushort)((R >> 3) | ((G >> 3) << 5) | ((B >> 3) << 10) | ((A == 0x40 ? 1 : 0) << 15));
        }

        private static ushort ToRgba5551Dither(uint c, int x, int y)
        {
            int d = DitherMatrix[(y & 3) * 4 + (x & 3)];
            int R = Mpeg2Tables.Clamp8((int)(c & 0xFF) + d);
            int G = Mpeg2Tables.Clamp8((int)((c >> 8) & 0xFF) + d);
            int B = Mpeg2Tables.Clamp8((int)((c >> 16) & 0xFF) + d);
            int A = (int)((c >> 24) & 0xFF);
            return (ushort)((R >> 3) | ((G >> 3) << 5) | ((B >> 3) << 10) | ((A == 0x40 ? 1 : 0) << 15));
        }

        private void EmitRgb16(ReadOnlySpan<ushort> p)
        {
            // 256 RGBA5551 -> 32 qwords, 8 pixels each.
            for (int i = 0; i < 256; i += 8)
            {
                ulong lo = 0, hi = 0;
                for (int k = 0; k < 4; k++) lo |= (ulong)p[i + k] << (k * 16);
                for (int k = 0; k < 4; k++) hi |= (ulong)p[i + 4 + k] << (k * 16);
                Stage(lo, hi);
            }
        }

        // Nearest CLUT entry for one RGB16 pixel, by squared distance in 5-bit component
        // space. Ties keep the LOWEST index: the comparison is strictly-greater, so a later
        // entry at the same distance never displaces an earlier one.
        private int ClosestVqIndex(ushort p)
        {
            int pr = p & 0x1F, pg = (p >> 5) & 0x1F, pb = (p >> 10) & 0x1F;
            int best = 0, bestDist = int.MaxValue;
            for (int k = 0; k < 16; k++)
            {
                int dr = pr - vqR[k], dg = pg - vqG[k], db = pb - vqB[k];
                int dist = dr * dr + dg * dg + db * db;
                if (bestDist > dist) { best = k; bestDist = dist; }
            }
            return best;
        }

        // PACK with OFM=0: vector-quantize the macroblock against the SETVQ CLUT and emit
        // 4-bit indices -- 16 rows x 8 bytes = 128 bytes = 8 qwords, a QUARTER of the RGB16
        // form. Two pixels per byte, even pixel in the low nibble, odd pixel in the high.
        private void EmitIndx4(ReadOnlySpan<ushort> p)
        {
            for (int i = 0; i < 16; i += 2)   // 2 rows of 8 bytes fill one qword
            {
                ulong lo = 0, hi = 0;
                for (int j = 0; j < 8; j++)
                {
                    int row = i * 16;
                    ulong b = (ulong)((ClosestVqIndex(p[row + 2 * j + 1]) << 4)
                                     | ClosestVqIndex(p[row + 2 * j]));
                    lo |= b << (j * 8);
                }
                for (int j = 0; j < 8; j++)
                {
                    int row = (i + 1) * 16;
                    ulong b = (ulong)((ClosestVqIndex(p[row + 2 * j + 1]) << 4)
                                     | ClosestVqIndex(p[row + 2 * j]));
                    hi |= b << (j * 8);
                }
                Stage(lo, hi);
            }
        }

        // PACK: read MBC RGBA32 macroblocks (256 px each) from the input FIFO and write
        // them back. command bits: MBC 0-10, DTE 26 (dither), OFM 27 (output format).
        //
        // OFM selects the output width: OFM=1 emits RGBA5551 (32 qwords per macroblock),
        // OFM=0 emits 4-bit VQ indices (8 qwords) against the SETVQ CLUT.
        public void Pack(uint command)
        {
            InputStalled = false;
            OutputStalled = false;
            bool dither = (command & (1u << 26)) != 0;
            bool ofm = (command & (1u << 27)) != 0;
            if (!packActive)
            {
                packActive = true;
                packMbc = (int)(command & 0x7FFu);
                packM = packInputIndex = 0;
            }
            while (packM < packMbc)
            {
                if (!commandEmitting)
                {
                    while (packInputIndex < 256)
                    {
                        if (!r.HasBits(32)) { StallInput(); return; }
                        int i = packInputIndex++;
                        // Input RGBA32 is byte order R,G,B,A; ReadBits(32) returns it MSB-first
                        // (R in the high byte), so repack into our 0xAABBGGRR layout.
                        uint v = r.ReadBits(32);
                        uint c = ((v >> 24) & 0xFF) | (((v >> 16) & 0xFF) << 8)
                               | (((v >> 8) & 0xFF) << 16) | ((v & 0xFF) << 24);
                        packPixels[i] = dither ? ToRgba5551Dither(c, i & 15, i >> 4) : ToRgba5551(c);
                    }
                    if (ofm) EmitRgb16(packPixels); else EmitIndx4(packPixels);
                    commandEmitting = true;
                }
                if (!DrainStaging()) return;
                commandEmitting = false;
                packInputIndex = 0;
                packM++;
            }
            packActive = false;
            regs.SetBitPointer(r.BitPointer);
            regs.SetBusy(false);
        }

    }
}
