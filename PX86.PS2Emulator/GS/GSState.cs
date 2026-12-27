using System.Runtime.InteropServices;
using System;

namespace PX86.PS2Emulator.GS
{
    internal sealed unsafe class GSState
    {
        [StructLayout(LayoutKind.Explicit)]
        private struct U32F32
        {
            [FieldOffset(0)] public uint U32;
            [FieldOffset(0)] public float F32;
        }

        // Single reusable overlapped converter for hot GS bit reinterpretation.
        private U32F32 floatConverter;
        public struct FrameContext
        {
            public ulong FRAME;
            public ulong ZBUF;
            public ulong XYOFFSET;
            public ulong SCISSOR;
            public ulong TEST;
            public ulong ALPHA;
            public ulong TEX0;
            public ulong TEX1;
            public ulong MIPTBP1;
            public ulong MIPTBP2;
            public ulong CLAMP;
            public ulong FBA;

            public uint FBP;
            public uint FBW;      // pixels
            public uint PSM;
            public uint FBMSK;

            public uint ZBP;
            public uint ZPSM;
            public bool ZMSK;

            public int OFX;
            public int OFY;
            public int SCAX0;
            public int SCAX1;
            public int SCAY0;
            public int SCAY1;

            public TextureState Texture;
        }

        public struct DecodedVertex
        {
            public GSVertex Vertex;
            public int RawX;
            public int RawY;
            public int OffsetX;
            public int OffsetY;
        }

        public struct DisplayCircuit
        {
            public ulong DISPFB;
            public ulong DISPLAY;
            public uint DBP;
            public uint DBW;      // 64 pixel units
            public uint PSM;
            public int DBX;
            public int DBY;
            public int Width;
            public int Height;
        }

        public struct TextureState
        {
            public uint TBP0;     // 256 byte units in TEX0
            public uint TBW;      // 64 pixel units
            public uint PSM;
            public uint TW;
            public uint TH;
            public uint TCC;
            public uint TFX;
            public uint CBP;      // 256 byte units
            public uint CPSM;
            public uint CSM;
            public uint CSA;
            public uint CLD;

            public readonly uint Width => 1u << (int)Math.Min(TW, 10u);
            public readonly uint Height => 1u << (int)Math.Min(TH, 10u);
            // TBW 0 is a legal buffer width, not "no texture": the GS addresses page
            // (y / pageH) * TBW + x / pageW, so a texture inside one page row samples
            // exactly as with TBW 1 (e.g. a 32x32 CT32 texture uploaded with TBW 0).
            public readonly bool Enabled => Width != 0 && Height != 0;
        }

        public ulong PMODE;
        public ulong SMODE1;
        public ref ulong SMODE2 => ref VertexRegs->SMODE2;
        public ulong SRFSH;
        public ulong SYNCH1;
        public ulong SYNCH2;
        public ulong SYNCV;
        public ulong EXTBUF;
        public ulong EXTDATA;
        public ulong EXTWRITE;
        public ulong BGCOLOR;
        public ulong CSR;
        public ulong IMR;
        public ulong BUSDIR;
        public ulong SIGLBLID;

        // The drawing registers the native GS front end reads and writes in place, at an
        // address that never moves (the per-context ones live in the pinned Context[]).
        [StructLayout(LayoutKind.Sequential)]
        internal struct VertexRegisters
        {
            public ulong RGBAQ;
            public ulong ST;
            public ulong UV;
            public ulong FOG;
            public uint PackedQBits;
            public uint Reserved;
            public ulong PRIM;
            public ulong PRMODECONT;
            public ulong PRMODE;
            public ulong FOGCOL;
            public ulong TEXA;
            public ulong DIMX;
            public ulong DTHE;
            public ulong COLCLAMP;
            public ulong PABE;
            public ulong SCANMSK;
            public ulong SMODE2;
            // Transfer parameters: the front-end kernel stores them itself.
            public ulong BITBLTBUF;
            public ulong TRXPOS;
            public ulong TRXREG;
            // Held here for the emitted CLUT request (PS2Vulkan's palette register and the
            // host->local transfer still arriving).
            public ulong TEXCLUT;
            public ulong TRXDIR;
            public uint TRXREMAINING;
            public uint Reserved2;
        }

