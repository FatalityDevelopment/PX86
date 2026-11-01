using PX86;
using System;

namespace PX86.PS2Emulator.HWController.Mpeg2
{
    // Static MPEG2 (ISO/IEC 13818-2) decode tables and transforms shared by the IPU
    // decoder commands. VLC tables are stored as {code, length, value} and expanded once
    // into direct lookup tables (VlcLut) indexed by the next MaxLen bits of stream.
    internal static class Mpeg2Tables
    {
        public const int MB_INTRA = 1;
        public const int MB_PATTERN = 2;
        public const int MB_MOTION_BACKWARD = 4;
        public const int MB_MOTION_FORWARD = 8;
        public const int MB_QUANT = 16;

        // Sentinels for the macroblock_address_increment table.
        public const short MBA_ESCAPE = -1;   // 0000 0001 000
        public const short MBA_STUFFING = -2; // 0000 0001 111

        public readonly struct Vlc
        {
            public readonly ushort Code;
            public readonly byte Length;
            public readonly short Value;
            public Vlc(ushort code, byte length, short value) { Code = code; Length = length; Value = value; }
        }

        // Direct lookup form of a Vlc[] table: index = the next MaxLen bits of stream,
        // entry = length << 16 | (ushort)value, 0 = no code. First-write-wins in table order,
        // so it resolves exactly as a linear first-match scan over the array would.
        public sealed class VlcLut
        {
            public readonly int MaxLen;
            public readonly int[] Entries;

            public VlcLut(Vlc[] table, int maxLen)
            {
                MaxLen = maxLen;
                Entries = new int[1 << maxLen];
                for (int i = 0; i < table.Length; i++)
                {
                    ref readonly Vlc e = ref table[i];
                    int span = 1 << (maxLen - e.Length);
                    int first = e.Code << (maxLen - e.Length);
                    int packed = (e.Length << 16) | (ushort)e.Value;
                    for (int w = first; w < first + span; w++)
                        if (Entries[w] == 0)
                            Entries[w] = packed;
                }
            }
        }

        // Decode one VLC symbol from the reader using the given table. Returns the
        // symbol value and the number of bits the match consumed (0 = no match).
        public static bool Decode(Mpeg2BitReader r, VlcLut lut, out short value, out int bits)
        {
            int e = lut.Entries[r.PeekBits(lut.MaxLen)];
            if (e == 0)
            {
                value = 0;
                bits = 0;
                return false;
            }
            value = (short)e;
            bits = e >> 16;
            r.SkipBits(bits);
            return true;
        }

        // ---- Scan orders ----------------------------------------------------------
        public static readonly byte[] ZigZagScan =
        {
             0,  1,  8, 16,  9,  2,  3, 10,
            17, 24, 32, 25, 18, 11,  4,  5,
            12, 19, 26, 33, 40, 48, 41, 34,
            27, 20, 13,  6,  7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36,
            29, 22, 15, 23, 30, 37, 44, 51,
            58, 59, 52, 45, 38, 31, 39, 46,
            53, 60, 61, 54, 47, 55, 62, 63
        };

        public static readonly byte[] AlternateScan =
        {
             0,  8, 16, 24,  1,  9,  2, 10,
            17, 25, 32, 40, 48, 56, 57, 49,
            41, 33, 26, 18,  3, 11,  4, 12,
            19, 27, 34, 42, 50, 58, 35, 43,
            51, 59, 20, 28,  5, 13,  6, 14,
            21, 29, 36, 44, 52, 60, 37, 45,
            53, 61, 22, 30,  7, 15, 23, 31,
            38, 46, 54, 62, 39, 47, 55, 63
        };

        public static readonly byte[] DefaultIntraQuant =
        {
             8, 16, 19, 22, 26, 27, 29, 34,
            16, 16, 22, 24, 27, 29, 34, 37,
            19, 22, 26, 27, 29, 34, 34, 38,
            22, 22, 26, 27, 29, 34, 37, 40,
            22, 26, 27, 29, 32, 35, 40, 48,
            26, 27, 29, 32, 35, 40, 48, 58,
            26, 27, 29, 34, 38, 46, 56, 69,
            27, 29, 35, 38, 46, 56, 69, 83
        };

        // ---- VLC tables -----------------------------------------------------------

