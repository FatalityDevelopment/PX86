using PX86;
using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.HWController.X86.MPEG2;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class IPU
    {
        private static int* CopyIntTable(int[] source)
        {
            int* p = (int*)NativeMemory.Alloc((nuint)source.Length, (nuint)sizeof(int));
            if (p == null) throw new OutOfMemoryException();
            for (int i = 0; i < source.Length; i++) p[i] = source[i];
            return p;
        }

        private static ushort* CopyU16Table(ushort[] source)
        {
            ushort* p = (ushort*)NativeMemory.Alloc((nuint)source.Length, (nuint)sizeof(ushort));
            if (p == null) throw new OutOfMemoryException();
            for (int i = 0; i < source.Length; i++) p[i] = source[i];
            return p;
        }

        internal static void IPUx86InitializeTables(IPUState* s)
        {
            s->VlcMbAddr = (nuint)CopyIntTable(IPUx86Mpeg2Tables.MbAddrIncLut.Entries);
            s->VlcMbTypeI = (nuint)CopyIntTable(IPUx86Mpeg2Tables.MbTypeILut.Entries);
            s->VlcMbTypeP = (nuint)CopyIntTable(IPUx86Mpeg2Tables.MbTypePLut.Entries);
            s->VlcMbTypeB = (nuint)CopyIntTable(IPUx86Mpeg2Tables.MbTypeBLut.Entries);
            s->VlcMotion = (nuint)CopyIntTable(IPUx86Mpeg2Tables.MotionCodeLut.Entries);
            s->VlcDmVector = (nuint)CopyIntTable(IPUx86Mpeg2Tables.DmVectorLut.Entries);
            s->VlcCbp = (nuint)CopyIntTable(IPUx86Mpeg2Tables.CodedBlockPatternLut.Entries);
            s->VlcDcLuma = (nuint)CopyIntTable(IPUx86Mpeg2Tables.DctDcSizeLumaLut.Entries);
            s->VlcDcChroma = (nuint)CopyIntTable(IPUx86Mpeg2Tables.DctDcSizeChromaLut.Entries);
            s->DctLut0 = (nuint)CopyU16Table(IPUx86DctTables.Lut0);
            s->DctLut1 = (nuint)CopyU16Table(IPUx86DctTables.Lut1);

            // Architectural quant matrices live in the canonical IPUState and are
            // initialized/reset by the IPU itself.  Backend initialization must never
            // overwrite them: InitializeX86() is legal after SETIQ or after loading a
            // state and must preserve the exact architectural image.

            ReadOnlySpan<int> dither = new int[]
            {
                -4,  0, -3,  1,
                 2, -2,  3, -1,
                -3,  1, -4,  0,
                 3, -1,  2, -2,
            };
            for (int i = 0; i < 16; i++) s->DitherMatrix[i] = dither[i];

            // Empty CLUT at cold power-on.  Build the nearest map once so PACK may run
            // immediately and then rebuild it only when SETVQ changes the CLUT.
            IPUx86RebuildVqLookupHost(s);
        }


        private static void IPUx86RebuildVqLookupHost(IPUState* s)
        {
            for (int p = 0; p < 32768; p++)
            {
                int pr = p & 0x1F;
                int pg = (p >> 5) & 0x1F;
                int pb = (p >> 10) & 0x1F;
                int best = 0;
                int bestDist = int.MaxValue;
                for (int k = 0; k < 16; k++)
                {
                    int dr = pr - s->VqR[k];
                    int dg = pg - s->VqG[k];
                    int db = pb - s->VqB[k];
                    int dist = dr * dr + dg * dg + db * db;
                    if (bestDist > dist)
                    {
                        bestDist = dist;
                        best = k;
                    }
                }
                s->VqNearest[p] = (byte)best;
            }
        }

        internal static void IPUx86FreeTables(IPUState* s)
        {
            if (s == null) return;
            if (s->VlcMbAddr != 0) NativeMemory.Free((void*)s->VlcMbAddr);
            if (s->VlcMbTypeI != 0) NativeMemory.Free((void*)s->VlcMbTypeI);
            if (s->VlcMbTypeP != 0) NativeMemory.Free((void*)s->VlcMbTypeP);
            if (s->VlcMbTypeB != 0) NativeMemory.Free((void*)s->VlcMbTypeB);
            if (s->VlcMotion != 0) NativeMemory.Free((void*)s->VlcMotion);
            if (s->VlcDmVector != 0) NativeMemory.Free((void*)s->VlcDmVector);
            if (s->VlcCbp != 0) NativeMemory.Free((void*)s->VlcCbp);
            if (s->VlcDcLuma != 0) NativeMemory.Free((void*)s->VlcDcLuma);
            if (s->VlcDcChroma != 0) NativeMemory.Free((void*)s->VlcDcChroma);
            if (s->DctLut0 != 0) NativeMemory.Free((void*)s->DctLut0);
            if (s->DctLut1 != 0) NativeMemory.Free((void*)s->DctLut1);

            s->VlcMbAddr = s->VlcMbTypeI = s->VlcMbTypeP = s->VlcMbTypeB = 0;
            s->VlcMotion = s->VlcDmVector = s->VlcCbp = 0;
            s->VlcDcLuma = s->VlcDcChroma = 0;
            s->DctLut0 = s->DctLut1 = 0;
        }
    }
}