        internal readonly VertexRegisters* VertexRegs = (VertexRegisters*)NativeMemory.AllocZeroed((nuint)sizeof(VertexRegisters));
        public ref ulong RGBAQ => ref VertexRegs->RGBAQ;
        public ref uint PackedQBits => ref VertexRegs->PackedQBits;
        public ref ulong ST => ref VertexRegs->ST;
        public ref ulong UV => ref VertexRegs->UV;
        public ref ulong FOG => ref VertexRegs->FOG;
        public ref ulong PRIM => ref VertexRegs->PRIM;
        public ref ulong PRMODECONT => ref VertexRegs->PRMODECONT;
        public ref ulong PRMODE => ref VertexRegs->PRMODE;
        public ref ulong FOGCOL => ref VertexRegs->FOGCOL;
        public ref ulong TEXA => ref VertexRegs->TEXA;
        public ref ulong TEXCLUT => ref VertexRegs->TEXCLUT;
        public ref ulong DIMX => ref VertexRegs->DIMX;
        public ref ulong DTHE => ref VertexRegs->DTHE;
        public ref ulong COLCLAMP => ref VertexRegs->COLCLAMP;
        public ref ulong PABE => ref VertexRegs->PABE;
        public ref ulong SCANMSK => ref VertexRegs->SCANMSK;

        public void Dispose() => NativeMemory.Free(VertexRegs);

        public GSState()
        {
            VertexRegs->PackedQBits = 0x3F800000u;
            VertexRegs->PRMODECONT = 1;
        }

        // Pinned: the native GS front end reads the context offsets in place.
        public FrameContext[] Context = GC.AllocateArray<FrameContext>(2, pinned: true);
        public DisplayCircuit[] Display = new DisplayCircuit[2];

        // GS PRIM bits 0-2 always select the primitive type.  Bits 3-10 are
        // selected from either PRIM or PRMODE depending on PRMODECONT.
        //
        // ps2tek: PRMODECONT=1 uses PRIM bits 3-10; otherwise PRMODE bits 3-10.
        private ulong EffectivePrimAttr => ((PRMODECONT & 1UL) != 0)
            ? (PRIM & 0x7F8UL)
            : (PRMODE & 0x7F8UL);

        public ulong EffectivePrim => (PRIM & 0x7UL) | EffectivePrimAttr;

        public uint CurrentPrimType => (uint)(PRIM & 0x7UL);
        public int CurrentContext => ((EffectivePrim >> 9) & 1UL) != 0 ? 1 : 0;
        public bool Gouraud => ((EffectivePrim >> 3) & 1UL) != 0;
        public bool Textured => ((EffectivePrim >> 4) & 1UL) != 0;
        public bool UseUV => ((EffectivePrim >> 8) & 1UL) != 0;
        public bool AlphaBlend => ((EffectivePrim >> 6) & 1UL) != 0;

        public uint CurrentColorNative
        {
            get
            {
                uint r = (uint)(RGBAQ & 0xFFUL);
                uint g = (uint)((RGBAQ >> 8) & 0xFFUL);
                uint b = (uint)((RGBAQ >> 16) & 0xFFUL);
                uint a = (uint)((RGBAQ >> 24) & 0xFFUL);
                return r | (g << 8) | (b << 16) | (a << 24); // GS native AABBGGRR
            }
        }

        public void Reset()
        {
            PMODE = SMODE1 = SMODE2 = SRFSH = SYNCH1 = SYNCH2 = SYNCV = 0;
            EXTBUF = EXTDATA = EXTWRITE = BGCOLOR = 0;
            // Real hardware has no CSR event bits (SIGNAL/FINISH/HSYNC/VSYNC/EDW)
            // pending at reset -- nothing has happened yet. FIFO-empty and rev/ID
            // bits are synthesized separately at read time (ReadCsrSnapshot), so
            // the stored field only tracks the mutable event bits. This was
            // previously `1UL << 1` (CSR_FINISH pre-asserted), which made FINISH
            // read as permanently pending from the very first instant -- confirmed
            // via DiagFinishSetCount/DiagFinishAckCount both staying 0 across a
            // full run while CSR still read FINISH=1 the entire time.
            CSR = 0;
            IMR = 0x7F00UL;
            BUSDIR = SIGLBLID = 0;
            PRIM = PRMODE = 0;
            PRMODECONT = 1;
            RGBAQ = 0x80000000UL | (0x3F800000UL << 32);
            PackedQBits = 0x3F800000u;
            ST = UV = FOG = FOGCOL = TEXA = TEXCLUT = DIMX = DTHE = COLCLAMP = PABE = SCANMSK = 0;

            for (int i = 0; i < 2; i++)
            {
                Context[i] = new FrameContext
                {
                    SCAX0 = 0,
                    SCAX1 = 4095,
                    SCAY0 = 0,
                    SCAY1 = 4095,
                    FBW = 0,
                    PSM = GSPsm.PSMCT32,
                    ZPSM = GSPsm.PSMZ32
                };
                Display[i] = new DisplayCircuit { Width = 640, Height = 480, PSM = GSPsm.PSMCT32 };
            }
        }