        // Table B-1: macroblock_address_increment. Escape/stuffing are sentinels.
        public static readonly Vlc[] MbAddrInc =
        {
            new(0b1,1,1),
            new(0b011,3,2), new(0b010,3,3),
            new(0b0011,4,4), new(0b0010,4,5),
            new(0b00011,5,6), new(0b00010,5,7),
            new(0b0000111,7,8), new(0b0000110,7,9),
            new(0b00001011,8,10), new(0b00001010,8,11),
            new(0b00001001,8,12), new(0b00001000,8,13),
            new(0b00000111,8,14), new(0b00000110,8,15),
            new(0b0000010111,10,16), new(0b0000010110,10,17),
            new(0b0000010101,10,18), new(0b0000010100,10,19),
            new(0b0000010011,10,20), new(0b0000010010,10,21),
            new(0b00000100011,11,22), new(0b00000100010,11,23),
            new(0b00000100001,11,24), new(0b00000100000,11,25),
            new(0b00000011111,11,26), new(0b00000011110,11,27),
            new(0b00000011101,11,28), new(0b00000011100,11,29),
            new(0b00000011011,11,30), new(0b00000011010,11,31),
            new(0b00000011001,11,32), new(0b00000011000,11,33),
            new(0b00000001111,11,MBA_STUFFING),
            new(0b00000001000,11,MBA_ESCAPE),
        };
        public const int MbAddrIncMaxLen = 11;

        // Table B-2: I-picture macroblock_type.
        public static readonly Vlc[] MbTypeI =
        {
            new(0b1,1,MB_INTRA),
            new(0b01,2,MB_QUANT|MB_INTRA),
        };
        public const int MbTypeIMaxLen = 2;

        // Table B-3: P-picture macroblock_type.
        public static readonly Vlc[] MbTypeP =
        {
            new(0b1,1,MB_MOTION_FORWARD|MB_PATTERN),
            new(0b01,2,MB_PATTERN),
            new(0b001,3,MB_MOTION_FORWARD),
            new(0b00011,5,MB_INTRA),
            new(0b00010,5,MB_QUANT|MB_MOTION_FORWARD|MB_PATTERN),
            new(0b00001,5,MB_QUANT|MB_PATTERN),
            new(0b000001,6,MB_QUANT|MB_INTRA),
        };
        public const int MbTypePMaxLen = 6;

        // Table B-4: B-picture macroblock_type.
        public static readonly Vlc[] MbTypeB =
        {
            new(0b10,2,MB_MOTION_FORWARD|MB_MOTION_BACKWARD),
            new(0b11,2,MB_MOTION_FORWARD|MB_MOTION_BACKWARD|MB_PATTERN),
            new(0b010,3,MB_MOTION_BACKWARD),
            new(0b011,3,MB_MOTION_BACKWARD|MB_PATTERN),
            new(0b0010,4,MB_MOTION_FORWARD),
            new(0b0011,4,MB_MOTION_FORWARD|MB_PATTERN),
            new(0b00011,5,MB_INTRA),
            new(0b00010,5,MB_QUANT|MB_MOTION_FORWARD|MB_MOTION_BACKWARD|MB_PATTERN),
            new(0b000011,6,MB_QUANT|MB_MOTION_FORWARD|MB_PATTERN),
            new(0b000010,6,MB_QUANT|MB_MOTION_BACKWARD|MB_PATTERN),
            new(0b000001,6,MB_QUANT|MB_INTRA),
        };
        public const int MbTypeBMaxLen = 6;

        // Table B-10: motion_code (signed).
        public static readonly Vlc[] MotionCode =
        {
            new(0b1,1,0),
            new(0b010,3,1), new(0b011,3,-1),
            new(0b0010,4,2), new(0b0011,4,-2),
            new(0b00010,5,3), new(0b00011,5,-3),
            new(0b0000110,7,4), new(0b0000111,7,-4),
            new(0b00001010,8,5), new(0b00001011,8,-5),
            new(0b00001000,8,6), new(0b00001001,8,-6),
            new(0b00000110,8,7), new(0b00000111,8,-7),
            new(0b0000010110,10,8), new(0b0000010111,10,-8),
            new(0b0000010100,10,9), new(0b0000010101,10,-9),
            new(0b0000010010,10,10), new(0b0000010011,10,-10),
            new(0b00000100010,11,11), new(0b00000100011,11,-11),
            new(0b00000100000,11,12), new(0b00000100001,11,-12),
            new(0b00000011110,11,13), new(0b00000011111,11,-13),
            new(0b00000011100,11,14), new(0b00000011101,11,-14),
            new(0b00000011010,11,15), new(0b00000011011,11,-15),
            new(0b00000011000,11,16), new(0b00000011001,11,-16),
        };
        public const int MotionCodeMaxLen = 11;

        // Table B-11: dmvector.
        public static readonly Vlc[] DmVector =
        {
            new(0b0,1,0),
            new(0b10,2,1), new(0b11,2,-1),
        };
        public const int DmVectorMaxLen = 2;

