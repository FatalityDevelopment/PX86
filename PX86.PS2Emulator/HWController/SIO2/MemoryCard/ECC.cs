using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        private static void RecomputeAllEcc(byte[] img)
        {
            int pages = img.Length / PageSizeWithEcc;
            for (int p = 0; p < pages; p++)
                RecomputePageEcc(img, p);
        }

        private static void RecomputePageEcc(byte[] img, int page)
        {
            if (page < 0 || page >= img.Length / PageSizeWithEcc)
                return;

            int pageOff = page * PageSizeWithEcc;
            for (int j = 0; j < 4; j++)
            {
                uint ecc = CalculateEcc(img, pageOff + j * 128);
                int spare = pageOff + PageDataSize + j * 3;
                img[spare + 0] = (byte)ecc;
                img[spare + 1] = (byte)(ecc >> 8);
                img[spare + 2] = (byte)(ecc >> 16);
            }

            for (int k = 12; k < 16; k++)
                img[pageOff + PageDataSize + k] = 0;
        }

        private static uint CalculateEcc(byte[] buf, int offset)
        {
            byte columnParity = 0x77;
            byte lineParity0 = 0x7F;
            byte lineParity1 = 0x7F;

            for (int i = 0; i < 128; i++)
            {
                byte b = buf[offset + i];
                columnParity ^= EccColumnParityMask[b];
                if (EccParityTable[b] != 0)
                {
                    lineParity0 = (byte)(lineParity0 ^ (~i & 0x7F));
                    lineParity1 = (byte)(lineParity1 ^ (i & 0x7F));
                }
            }

            return (uint)(columnParity | (lineParity0 << 8) | (lineParity1 << 16));
        }

        // parity_table[b] = XOR of the bits of b (population count & 1).
        private static readonly byte[] EccParityTable = BuildParityTable();

        private static byte[] BuildParityTable()
        {
            byte[] t = new byte[256];
            for (int b = 0; b < 256; b++)
            {
                int parity = 0;
                int v = b;
                while (v != 0)
                {
                    parity ^= 1;
                    v &= v - 1;
                }
                t[b] = (byte)parity;
            }
            return t;
        }

        private static readonly byte[] EccColumnParityMask =
        {
            0, 7, 22, 17, 37, 34, 51, 52, 52, 51, 34, 37, 17, 22, 7, 0,
            67, 68, 85, 82, 102, 97, 112, 119, 119, 112, 97, 102, 82, 85, 68, 67,
            82, 85, 68, 67, 119, 112, 97, 102, 102, 97, 112, 119, 67, 68, 85, 82,
            17, 22, 7, 0, 52, 51, 34, 37, 37, 34, 51, 52, 0, 7, 22, 17,
            97, 102, 119, 112, 68, 67, 82, 85, 85, 82, 67, 68, 112, 119, 102, 97,
            34, 37, 52, 51, 7, 0, 17, 22, 22, 17, 0, 7, 51, 52, 37, 34,
            51, 52, 37, 34, 22, 17, 0, 7, 7, 0, 17, 22, 34, 37, 52, 51,
            112, 119, 102, 97, 85, 82, 67, 68, 68, 67, 82, 85, 97, 102, 119, 112,
            112, 119, 102, 97, 85, 82, 67, 68, 68, 67, 82, 85, 97, 102, 119, 112,
            51, 52, 37, 34, 22, 17, 0, 7, 7, 0, 17, 22, 34, 37, 52, 51,
            34, 37, 52, 51, 7, 0, 17, 22, 22, 17, 0, 7, 51, 52, 37, 34,
            97, 102, 119, 112, 68, 67, 82, 85, 85, 82, 67, 68, 112, 119, 102, 97,
            17, 22, 7, 0, 52, 51, 34, 37, 37, 34, 51, 52, 0, 7, 22, 17,
            82, 85, 68, 67, 119, 112, 97, 102, 102, 97, 112, 119, 67, 68, 85, 82,
            67, 68, 85, 82, 102, 97, 112, 119, 119, 112, 97, 102, 82, 85, 68, 67,
            0, 7, 22, 17, 37, 34, 51, 52, 52, 51, 34, 37, 17, 22, 7, 0
        };

    }
}