        public void SetFrame(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.FBP = (uint)(value & 0x1FFUL);
            uint fbw = Math.Min((uint)((value >> 16) & 0x3FUL), 32u);
            uint psm = (uint)((value >> 24) & 0x3FUL);
            uint fbmsk = (uint)(value >> 32);

            if (psm == GSPsm.PSMT8H)
            {
                psm = GSPsm.PSMCT32;
                fbmsk = 0x00FFFFFFu;
            }
            else if (psm == GSPsm.PSMT4HH)
            {
                psm = GSPsm.PSMCT32;
                fbmsk = 0x0FFFFFFFu;
            }
            else if (psm == GSPsm.PSMT4HL)
            {
                psm = GSPsm.PSMCT32;
                fbmsk = 0xF0FFFFFFu;
            }

            c.FRAME = (value & ~((0x3FUL << 16) | (0x3FUL << 24) | (0xFFFFFFFFUL << 32))) |
                ((ulong)fbw << 16) |
                ((ulong)psm << 24) |
                ((ulong)fbmsk << 32);
            c.FBW = fbw * 64u;
            c.PSM = psm;
            c.FBMSK = fbmsk;
        }

        public void SetZbuf(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.ZBUF = value;
            c.ZBP = (uint)(value & 0x1FFUL);
            // ZBUF.PSM is independent of FRAME.PSM. Its encoded four bits select
            // the Z-buffer storage mode; the full GS PSMZ value includes 0x30.
            c.ZPSM = ((uint)(value >> 24) & 0x0Fu) | 0x30u;
            c.ZMSK = ((value >> 32) & 1UL) != 0;
        }

        public void SetXYOffset(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.XYOFFSET = value;
            c.OFX = (int)(value & 0xFFFFUL);
            c.OFY = (int)((value >> 32) & 0xFFFFUL);
        }