        // Table B-9: coded_block_pattern. Value = the 6-bit cbp (bit5=block0..bit0=block5).
        // Generated from FFmpeg ff_mpeg12_mbPatTable (index = cbp, entry = code/len).
        public static readonly Vlc[] CodedBlockPattern =
        {
            new(0x1,9,0), new(0xB,5,1), new(0x9,5,2), new(0xD,6,3),
            new(0xD,4,4), new(0x17,7,5), new(0x13,7,6), new(0x1F,8,7),
            new(0xC,4,8), new(0x16,7,9), new(0x12,7,10), new(0x1E,8,11),
            new(0x13,5,12), new(0x1B,8,13), new(0x17,8,14), new(0x13,8,15),
            new(0xB,4,16), new(0x15,7,17), new(0x11,7,18), new(0x1D,8,19),
            new(0x11,5,20), new(0x19,8,21), new(0x15,8,22), new(0x11,8,23),
            new(0xF,6,24), new(0xF,8,25), new(0xD,8,26), new(0x3,9,27),
            new(0xF,5,28), new(0xB,8,29), new(0x7,8,30), new(0x7,9,31),
            new(0xA,4,32), new(0x14,7,33), new(0x10,7,34), new(0x1C,8,35),
            new(0xE,6,36), new(0xE,8,37), new(0xC,8,38), new(0x2,9,39),
            new(0x10,5,40), new(0x18,8,41), new(0x14,8,42), new(0x10,8,43),
            new(0xE,5,44), new(0xA,8,45), new(0x6,8,46), new(0x6,9,47),
            new(0x12,5,48), new(0x1A,8,49), new(0x16,8,50), new(0x12,8,51),
            new(0xD,5,52), new(0x9,8,53), new(0x5,8,54), new(0x5,9,55),
            new(0xC,5,56), new(0x8,8,57), new(0x4,8,58), new(0x4,9,59),
            new(0x7,3,60), new(0xA,5,61), new(0x8,5,62), new(0xC,6,63),
        };
        public const int CodedBlockPatternMaxLen = 9;

        // Table B-12: dct_dc_size_luminance.
        public static readonly Vlc[] DctDcSizeLuma =
        {
            new(0b100,3,0), new(0b00,2,1), new(0b01,2,2), new(0b101,3,3),
            new(0b110,3,4), new(0b1110,4,5), new(0b11110,5,6), new(0b111110,6,7),
            new(0b1111110,7,8), new(0b11111110,8,9), new(0b111111110,9,10),
            new(0b111111111,9,11),   // B-12: size 11 is the 9-bit all-ones code, not a 10-bit one
        };
        public const int DctDcSizeLumaMaxLen = 9;

        // Table B-13: dct_dc_size_chrominance.
        public static readonly Vlc[] DctDcSizeChroma =
        {
            new(0b00,2,0), new(0b01,2,1), new(0b10,2,2), new(0b110,3,3),
            new(0b1110,4,4), new(0b11110,5,5), new(0b111110,6,6), new(0b1111110,7,7),
            new(0b11111110,8,8), new(0b111111110,9,9), new(0b1111111110,10,10),
            new(0b1111111111,10,11), // B-13: size 11 is the 10-bit all-ones code, not an 11-bit one
        };
        public const int DctDcSizeChromaMaxLen = 10;

        public static readonly VlcLut MbAddrIncLut = new(MbAddrInc, MbAddrIncMaxLen);
        public static readonly VlcLut MbTypeILut = new(MbTypeI, MbTypeIMaxLen);
        public static readonly VlcLut MbTypePLut = new(MbTypeP, MbTypePMaxLen);
        public static readonly VlcLut MbTypeBLut = new(MbTypeB, MbTypeBMaxLen);
        public static readonly VlcLut MotionCodeLut = new(MotionCode, MotionCodeMaxLen);
        public static readonly VlcLut DmVectorLut = new(DmVector, DmVectorMaxLen);
        public static readonly VlcLut CodedBlockPatternLut = new(CodedBlockPattern, CodedBlockPatternMaxLen);
        public static readonly VlcLut DctDcSizeLumaLut = new(DctDcSizeLuma, DctDcSizeLumaMaxLen);
        public static readonly VlcLut DctDcSizeChromaLut = new(DctDcSizeChroma, DctDcSizeChromaMaxLen);