        public void SetScissor(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.SCISSOR = value;
            c.SCAX0 = (int)(value & 0x7FFUL);
            c.SCAX1 = (int)((value >> 16) & 0x7FFUL);
            c.SCAY0 = (int)((value >> 32) & 0x7FFUL);
            c.SCAY1 = (int)((value >> 48) & 0x7FFUL);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint GetMtbaBitsPerPixel(uint psm) => psm switch
        {
            GSPsm.PSMCT16 or GSPsm.PSMCT16S => 16u,
            GSPsm.PSMT8 => 8u,
            GSPsm.PSMT4 => 4u,
            // High formats occupy lanes of the 32-bit page layout.
            GSPsm.PSMT8H or GSPsm.PSMT4HL or GSPsm.PSMT4HH => 32u,
            _ => 32u,
        };

        public void SetTex0(int ctx, ulong value, bool applyMtba = true)
        {
            ref FrameContext c = ref Context[ctx];
            // The decode is a function of TEX0 alone: a rewrite of the held value keeps it.
            if (c.TEX0 != value || c.Texture.TBP0 == 0 && c.Texture.TW == 0 && c.Texture.TH == 0)
                c.Texture = DecodeTex0(value);
            c.TEX0 = value;

            uint tw = c.Texture.TW;
            uint psm = c.Texture.PSM;
            uint bpp = GetMtbaBitsPerPixel(psm);
            uint maxTex = bpp < 32u ? 10u : 9u;
            bool mtba = ((c.TEX1 >> 9) & 1UL) != 0;
            bool depthFormat = (psm & 0x30u) == 0x30u;
            if (applyMtba && mtba && tw >= 5u && tw <= maxTex && !depthFormat)
            {
                uint width = 1u << (int)tw;
                uint bp = c.Texture.TBP0;
                uint bw = Math.Max(1u, width >> 6);
                uint addressBpp = bpp >> 2;
                uint texSize = (width * width * addressBpp) >> 9;

                bp = (bp + texSize) & 0x3FFFu;
                bw = Math.Max(bw >> 1, 1u);
                texSize = Math.Max(texSize >> 2, 1u);
                uint tbp1 = bp, tbw1 = bw;

                bp = (bp + texSize) & 0x3FFFu;
                bw = Math.Max(bw >> 1, 1u);
                texSize = Math.Max(texSize >> 2, 1u);
                uint tbp2 = bp, tbw2 = bw;

                bp = (bp + texSize) & 0x3FFFu;
                bw = Math.Max(bw >> 1, 1u);
                uint tbp3 = bp, tbw3 = bw;

                c.MIPTBP1 =
                    (ulong)tbp1 |
                    ((ulong)tbw1 << 14) |
                    ((ulong)tbp2 << 20) |
                    ((ulong)tbw2 << 34) |
                    ((ulong)tbp3 << 40) |
                    ((ulong)tbw3 << 54);
            }

        }

        public void ApplyPrim(ulong value)
        {
            value &= 0x7FFUL;

            if ((PRMODECONT & 1UL) != 0)
                PRIM = value;
            else
                PRIM = (PRIM & ~0x7UL) | (value & 0x7UL);
        }

        public void SetPrimMode(ulong value)
        {
            value &= 0x7F8UL;

            if ((PRMODECONT & 1UL) != 0)
                return;

            PRMODE = value;
            PRIM = (PRIM & 0x7UL) | value;
        }

        public void SetTex1(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.TEX1 = value;
        }

        public void SetMiptbp1(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.MIPTBP1 = value;
        }

        public void SetMiptbp2(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.MIPTBP2 = value;
        }

        public void SetClamp(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.CLAMP = value;
        }

        public void SetTest(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.TEST = value;
        }

        public void SetAlpha(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.ALPHA = value;
        }

        public void SetFba(int ctx, ulong value)
        {
            ref FrameContext c = ref Context[ctx];
            c.FBA = value;
        }

        public void SetDispFb(int circuit, ulong value)
        {
            var d = Display[circuit];
            d.DISPFB = value;
            d.DBP = (uint)(value & 0x1FFUL);
            d.DBW = (uint)((value >> 9) & 0x3FUL);
            d.PSM = (uint)((value >> 15) & 0x1FUL);
            d.DBX = (int)((value >> 32) & 0x7FFUL);
            d.DBY = (int)((value >> 43) & 0x7FFUL);
            Display[circuit] = d;
        }

        public void SetDisplay(int circuit, ulong value)
        {
            var d = Display[circuit];
            d.DISPLAY = value;
            uint magh = (uint)((value >> 23) & 0xFUL);
            uint magv = (uint)((value >> 27) & 0x3UL);
            uint dw = (uint)((value >> 32) & 0xFFFUL);
            uint dh = (uint)((value >> 44) & 0x7FFUL);
            uint width = dw + 1;
            uint height = dh + 1;
            // DISPLAY.DW/DH are inclusive raster extents. A partial final
            // magnified texel remains visible rather than truncating a source row.
            if (magh != 0) width = (dw + 1 + magh) / (magh + 1);
            if (magv != 0) height = (dh + 1 + magv) / (magv + 1);
            d.Width = width == 0 ? 640 : (int)Math.Min(width, 2048u);
            d.Height = height == 0 ? 480 : (int)Math.Min(height, 2048u);
            Display[circuit] = d;
        }

        public GSVertex DecodeXYZ(ulong value)
        {
            return DecodeXYZWithRaw(value).Vertex;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public GSVertex DecodeXYZFast(ulong value)
        {
            int ctx = CurrentContext;
            // By reference: only OFX/OFY are read, and a FrameContext is ~200 bytes.
            ref FrameContext c = ref Context[ctx];
            int rawX = (int)(value & 0xFFFFUL);
            int rawY = (int)((value >> 16) & 0xFFFFUL);
            int fixedX = rawX - c.OFX;

            // In interlaced frame mode OFY can alternate by one 12.4 subpixel unit
            // between fields. This renderer presents native fields with line doubling,
            // so preserving that low-nibble field phase here becomes a visible 1-pixel
            // vertical bob. Normalize only the interlaced field phase for raster Y.
            int rasterOfy = (SMODE2 & 0x3UL) == 0x3UL
                ? (int)(c.OFY & ~0xFu)
                : (int)c.OFY;
            int fixedY = rawY - rasterOfy;

            floatConverter.U32 = (uint)ST;
            float s = floatConverter.F32;
            floatConverter.U32 = (uint)(ST >> 32);
            float t = floatConverter.F32;
            uint qBits = (uint)(RGBAQ >> 32);
            float q;
            if (qBits == 0)
            {
                q = 1.0f;
            }
            else
            {
                floatConverter.U32 = qBits;
                q = floatConverter.F32;
            }

            return new GSVertex
            {
                X = fixedX >> 4,
                Y = fixedY >> 4,
                FixedX = fixedX,
                FixedY = fixedY,
                Z = (uint)(value >> 32),
                Color = CurrentColorNative,
                Fog = (byte)FOG,
                S = s,
                T = t,
                Q = q,
                U = (int)(UV & 0x3FFFUL),
                V = (int)((UV >> 16) & 0x3FFFUL),
            };
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public GSVertex DecodeXYZFFast(ulong value)
        {
            GSVertex v = DecodeXYZFast(value & 0x0000FFFFFFFFFFFFUL);
            v.Z = (uint)((value >> 32) & 0x00FFFFFFUL);
            FOG = (value >> 56) & 0xFFUL;
            v.Fog = (byte)FOG;
            return v;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public DecodedVertex DecodeXYZWithRaw(ulong value)
        {
            int ctx = CurrentContext;
            ref FrameContext c = ref Context[ctx];
            int rawX = (int)(value & 0xFFFFUL);
            int rawY = (int)((value >> 16) & 0xFFFFUL);
            int fixedX = rawX - c.OFX;

            // Match the field-normalized raster path used by presentation: interlaced
            // OFY field phase is not allowed to turn into a whole-pixel host bounce.
            int rasterOfy = (SMODE2 & 0x3UL) == 0x3UL
                ? (int)(c.OFY & ~0xFu)
                : (int)c.OFY;
            int fixedY = rawY - rasterOfy;
            int x = fixedX >> 4;
            int y = fixedY >> 4;

            var vertex = new GSVertex
            {
                X = x,
                Y = y,
                FixedX = fixedX,
                FixedY = fixedY,
                Z = (uint)((value >> 32) & 0xFFFFFFFFUL),
                Color = CurrentColorNative,
                Fog = (byte)(FOG & 0xFFUL),
                S = DecodeStS(),
                T = DecodeStT(),
                Q = DecodeStQ(),
                U = (int)(UV & 0x3FFFUL),
                V = (int)((UV >> 16) & 0x3FFFUL)
            };

            return new DecodedVertex
            {
                Vertex = vertex,
                RawX = rawX,
                RawY = rawY,
                OffsetX = c.OFX,
                OffsetY = rasterOfy
            };
        }

        public GSVertex DecodeXYZF(ulong value)
        {
            GSVertex v = DecodeXYZWithRaw(value & 0x0000FFFFFFFFFFFFUL).Vertex;
            v.Z = (uint)((value >> 32) & 0x00FFFFFFUL);
            FOG = (value >> 56) & 0xFFUL;
            v.Fog = (byte)FOG;
            return v;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public DecodedVertex DecodeXYZFWithRaw(ulong value)
        {
            var decoded = DecodeXYZWithRaw(value & 0x0000FFFFFFFFFFFFUL);
            decoded.Vertex.Z = (uint)((value >> 32) & 0x00FFFFFFUL);
            FOG = (value >> 56) & 0xFFUL;
            decoded.Vertex.Fog = (byte)FOG;
            return decoded;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private float DecodeStS()
        {
            floatConverter.U32 = (uint)ST;
            return floatConverter.F32;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private float DecodeStT()
        {
            floatConverter.U32 = (uint)(ST >> 32);
            return floatConverter.F32;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private float DecodeStQ()
        {
            uint q = (uint)(RGBAQ >> 32);
            if (q == 0)
                return 1.0f;

            floatConverter.U32 = q;
            return floatConverter.F32;
        }

        public static TextureState DecodeTex0(ulong value)
        {
            return new TextureState
            {
                TBP0 = (uint)(value & 0x3FFFUL),
                TBW = (uint)((value >> 14) & 0x3FUL),
                PSM = (uint)((value >> 20) & 0x3FUL),
                TW = (uint)((value >> 26) & 0xFUL),
                TH = (uint)((value >> 30) & 0xFUL),
                TCC = (uint)((value >> 34) & 0x1UL),
                TFX = (uint)((value >> 35) & 0x3UL),
                CBP = (uint)((value >> 37) & 0x3FFFUL),
                CPSM = (uint)((value >> 51) & 0xFUL),
                CSM = (uint)((value >> 55) & 0x1UL),
                CSA = (uint)((value >> 56) & 0x1FUL),
                CLD = (uint)((value >> 61) & 0x7UL)
            };
        }

        // GS_LOCAL (video memory) and GS_REGS are covered by the main-RAM
        // safety-net dump. This is GSState's own decoded register fields --
        // the actual source every draw/present/register-read consults, so it's
        // the authoritative copy to save, not a RAM.GS_REGS byte reinterpretation.
        private const int SavedStateSize = 718;

        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value =
                (uint)data[offset] |
                ((uint)data[offset + 1] << 8) |
                ((uint)data[offset + 2] << 16) |
                ((uint)data[offset + 3] << 24);

            offset += 4;
            return value;
        }

        private static void WriteInt32(byte[] data, ref int offset, int value)
        {
            WriteUInt32(data, ref offset, unchecked((uint)value));
        }

        private static int ReadInt32(byte[] data, ref int offset)
        {
            return unchecked((int)ReadUInt32(data, ref offset));
        }

        private static void WriteUInt64(byte[] data, ref int offset, ulong value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
            data[offset++] = (byte)(value >> 32);
            data[offset++] = (byte)(value >> 40);
            data[offset++] = (byte)(value >> 48);
            data[offset++] = (byte)(value >> 56);
        }

        private static ulong ReadUInt64(byte[] data, ref int offset)
        {
            ulong value =
                data[offset] |
                ((ulong)data[offset + 1] << 8) |
                ((ulong)data[offset + 2] << 16) |
                ((ulong)data[offset + 3] << 24) |
                ((ulong)data[offset + 4] << 32) |
                ((ulong)data[offset + 5] << 40) |
                ((ulong)data[offset + 6] << 48) |
                ((ulong)data[offset + 7] << 56);

            offset += 8;
            return value;
        }

        public byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            int offset = 0;

            WriteUInt64(data, ref offset, PMODE);
            WriteUInt64(data, ref offset, SMODE1);
            WriteUInt64(data, ref offset, SMODE2);
            WriteUInt64(data, ref offset, SRFSH);
            WriteUInt64(data, ref offset, SYNCH1);
            WriteUInt64(data, ref offset, SYNCH2);
            WriteUInt64(data, ref offset, SYNCV);
            WriteUInt64(data, ref offset, EXTBUF);
            WriteUInt64(data, ref offset, EXTDATA);
            WriteUInt64(data, ref offset, EXTWRITE);
            WriteUInt64(data, ref offset, BGCOLOR);
            WriteUInt64(data, ref offset, CSR);
            WriteUInt64(data, ref offset, IMR);
            WriteUInt64(data, ref offset, BUSDIR);
            WriteUInt64(data, ref offset, SIGLBLID);

            WriteUInt64(data, ref offset, PRIM);
            WriteUInt64(data, ref offset, PRMODECONT);
            WriteUInt64(data, ref offset, PRMODE);
            WriteUInt64(data, ref offset, RGBAQ);
            WriteUInt32(data, ref offset, PackedQBits);
            WriteUInt64(data, ref offset, ST);
            WriteUInt64(data, ref offset, UV);
            WriteUInt64(data, ref offset, FOG);
            WriteUInt64(data, ref offset, FOGCOL);
            WriteUInt64(data, ref offset, TEXA);
            WriteUInt64(data, ref offset, TEXCLUT);
            WriteUInt64(data, ref offset, DIMX);
            WriteUInt64(data, ref offset, DTHE);
            WriteUInt64(data, ref offset, COLCLAMP);
            WriteUInt64(data, ref offset, PABE);
            WriteUInt64(data, ref offset, SCANMSK);

            for (int i = 0; i < 2; i++)
            {
                ref FrameContext c = ref Context[i];

                WriteUInt64(data, ref offset, c.FRAME);
                WriteUInt64(data, ref offset, c.ZBUF);
                WriteUInt64(data, ref offset, c.XYOFFSET);
                WriteUInt64(data, ref offset, c.SCISSOR);
                WriteUInt64(data, ref offset, c.TEST);
                WriteUInt64(data, ref offset, c.ALPHA);
                WriteUInt64(data, ref offset, c.TEX0);
                WriteUInt64(data, ref offset, c.TEX1);
                WriteUInt64(data, ref offset, c.MIPTBP1);
                WriteUInt64(data, ref offset, c.MIPTBP2);
                WriteUInt64(data, ref offset, c.CLAMP);
                WriteUInt64(data, ref offset, c.FBA);

                WriteUInt32(data, ref offset, c.FBP);
                WriteUInt32(data, ref offset, c.FBW);
                WriteUInt32(data, ref offset, c.PSM);
                WriteUInt32(data, ref offset, c.FBMSK);
                WriteUInt32(data, ref offset, c.ZBP);
                WriteUInt32(data, ref offset, c.ZPSM);

                data[offset++] = (byte)(c.ZMSK ? 1 : 0);

                WriteInt32(data, ref offset, c.OFX);
                WriteInt32(data, ref offset, c.OFY);
                WriteInt32(data, ref offset, c.SCAX0);
                WriteInt32(data, ref offset, c.SCAX1);
                WriteInt32(data, ref offset, c.SCAY0);
                WriteInt32(data, ref offset, c.SCAY1);

                WriteUInt32(data, ref offset, c.Texture.TBP0);
                WriteUInt32(data, ref offset, c.Texture.TBW);
                WriteUInt32(data, ref offset, c.Texture.PSM);
                WriteUInt32(data, ref offset, c.Texture.TW);
                WriteUInt32(data, ref offset, c.Texture.TH);
                WriteUInt32(data, ref offset, c.Texture.TCC);
                WriteUInt32(data, ref offset, c.Texture.TFX);
                WriteUInt32(data, ref offset, c.Texture.CBP);
                WriteUInt32(data, ref offset, c.Texture.CPSM);
                WriteUInt32(data, ref offset, c.Texture.CSM);
                WriteUInt32(data, ref offset, c.Texture.CSA);
                WriteUInt32(data, ref offset, c.Texture.CLD);
            }

            for (int i = 0; i < 2; i++)
            {
                ref DisplayCircuit d = ref Display[i];

                WriteUInt64(data, ref offset, d.DISPFB);
                WriteUInt64(data, ref offset, d.DISPLAY);

                WriteUInt32(data, ref offset, d.DBP);
                WriteUInt32(data, ref offset, d.DBW);
                WriteUInt32(data, ref offset, d.PSM);

                WriteInt32(data, ref offset, d.DBX);
                WriteInt32(data, ref offset, d.DBY);
                WriteInt32(data, ref offset, d.Width);
                WriteInt32(data, ref offset, d.Height);
            }

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            PMODE = ReadUInt64(stateData, ref offset);
            SMODE1 = ReadUInt64(stateData, ref offset);
            SMODE2 = ReadUInt64(stateData, ref offset);
            SRFSH = ReadUInt64(stateData, ref offset);
            SYNCH1 = ReadUInt64(stateData, ref offset);
            SYNCH2 = ReadUInt64(stateData, ref offset);
            SYNCV = ReadUInt64(stateData, ref offset);
            EXTBUF = ReadUInt64(stateData, ref offset);
            EXTDATA = ReadUInt64(stateData, ref offset);
            EXTWRITE = ReadUInt64(stateData, ref offset);
            BGCOLOR = ReadUInt64(stateData, ref offset);
            CSR = ReadUInt64(stateData, ref offset);
            IMR = ReadUInt64(stateData, ref offset);
            BUSDIR = ReadUInt64(stateData, ref offset);
            SIGLBLID = ReadUInt64(stateData, ref offset);

            PRIM = ReadUInt64(stateData, ref offset);
            PRMODECONT = ReadUInt64(stateData, ref offset);
            PRMODE = ReadUInt64(stateData, ref offset);
            RGBAQ = ReadUInt64(stateData, ref offset);
            PackedQBits = ReadUInt32(stateData, ref offset);
            ST = ReadUInt64(stateData, ref offset);
            UV = ReadUInt64(stateData, ref offset);
            FOG = ReadUInt64(stateData, ref offset);
            FOGCOL = ReadUInt64(stateData, ref offset);
            TEXA = ReadUInt64(stateData, ref offset);
            TEXCLUT = ReadUInt64(stateData, ref offset);
            DIMX = ReadUInt64(stateData, ref offset);
            DTHE = ReadUInt64(stateData, ref offset);
            COLCLAMP = ReadUInt64(stateData, ref offset);
            PABE = ReadUInt64(stateData, ref offset);
            SCANMSK = ReadUInt64(stateData, ref offset);

            for (int i = 0; i < 2; i++)
            {
                FrameContext c = default;

                c.FRAME = ReadUInt64(stateData, ref offset);
                c.ZBUF = ReadUInt64(stateData, ref offset);
                c.XYOFFSET = ReadUInt64(stateData, ref offset);
                c.SCISSOR = ReadUInt64(stateData, ref offset);
                c.TEST = ReadUInt64(stateData, ref offset);
                c.ALPHA = ReadUInt64(stateData, ref offset);
                c.TEX0 = ReadUInt64(stateData, ref offset);
                c.TEX1 = ReadUInt64(stateData, ref offset);
                c.MIPTBP1 = ReadUInt64(stateData, ref offset);
                c.MIPTBP2 = ReadUInt64(stateData, ref offset);
                c.CLAMP = ReadUInt64(stateData, ref offset);
                c.FBA = ReadUInt64(stateData, ref offset);

                c.FBP = ReadUInt32(stateData, ref offset);
                c.FBW = ReadUInt32(stateData, ref offset);
                c.PSM = ReadUInt32(stateData, ref offset);
                c.FBMSK = ReadUInt32(stateData, ref offset);
                c.ZBP = ReadUInt32(stateData, ref offset);
                c.ZPSM = (ReadUInt32(stateData, ref offset) & 0x0Fu) | 0x30u;

                c.ZMSK = stateData[offset++] != 0;

                c.OFX = ReadInt32(stateData, ref offset);
                c.OFY = ReadInt32(stateData, ref offset);
                c.SCAX0 = ReadInt32(stateData, ref offset);
                c.SCAX1 = ReadInt32(stateData, ref offset);
                c.SCAY0 = ReadInt32(stateData, ref offset);
                c.SCAY1 = ReadInt32(stateData, ref offset);

                TextureState t = default;

                t.TBP0 = ReadUInt32(stateData, ref offset);
                t.TBW = ReadUInt32(stateData, ref offset);
                t.PSM = ReadUInt32(stateData, ref offset);
                t.TW = ReadUInt32(stateData, ref offset);
                t.TH = ReadUInt32(stateData, ref offset);
                t.TCC = ReadUInt32(stateData, ref offset);
                t.TFX = ReadUInt32(stateData, ref offset);
                t.CBP = ReadUInt32(stateData, ref offset);
                t.CPSM = ReadUInt32(stateData, ref offset);
                t.CSM = ReadUInt32(stateData, ref offset);
                t.CSA = ReadUInt32(stateData, ref offset);
                t.CLD = ReadUInt32(stateData, ref offset);

                c.Texture = t;
                Context[i] = c;
            }

            for (int i = 0; i < 2; i++)
            {
                DisplayCircuit d = default;

                d.DISPFB = ReadUInt64(stateData, ref offset);
                d.DISPLAY = ReadUInt64(stateData, ref offset);

                d.DBP = ReadUInt32(stateData, ref offset);
                d.DBW = ReadUInt32(stateData, ref offset);
                d.PSM = ReadUInt32(stateData, ref offset);

                d.DBX = ReadInt32(stateData, ref offset);
                d.DBY = ReadInt32(stateData, ref offset);
                d.Width = ReadInt32(stateData, ref offset);
                d.Height = ReadInt32(stateData, ref offset);

                Display[i] = d;
            }
        }
    }
}