        // ---- Inverse DCT: the exact fixed-point integer butterfly network real IPU
        // silicon runs (ISO 13818-2 permits an approximate IDCT within an IEEE-1180
        // error bound; the hardware's specific rounding is that approximation, and an
        // MPEG2 ENCODER's quantization is tuned assuming a decoder reproduces exactly
        // this error, not a mathematically "purer" IDCT). A separable float/cosine IDCT
        // is close enough that a single I-frame looks right, but every dequantized
        // residual added by BDEC/IDEC to a motion-compensated frame carries a slightly
        // different rounding than hardware would have produced, and that difference
        // compounds picture after picture instead of staying a one-frame rounding blip.
        // Constants and stage shifts below are the Chen-Wang butterfly network real
        // hardware uses (2048*sqrt(2)*cos(k*pi/16) for k=1,2,3,5,6,7).
        private const int W1 = 2841;
        private const int W2 = 2676;
        private const int W3 = 2408;
        private const int W5 = 1609;
        private const int W6 = 1108;
        private const int W7 = 565;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void Butterfly(out int t0, out int t1, int w0, int w1, int d0, int d1)
        {
            int tmp = w0 * (d0 + d1);
            t0 = tmp + (w1 - w0) * d1;
            t1 = tmp - (w1 + w0) * d0;
        }

        // In-place 8x8 inverse DCT. block holds dequantised coefficients in raster
        // order; result is clamped/saturated by the caller. Two passes (rows then
        // columns), each a butterfly network with its own rounding bias and shift
        // width; the row pass additionally truncates every lane to a signed 16-bit
        // value before the column pass reads it, matching the hardware's s16 working
        // buffer (legal streams never approach that range, but the truncation is part
        // of the exact behavior, not an omittable detail).
        public static void Idct(Span<int> block)
        {
            for (int i = 0; i < 8; i++)
            {
                int row = i * 8;
                int d0 = (block[row + 0] << 11) + 128;
                int d1 = block[row + 2];
                int d2 = block[row + 4] << 11;
                int d3 = block[row + 6];
                int t0 = d0 + d2;
                int t1 = d0 - d2;
                Butterfly(out int t2, out int t3, W6, W2, d3, d1);
                int a0 = t0 + t2, a1 = t1 + t3, a2 = t1 - t3, a3 = t0 - t2;

                int e0 = block[row + 1];
                int e1 = block[row + 3];
                int e2 = block[row + 5];
                int e3 = block[row + 7];
                Butterfly(out int u0, out int u1, W7, W1, e3, e0);
                Butterfly(out int u2, out int u3, W3, W5, e1, e2);
                int b0 = u0 + u2, b3 = u1 + u3;
                u0 -= u2;
                u1 -= u3;
                int b1 = (u0 + u1) * 181 >> 8;
                int b2 = (u0 - u1) * 181 >> 8;

                block[row + 0] = (short)((a0 + b0) >> 8);
                block[row + 1] = (short)((a1 + b1) >> 8);
                block[row + 2] = (short)((a2 + b2) >> 8);
                block[row + 3] = (short)((a3 + b3) >> 8);
                block[row + 4] = (short)((a3 - b3) >> 8);
                block[row + 5] = (short)((a2 - b2) >> 8);
                block[row + 6] = (short)((a1 - b1) >> 8);
                block[row + 7] = (short)((a0 - b0) >> 8);
            }

            for (int i = 0; i < 8; i++)
            {
                // Same gather down the column: even part from rows 0,2,4,6, odd from 1,3,5,7.
                int d0 = (block[i] << 11) + 65536;
                int d1 = block[16 + i];
                int d2 = block[32 + i] << 11;
                int d3 = block[48 + i];
                int t0 = d0 + d2;
                int t1 = d0 - d2;
                Butterfly(out int t2, out int t3, W6, W2, d3, d1);
                int a0 = t0 + t2, a1 = t1 + t3, a2 = t1 - t3, a3 = t0 - t2;

                int e0 = block[8 + i];
                int e1 = block[24 + i];
                int e2 = block[40 + i];
                int e3 = block[56 + i];
                Butterfly(out int u0, out int u1, W7, W1, e3, e0);
                Butterfly(out int u2, out int u3, W3, W5, e1, e2);
                int b0 = u0 + u2, b3 = u1 + u3;
                u0 = (u0 - u2) >> 8;
                u1 = (u1 - u3) >> 8;
                int b1 = (u0 + u1) * 181;
                int b2 = (u0 - u1) * 181;

                block[i]      = (short)((a0 + b0) >> 17);
                block[8 + i]  = (short)((a1 + b1) >> 17);
                block[16 + i] = (short)((a2 + b2) >> 17);
                block[24 + i] = (short)((a3 + b3) >> 17);
                block[32 + i] = (short)((a3 - b3) >> 17);
                block[40 + i] = (short)((a2 - b2) >> 17);
                block[48 + i] = (short)((a1 - b1) >> 17);
                block[56 + i] = (short)((a0 - b0) >> 17);
            }
        }

        public static int Clamp8(int v) => v < 0 ? 0 : (v > 255 ? 255 : v);
    }
}
