using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.GS
{
    internal sealed unsafe class GSVram
    {
        private const uint VramMaskBytes = 0x003FFFFF; // 4MB GS local memory
        private const uint VramMaskWords = 0x000FFFFF;
        private const int PageWordShift = 11; // 8 KiB GS page / 4-byte word
        private const int PageCount = 512;
        // The Vulkan backend never constructs GSVram as a renderer. This class is
        // retained for PS2 GS pixel format/address helpers and legacy save utilities.
        // Software texture-cache invalidation was removed with the software backend.
        private void InvalidateWord(uint word) { }
        public void BeginWriteBatch() { }
        public void EndWriteBatch() { }
        private void InvalidateTextureCache() { }

        // GS base units:
        // FRAME/DISPFB FBP/DBP are in 8192-byte units (32 local-memory blocks).
        // BITBLTBUF/TEX0/TEXCLUT base pointers are in 64-word units = 256 bytes.
        public static uint FrameBaseBytes(uint fbp) => (fbp << 13) & VramMaskBytes;
        public static uint TransferBaseBytes(uint bp) => (bp << 8) & VramMaskBytes;
        public static uint TextureBaseBytes(uint tbp) => (tbp << 8) & VramMaskBytes;

        public uint ReadNative(uint baseBytes, uint widthPixels, uint psm, int x, int y)
        {
            if (x < 0 || y < 0 || widthPixels == 0)
                return 0;

            uint bp = ByteBaseToBlock(baseBytes);
            uint bw = WidthPixelsToGsWidth(widthPixels);

            if (psm == GSPsm.PSMCT16 || psm == GSPsm.PSMCT16S || psm == GSPsm.PSMZ16 || psm == GSPsm.PSMZ16S)
            {
                bool depth = psm == GSPsm.PSMZ16 || psm == GSPsm.PSMZ16S;
                ushort p = Read16Unit(PixelAddress16(x, y, bp, bw,
                    psm == GSPsm.PSMCT16S || psm == GSPsm.PSMZ16S, depth));
                uint r = (uint)(p & 0x1F) << 3;
                uint g = (uint)((p >> 5) & 0x1F) << 3;
                uint b = (uint)((p >> 10) & 0x1F) << 3;
                uint a = (p & 0x8000) != 0 ? 0x80u : 0x00u;
                return r | (g << 8) | (b << 16) | (a << 24);
            }

            if (psm == GSPsm.PSMCT24 || psm == GSPsm.PSMZ24)
                return (Read32Unit(PixelAddress32(x, y, bp, bw, psm == GSPsm.PSMZ24)) & 0x00FFFFFFu) | 0x80000000u;

            return Read32Unit(PixelAddress32(x, y, bp, bw, psm == GSPsm.PSMZ32));
        }

        public void WriteNative(uint baseBytes, uint widthPixels, uint psm, int x, int y, uint color, uint mask)
        {
            if (x < 0 || y < 0 || widthPixels == 0)
                return;

            uint bp = ByteBaseToBlock(baseBytes);
            uint bw = WidthPixelsToGsWidth(widthPixels);

            if (psm == GSPsm.PSMCT16 || psm == GSPsm.PSMCT16S || psm == GSPsm.PSMZ16 || psm == GSPsm.PSMZ16S)
            {
                ushort c16 = Pack16(color);
                bool depth = psm == GSPsm.PSMZ16 || psm == GSPsm.PSMZ16S;
                uint addr = PixelAddress16(x, y, bp, bw,
                    psm == GSPsm.PSMCT16S || psm == GSPsm.PSMZ16S, depth);
                uint old16 = Read16Unit(addr);
                uint m16 = Mask32To16(mask);
                uint next16 = (old16 & m16) | ((uint)c16 & ~m16);
                Write16Unit(addr, (ushort)next16);
                InvalidateWord(addr >> 1);
                return;
            }

            bool depth32 = psm == GSPsm.PSMZ24 || psm == GSPsm.PSMZ32;
            uint addr32 = PixelAddress32(x, y, bp, bw, depth32);
            uint old32 = Read32Unit(addr32);
            if (psm == GSPsm.PSMCT24 || psm == GSPsm.PSMZ24)
                mask |= 0xFF000000u;
            Write32Unit(addr32, (old32 & mask) | (color & ~mask));
            InvalidateWord(addr32);
        }

        public uint ReadDepth(uint baseBytes, uint widthPixels, uint psm, int x, int y)
        {
            if (x < 0 || y < 0 || widthPixels == 0)
                return 0;

            uint bp = ByteBaseToBlock(baseBytes);
            uint bw = WidthPixelsToGsWidth(widthPixels);

            return psm switch
            {
                GSPsm.PSMZ16 => Read16Unit(PixelAddress16(x, y, bp, bw, false, true)),
                GSPsm.PSMZ16S => Read16Unit(PixelAddress16(x, y, bp, bw, true, true)),
                GSPsm.PSMZ24 => Read32Unit(PixelAddress32(x, y, bp, bw, true)) & 0x00FFFFFFu,
                _ => Read32Unit(PixelAddress32(x, y, bp, bw, true))
            };
        }

        public void WriteDepth(uint baseBytes, uint widthPixels, uint psm, int x, int y, uint depth)
        {
            if (x < 0 || y < 0 || widthPixels == 0)
                return;

            uint bp = ByteBaseToBlock(baseBytes);
            uint bw = WidthPixelsToGsWidth(widthPixels);

            switch (psm)
            {
                case GSPsm.PSMZ16:
                    {
                        uint addr = PixelAddress16(x, y, bp, bw, false, true);
                        Write16Unit(addr, (ushort)depth);
                        InvalidateWord(addr >> 1);
                        return;
                    }
                case GSPsm.PSMZ16S:
                    {
                        uint addr = PixelAddress16(x, y, bp, bw, true, true);
                        Write16Unit(addr, (ushort)depth);
                        InvalidateWord(addr >> 1);
                        return;
                    }
                case GSPsm.PSMZ24:
                    {
                        uint addr = PixelAddress32(x, y, bp, bw, true);
                        uint old = Read32Unit(addr);
                        Write32Unit(addr, (old & 0xFF000000u) | (depth & 0x00FFFFFFu));
                        InvalidateWord(addr);
                        return;
                    }
                default:
                    {
                        uint addr = PixelAddress32(x, y, bp, bw, true);
                        Write32Unit(addr, depth);
                        InvalidateWord(addr);
                        return;
                    }
            }
        }

        private uint SampleTextureUncached(in GSState.TextureState tex, ulong clamp, ulong texclut, ulong texa, int u, int v)
        {
            if (!tex.Enabled || tex.TBW == 0)
                return 0x80FFFFFFu;

            // Ensure the internal CLUT buffer is populated for indexed formats. The
            // load is normally triggered at TEX0 write time (UpdateClut); this covers
            // a forced reload after TEXFLUSH and the first sample of a fresh texture.
            if (IsIndexedPsm(tex.PSM) && !clutLoaded)
                LoadClut(tex, texclut, texa);

            uint width = tex.Width;
            uint height = tex.Height;
            if (width == 0 || height == 0)
                return 0x80FFFFFFu;

            int x = ApplyWrapOrClamp(u >> 4, (int)width, (uint)(clamp & 0x3UL), (int)((clamp >> 4) & 0x3FFUL), (int)((clamp >> 14) & 0x3FFUL));
            int y = ApplyWrapOrClamp(v >> 4, (int)height, (uint)((clamp >> 2) & 0x3UL), (int)((clamp >> 24) & 0x3FFUL), (int)((clamp >> 34) & 0x3FFUL));

            uint baseBytes = TextureBaseBytes(tex.TBP0);
            uint bp = tex.TBP0;
            uint bw = tex.TBW;
            uint tw = tex.TBW * 64u;

            if (tex.PSM == GSPsm.PSMT8)
            {
                byte idx = Read8Unit(PixelAddress8(x, y, bp, bw));
                return ClutLookup(tex, idx);
            }

            if (tex.PSM == GSPsm.PSMT8H)
            {
                byte idx = (byte)(Read32Unit(PixelAddress32(x, y, bp, bw)) >> 24);
                return ClutLookup(tex, idx);
            }

            if (tex.PSM == GSPsm.PSMT4)
            {
                byte idx = Read4Unit(PixelAddress4(x, y, bp, bw));
                return ClutLookup(tex, idx);
            }

            if (tex.PSM == GSPsm.PSMT4HL || tex.PSM == GSPsm.PSMT4HH)
            {
                uint word = Read32Unit(PixelAddress32(x, y, bp, bw));
                byte idx = tex.PSM == GSPsm.PSMT4HL ? (byte)((word >> 24) & 0x0Fu) : (byte)((word >> 28) & 0x0Fu);
                return ClutLookup(tex, idx);
            }

            if (tex.PSM == GSPsm.PSMCT16 || tex.PSM == GSPsm.PSMCT16S)
                return Expand16(Read16Unit(PixelAddress16(x, y, bp, bw, tex.PSM == GSPsm.PSMCT16S)), texa);
            if (tex.PSM == GSPsm.PSMCT24)
                return Expand24(Read32Unit(PixelAddress32(x, y, bp, bw)), texa);
            return ReadNative(baseBytes, tw, tex.PSM, x, y);
        }

        public void WriteTransferPixel(uint baseBytes, uint widthPixels, uint psm, int x, int y, uint pixel)
        {
            uint bp = ByteBaseToBlock(baseBytes);
            uint bw = WidthPixelsToGsWidth(widthPixels);

            switch (psm)
            {
                case GSPsm.PSMCT32:
                case GSPsm.PSMZ32:
                    {
                        uint addr = PixelAddress32(x, y, bp, bw, psm == GSPsm.PSMZ32);
                        Write32Unit(addr, pixel);
                        InvalidateWord(addr);
                        return;
                    }
                case GSPsm.PSMCT24:
                case GSPsm.PSMZ24:
                    {
                        uint addr = PixelAddress32(x, y, bp, bw, psm == GSPsm.PSMZ24);
                        uint old = Read32Unit(addr);
                        Write32Unit(addr, (old & 0xFF000000u) | (pixel & 0x00FFFFFFu));
                        InvalidateWord(addr);
                        return;
                    }
                case GSPsm.PSMCT16:
                case GSPsm.PSMZ16:
                    {
                        uint addr = PixelAddress16(x, y, bp, bw, false, psm == GSPsm.PSMZ16);
                        Write16Unit(addr, (ushort)pixel);
                        InvalidateWord(addr >> 1);
                        return;
                    }
                case GSPsm.PSMCT16S:
                case GSPsm.PSMZ16S:
                    {
                        uint addr = PixelAddress16(x, y, bp, bw, true, psm == GSPsm.PSMZ16S);
                        Write16Unit(addr, (ushort)pixel);
                        InvalidateWord(addr >> 1);
                        return;
                    }
                case GSPsm.PSMT8:
                    {
                        uint addr = PixelAddress8(x, y, bp, bw);
                        Write8Unit(addr, (byte)pixel);
                        InvalidateWord(addr >> 2);
                        return;
                    }
                case GSPsm.PSMT8H:
                    {
                        uint addr = PixelAddress32(x, y, bp, bw);
                        uint old = Read32Unit(addr);
                        Write32Unit(addr, (old & 0x00FFFFFFu) | ((pixel & 0xFFu) << 24));
                        InvalidateWord(addr);
                        return;
                    }
                case GSPsm.PSMT4:
                    {
                        uint addr = PixelAddress4(x, y, bp, bw);
                        Write4Unit(addr, (byte)pixel);
                        InvalidateWord((addr >> 1) >> 2);
                        return;
                    }
                case GSPsm.PSMT4HL:
                    {
                        uint addr = PixelAddress32(x, y, bp, bw);
                        uint old = Read32Unit(addr);
                        Write32Unit(addr, (old & 0xF0FFFFFFu) | ((pixel & 0x0Fu) << 24));
                        InvalidateWord(addr);
                        return;
                    }
                case GSPsm.PSMT4HH:
                    {
                        uint addr = PixelAddress32(x, y, bp, bw);
                        uint old = Read32Unit(addr);
                        Write32Unit(addr, (old & 0x0FFFFFFFu) | ((pixel & 0x0Fu) << 28));
                        InvalidateWord(addr);
                        return;
                    }
            }
        }


        public void WriteTransferPair32(uint baseBytes, uint widthPixels, uint psm, int x, int y, uint pixel0, bool hasPixel1, uint pixel1)
            => WriteTransferPair32Prepared(ByteBaseToBlock(baseBytes), WidthPixelsToGsWidth(widthPixels), psm, x, y, pixel0, hasPixel1, pixel1);

        public void WriteTransferPair32Prepared(uint bp, uint bw, uint psm, int x, int y, uint pixel0, bool hasPixel1, uint pixel1)
        {
            bool depth = psm == GSPsm.PSMZ32 || psm == GSPsm.PSMZ24;

            uint addr0 = PixelAddress32(x, y, bp, bw, depth);
            if (psm == GSPsm.PSMCT24 || psm == GSPsm.PSMZ24)
            {
                uint old0 = Read32Unit(addr0);
                Write32Unit(addr0, (old0 & 0xFF000000u) | (pixel0 & 0x00FFFFFFu));
            }
            else
            {
                Write32Unit(addr0, pixel0);
            }
            InvalidateWord(addr0);

            if (!hasPixel1)
                return;

            uint addr1 = PixelAddress32(x + 1, y, bp, bw, depth);
            if (psm == GSPsm.PSMCT24 || psm == GSPsm.PSMZ24)
            {
                uint old1 = Read32Unit(addr1);
                Write32Unit(addr1, (old1 & 0xFF000000u) | (pixel1 & 0x00FFFFFFu));
            }
            else
            {
                Write32Unit(addr1, pixel1);
            }
            InvalidateWord(addr1);
        }

        public void WriteTransferQuad16(uint baseBytes, uint widthPixels, uint psm, int x, int y, uint p0, bool has1, uint p1, bool has2, uint p2, bool has3, uint p3)
            => WriteTransferQuad16Prepared(ByteBaseToBlock(baseBytes), WidthPixelsToGsWidth(widthPixels), psm, x, y, p0, has1, p1, has2, p2, has3, p3);

        public void WriteTransferQuad16Prepared(uint bp, uint bw, uint psm, int x, int y, uint p0, bool has1, uint p1, bool has2, uint p2, bool has3, uint p3)
        {
            bool depth = psm == GSPsm.PSMZ16 || psm == GSPsm.PSMZ16S;
            bool interleaved = psm == GSPsm.PSMCT16S || psm == GSPsm.PSMZ16S;

            uint addr0 = PixelAddress16(x, y, bp, bw, interleaved, depth);
            Write16Unit(addr0, (ushort)p0);
            InvalidateWord(addr0 >> 1);
            if (!has1) return;

            uint addr1 = PixelAddress16(x + 1, y, bp, bw, interleaved, depth);
            Write16Unit(addr1, (ushort)p1);
            InvalidateWord(addr1 >> 1);
            if (!has2) return;

            uint addr2 = PixelAddress16(x + 2, y, bp, bw, interleaved, depth);
            Write16Unit(addr2, (ushort)p2);
            InvalidateWord(addr2 >> 1);
            if (!has3) return;

            uint addr3 = PixelAddress16(x + 3, y, bp, bw, interleaved, depth);
            Write16Unit(addr3, (ushort)p3);
            InvalidateWord(addr3 >> 1);
        }

        public void WriteTransferOct8(uint baseBytes, uint widthPixels, uint psm, int x, int y, ulong packed, int count)
            => WriteTransferOct8Prepared(ByteBaseToBlock(baseBytes), WidthPixelsToGsWidth(widthPixels), psm, x, y, packed, count);

        public void WriteTransferOct8Prepared(uint bp, uint bw, uint psm, int x, int y, ulong packed, int count)
        {
            if (count <= 0)
                return;
            if (count > 8)
                count = 8;

            if (psm == GSPsm.PSMT8)
            {
                int cy = Math.Max(0, y);
                int pageY = cy >> 6;
                int sy = cy & 63;
                int bwPages = Math.Max(1, (int)(bw >> 1));
                uint rowBase = (bp * 256u) + (uint)(pageY * bwPages * 8192);
                int blockRow = (sy >> 4) & 3;
                int columnRow = sy & 15;
                uint lastWord = 0xFFFFFFFFu;

                for (int i = 0; i < count; i++)
                {
                    int cx = Math.Max(0, x + i);
                    int pageX = cx >> 7;
                    int sx = cx & 127;
                    uint addr = rowBase
                        + (uint)(pageX * 8192)
                        + (uint)(Block8[blockRow, (sx >> 4) & 7] * 256)
                        + Column8[columnRow, sx & 15];

                    Write8Unit(addr, (byte)((packed >> (i * 8)) & 0xFFUL));
                    uint word = (addr >> 2) & VramMaskWords;
                    if (word != lastWord)
                    {
                        InvalidateWord(word);
                        lastWord = word;
                    }
                }
                return;
            }

            if (psm == GSPsm.PSMT8H)
            {
                int cy = Math.Max(0, y);
                int pageY = cy >> 5;
                int sy = cy & 31;
                int bwPages = Math.Max(1, (int)bw);
                uint rowBase = (bp * 64u) + (uint)(pageY * bwPages * 2048);
                int blockRow = (sy >> 3) & 3;
                int columnRow = sy & 7;

                for (int i = 0; i < count; i++)
                {
                    int cx = Math.Max(0, x + i);
                    int pageX = cx >> 6;
                    int sx = cx & 63;
                    uint addr = rowBase
                        + (uint)(pageX * 2048)
                        + (uint)(Block32[blockRow, (sx >> 3) & 7] * 64)
                        + Column32[columnRow, sx & 7];

                    uint old = Read32Unit(addr);
                    uint pix = (uint)((packed >> (i * 8)) & 0xFFUL);
                    Write32Unit(addr, (old & 0x00FFFFFFu) | (pix << 24));
                    InvalidateWord(addr);
                }
            }
        }

        public void WriteTransferHex4(uint baseBytes, uint widthPixels, uint psm, int x, int y, ulong packed, int count)
            => WriteTransferHex4Prepared(ByteBaseToBlock(baseBytes), WidthPixelsToGsWidth(widthPixels), psm, x, y, packed, count);

        public void WriteTransferHex4Prepared(uint bp, uint bw, uint psm, int x, int y, ulong packed, int count)
        {
            if (count <= 0)
                return;
            if (count > 16)
                count = 16;

            if (psm == GSPsm.PSMT4)
            {
                int cy = Math.Max(0, y);
                int pageY = cy >> 7;
                int sy = cy & 127;
                int bwPages = Math.Max(1, (int)(bw >> 1));
                uint rowBase = (bp * 512u) + (uint)(pageY * bwPages * 16384);
                int blockRow = (sy >> 4) & 7;
                int columnRow = sy & 15;
                uint lastWord = 0xFFFFFFFFu;

                for (int i = 0; i < count; i++)
                {
                    int cx = Math.Max(0, x + i);
                    int pageX = cx >> 7;
                    int sx = cx & 127;
                    uint addr = rowBase
                        + (uint)(pageX * 16384)
                        + (uint)(Block4[blockRow, (sx >> 5) & 3] * 512)
                        + Column4[columnRow, sx & 31];

                    Write4Unit(addr, (byte)((packed >> (i * 4)) & 0x0FUL));
                    uint word = ((addr >> 1) >> 2) & VramMaskWords;
                    if (word != lastWord)
                    {
                        InvalidateWord(word);
                        lastWord = word;
                    }
                }
                return;
            }

            if (psm == GSPsm.PSMT4HL || psm == GSPsm.PSMT4HH)
            {
                int shift = psm == GSPsm.PSMT4HL ? 24 : 28;
                uint clear = psm == GSPsm.PSMT4HL ? 0xF0FFFFFFu : 0x0FFFFFFFu;
                int cy = Math.Max(0, y);
                int pageY = cy >> 5;
                int sy = cy & 31;
                int bwPages = Math.Max(1, (int)bw);
                uint rowBase = (bp * 64u) + (uint)(pageY * bwPages * 2048);
                int blockRow = (sy >> 3) & 3;
                int columnRow = sy & 7;

                for (int i = 0; i < count; i++)
                {
                    int cx = Math.Max(0, x + i);
                    int pageX = cx >> 6;
                    int sx = cx & 63;
                    uint addr = rowBase
                        + (uint)(pageX * 2048)
                        + (uint)(Block32[blockRow, (sx >> 3) & 7] * 64)
                        + Column32[columnRow, sx & 7];

                    uint old = Read32Unit(addr);
                    uint pix = (uint)((packed >> (i * 4)) & 0x0FUL);
                    Write32Unit(addr, (old & clear) | (pix << shift));
                    InvalidateWord(addr);
                }
            }
        }


        public uint ReadTransferPixel(uint baseBytes, uint widthPixels, uint psm, int x, int y)
        {
            uint bp = ByteBaseToBlock(baseBytes);
            uint bw = WidthPixelsToGsWidth(widthPixels);

            return psm switch
            {
                GSPsm.PSMCT32 => Read32Unit(PixelAddress32(x, y, bp, bw)),
                GSPsm.PSMZ32 => Read32Unit(PixelAddress32(x, y, bp, bw, true)),
                GSPsm.PSMCT24 => Read32Unit(PixelAddress32(x, y, bp, bw)) & 0x00FFFFFFu,
                GSPsm.PSMZ24 => Read32Unit(PixelAddress32(x, y, bp, bw, true)) & 0x00FFFFFFu,
                GSPsm.PSMCT16 => Read16Unit(PixelAddress16(x, y, bp, bw, false)),
                GSPsm.PSMZ16 => Read16Unit(PixelAddress16(x, y, bp, bw, false, true)),
                GSPsm.PSMCT16S => Read16Unit(PixelAddress16(x, y, bp, bw, true)),
                GSPsm.PSMZ16S => Read16Unit(PixelAddress16(x, y, bp, bw, true, true)),
                GSPsm.PSMT8 => Read8Unit(PixelAddress8(x, y, bp, bw)),
                GSPsm.PSMT8H => Read32Unit(PixelAddress32(x, y, bp, bw)) >> 24,
                GSPsm.PSMT4 => Read4Unit(PixelAddress4(x, y, bp, bw)),
                GSPsm.PSMT4HL => (Read32Unit(PixelAddress32(x, y, bp, bw)) >> 24) & 0x0Fu,
                GSPsm.PSMT4HH => (Read32Unit(PixelAddress32(x, y, bp, bw)) >> 28) & 0x0Fu,
                _ => Read32Unit(PixelAddress32(x, y, bp, bw))
            };
        }

        internal static int ApplyWrapOrClamp(int coord, int size, uint mode, int min, int max)
        {
            if (size <= 0)
                return 0;

            if (mode == 1)
                return coord < 0 ? 0 : coord >= size ? size - 1 : coord;

            if (mode == 2)
            {
                int hi = max >= min ? max : size - 1;
                if (coord < min) return min < 0 ? 0 : min >= size ? size - 1 : min;
                if (coord > hi) return hi < 0 ? 0 : hi >= size ? size - 1 : hi;
                return coord >= size ? size - 1 : coord;
            }

            if (mode == 3)
            {
                return (coord & min) | max;
            }

            // REPEAT (mode 0): wrap by the texture size (power-of-two in practice).
            coord %= size;
            if (coord < 0) coord += size;
            return coord;
        }

        // ---- CLUT (palette) cache ----
        //
        // The GS keeps an internal palette buffer that is (re)loaded from local memory
        // only when TEX0.CLD requests it. Sampling indexes this buffer, NOT live VRAM,
        // so a game can overwrite the source palette region after loading without
        // disturbing an in-flight texture. We snapshot the full 256-entry buffer at
        // load time using the same per-entry addressing the GS uses, then look up
        // against the snapshot. CSM1 (grid) preserves the previously-working math;
        // CSM2 (linear, addressed via TEXCLUT) is handled as a best-effort path and is
        // rare in practice.
        // The GS CLUT is 1 KiB: 256 32-bit entries or 512 16-bit entries.
        private readonly uint[] clut = new uint[512];
        private bool clutLoaded;
        private uint clutCbp0, clutCbp1;

        public void TexFlush()
        {
            clutLoaded = false;
            InvalidateTextureCache();
        }

        private static bool IsIndexedPsm(uint psm) =>
            psm == GSPsm.PSMT8 || psm == GSPsm.PSMT4 ||
            psm == GSPsm.PSMT8H || psm == GSPsm.PSMT4HL || psm == GSPsm.PSMT4HH;

        // Evaluate TEX0.CLD and (re)load the palette buffer when required. Called at
        // TEX0/TEX2 write time so the load happens exactly when hardware does it.
        public void UpdateClut(in GSState.TextureState tex, ulong texclut, ulong texa)
        {
            if (!IsIndexedPsm(tex.PSM))
                return;

            bool load;
            switch (tex.CLD)
            {
                case 0: load = !clutLoaded; break;                 // keep existing buffer
                case 1: load = true; break;                        // reload
                case 2: load = true; clutCbp0 = tex.CBP; break;    // reload + copy CBP0
                case 3: load = true; clutCbp1 = tex.CBP; break;    // reload + copy CBP1
                case 4: load = tex.CBP != clutCbp0; clutCbp0 = tex.CBP; break; // reload if CBP!=CBP0
                case 5: load = tex.CBP != clutCbp1; clutCbp1 = tex.CBP; break; // reload if CBP!=CBP1
                default: load = true; break;
            }

            if (load)
            {
                // Expanded indexed texels from the previous internal palette are no
                // longer valid even when TEX0's addresses did not change.
                InvalidateTextureCache();
                LoadClut(tex, texclut, texa);
            }
        }

        private void LoadClut(in GSState.TextureState tex, ulong texclut, ulong texa)
        {
            // 4-bit indexed textures use a 16-entry palette; 8-bit use 256 entries.
            bool i4 = tex.PSM == GSPsm.PSMT4 || tex.PSM == GSPsm.PSMT4HL || tex.PSM == GSPsm.PSMT4HH;
            uint count = i4 ? 16u : 256u;
            int width = i4 ? 8 : 16;
            // CSA banks the 16-entry load within the 256-entry buffer. The bank's data
            // lives at a DIFFERENT physical row in the CLUT image in VRAM (bank N is
            // rows [2N, 2N+1] of the same continuous 8-wide image), so csaBase must
            // shift which physical entry gets read, not just which cache slot the
            // result is stored at. (Previously only the cache slot was shifted, so
            // sampling always read bank 0's real VRAM data regardless of CSA, then
            // just filed it under a different -- otherwise-unused -- cache slot.)
            // For 8-bit, CSA must be 0.
            bool clut16 = tex.CPSM == GSPsm.PSMCT16 || tex.CPSM == GSPsm.PSMCT16S;
            uint csaMask = clut16 ? 0x1Fu : 0x0Fu;
            uint csaBase = i4 ? (tex.CSA & csaMask) * 16u : 0u;

            for (uint entry = 0; entry < count; entry++)
                clut[(csaBase + entry) & 0x1FFu] = ReadClutEntry(tex.CBP, tex.CPSM, tex.CSM, texclut, width, texa, csaBase + entry);
            clutLoaded = true;
        }

        // Read a single expanded palette entry straight from local memory.
        private uint ReadClutEntry(uint cbp, uint cpsm, uint csm, ulong texclut, int csm1Width, ulong texa, uint entry)
        {
            int x, y;
            if (csm == 0)
            {
                // CSM1: palette laid out as a swizzled image of the CLUT format, read in
                // raster order (width = 8 for 16-entry, 16 for 256-entry). PixelAddress
                // applies the format's block/column swizzle.
                int w = csm1Width <= 0 ? 16 : csm1Width;
                x = (int)(entry % (uint)w);
                y = (int)(entry / (uint)w);
            }
            else
            {
                // CSM2: palette is a linear strip positioned by TEXCLUT.
                //   CBW (bits 0-5)  : buffer width / 64
                //   COU (bits 6-11) : x offset / 16
                //   COV (bits 12-21): y offset
                uint cbw = (uint)(texclut & 0x3FUL) * 64u;
                int cou = (int)((texclut >> 6) & 0x3FUL) * 16;
                int cov = (int)((texclut >> 12) & 0x3FFUL);
                int width = cbw == 0 ? 256 : (int)cbw;
                x = cou + (int)(entry % (uint)width);
                y = cov + (int)(entry / (uint)width);
            }

            if (cpsm == GSPsm.PSMCT16 || cpsm == GSPsm.PSMCT16S)
            {
                ushort p = Read16Unit(PixelAddress16(x, y, cbp, 1, cpsm == GSPsm.PSMCT16S));
                return Expand16(p, texa);
            }
            return Read32Unit(PixelAddress32(x, y, cbp, 1));
        }

        // Index the cached palette. CSA banks 4-bit lookups by 16 entries; 8-bit uses
        // the index directly (CSA must be 0 for 256-entry palettes).

        public void CopyClutEntries(uint[] dst)
        {
            if (dst == null)
                return;
            int n = Math.Min(dst.Length, clut.Length);
            Array.Copy(clut, 0, dst, 0, n);
            for (int i = n; i < dst.Length; i++)
                dst[i] = 0;
        }

        private uint ClutLookup(in GSState.TextureState tex, uint index)
        {
            bool indexed4 = tex.PSM == GSPsm.PSMT4 || tex.PSM == GSPsm.PSMT4HL || tex.PSM == GSPsm.PSMT4HH;
            bool clut16 = tex.CPSM == GSPsm.PSMCT16 || tex.CPSM == GSPsm.PSMCT16S;
            uint csaMask = clut16 ? 0x1Fu : 0x0Fu;
            uint entry;
            if (indexed4)
            {
                entry = (tex.CSA & csaMask) * 16u + index;
            }
            else
            {
                // CSM1 8-bit palettes swap index bits 3 and 4 in the internal
                // CLUT addressing order.
                entry = tex.CSM == 0
                    ? (index & 0xE7u) | ((index & 0x08u) << 1) | ((index & 0x10u) >> 1)
                    : index;
            }
            return clut[entry & (clut16 ? 0x1FFu : 0xFFu)];
        }

        private static uint ByteBaseToBlock(uint baseBytes) => (baseBytes >> 8) & 0x3FFFu;
        private static uint WidthPixelsToGsWidth(uint widthPixels) => widthPixels == 0 ? 0u : Math.Max(1u, widthPixels >> 6);

        public static uint TransferBlockBase(uint baseBytes) => ByteBaseToBlock(baseBytes);
        public static uint TransferGsWidth(uint widthPixels) => WidthPixelsToGsWidth(widthPixels);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PixelAddress32(int x, int y, uint bp, uint bw, bool depth = false)
            => PixelAddress(x, y, bp, bw, 64, 32, Block32, Column32, 4, 8, 8, 8, 64, depth ? 0x18u : 0u);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PixelAddress16(int x, int y, uint bp, uint bw, bool interleaved, bool depth = false)
            => interleaved
                ? PixelAddress(x, y, bp, bw, 64, 64, Block16S, Column16, 8, 4, 8, 16, 128, depth ? 0x18u : 0u)
                : PixelAddress(x, y, bp, bw, 64, 64, Block16, Column16, 8, 4, 8, 16, 128, depth ? 0x18u : 0u);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PixelAddress8(int x, int y, uint bp, uint bw)
            => PixelAddress(x, y, bp, bw, 128, 64, Block8, Column8, 4, 8, 16, 16, 256, 0);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PixelAddress4(int x, int y, uint bp, uint bw)
            => PixelAddress(x, y, bp, bw, 128, 128, Block4, Column4, 8, 4, 16, 32, 512, 0);

        private static uint PixelAddress(int x, int y, uint bp, uint bw, int pageW, int pageH, byte[,] blockTable, ushort[,] columnTable, int blocksH, int blocksW, int columnH, int columnW, int bpUnits, uint blockXor)
        {
            if (bw == 0)
                bw = 1;

            int pageX = Math.Max(0, x) / pageW;
            int pageY = Math.Max(0, y) / pageH;
            int sx = Math.Max(0, x) % pageW;
            int sy = Math.Max(0, y) % pageH;
            int bwPages = Math.Max(1, (int)(bw >> ((pageW == 128) ? 1 : 0)));
            uint pageBase = (uint)((pageY * bwPages + pageX) * pageW * pageH);
            uint block = blockTable[(sy / columnH) % blocksH, (sx / columnW) % blocksW] ^ blockXor;
            uint column = columnTable[sy % columnH, sx % columnW];
            return (bp * (uint)bpUnits) + pageBase + (block * (uint)(columnH * columnW)) + column;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint Read32Unit(uint addr) => RAM.GS_LOCAL[(int)(addr & VramMaskWords)];
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static ushort Read16Unit(uint addr) => (ushort)((RAM.GS_LOCAL[(int)((addr >> 1) & VramMaskWords)] >> (int)((addr & 1u) << 4)) & 0xFFFFu);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static byte Read8Unit(uint addr) => (byte)((RAM.GS_LOCAL[(int)((addr >> 2) & VramMaskWords)] >> (int)((addr & 3u) << 3)) & 0xFFu);
        private static byte Read4Unit(uint addr)
        {
            byte b = Read8Unit(addr >> 1);
            return (byte)((b >> (int)((addr & 1u) << 2)) & 0x0Fu);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void Write32Unit(uint addr, uint value) => RAM.GS_LOCAL[(int)(addr & VramMaskWords)] = value;
        private static void Write16Unit(uint addr, ushort value)
        {
            uint wi = (addr >> 1) & VramMaskWords;
            int sh = (int)((addr & 1u) << 4);
            RAM.GS_LOCAL[(int)wi] = (RAM.GS_LOCAL[(int)wi] & ~(0xFFFFu << sh)) | ((uint)value << sh);
        }

        private static void Write8Unit(uint addr, byte value)
        {
            uint wi = (addr >> 2) & VramMaskWords;
            int sh = (int)((addr & 3u) << 3);
            RAM.GS_LOCAL[(int)wi] = (RAM.GS_LOCAL[(int)wi] & ~(0xFFu << sh)) | ((uint)value << sh);
        }

        private static void Write4Unit(uint addr, byte value)
        {
            uint byteAddr = addr >> 1;
            int sh = (int)((addr & 1u) << 2);
            byte old = Read8Unit(byteAddr);
            Write8Unit(byteAddr, (byte)((old & ~(0x0Fu << sh)) | ((value & 0x0Fu) << sh)));
        }

        private static uint Expand24(uint c, ulong texa)
        {
            uint ta0 = (uint)(texa & 0xFFUL);
            bool aem = ((texa >> 15) & 1UL) != 0;
            uint a = (!aem || (c & 0x00FFFFFFu) != 0) ? ta0 : 0u;
            return (c & 0x00FFFFFFu) | (a << 24);
        }

        private static uint Expand16(ushort c, ulong texa)
        {
            uint ta0 = (uint)(texa & 0xFFUL);
            uint ta1 = (uint)((texa >> 32) & 0xFFUL);
            bool aem = ((texa >> 15) & 1UL) != 0;
            uint a = (c & 0x8000) != 0 ? ta1 : (!aem || c != 0) ? ta0 : 0u;
            uint r = (uint)(c & 0x001Fu) << 3;
            uint g = (uint)((c >> 5) & 0x001Fu) << 11;
            uint b = (uint)((c >> 10) & 0x001Fu) << 19;
            return r | g | b | (a << 24);
        }

        private static readonly byte[,] Block32 = new byte[,]
        {
            { 0, 1, 4, 5, 16, 17, 20, 21 },
            { 2, 3, 6, 7, 18, 19, 22, 23 },
            { 8, 9, 12, 13, 24, 25, 28, 29 },
            { 10, 11, 14, 15, 26, 27, 30, 31 }
        };

        private static readonly byte[,] Block16 = new byte[,]
        {
            { 0, 2, 8, 10 }, { 1, 3, 9, 11 }, { 4, 6, 12, 14 }, { 5, 7, 13, 15 },
            { 16, 18, 24, 26 }, { 17, 19, 25, 27 }, { 20, 22, 28, 30 }, { 21, 23, 29, 31 }
        };

        private static readonly byte[,] Block16S = new byte[,]
        {
            { 0, 2, 16, 18 }, { 1, 3, 17, 19 }, { 8, 10, 24, 26 }, { 9, 11, 25, 27 },
            { 4, 6, 20, 22 }, { 5, 7, 21, 23 }, { 12, 14, 28, 30 }, { 13, 15, 29, 31 }
        };

        // GLSL constant tables for the in-page CT16 <-> CT32 permutation (one 8 KiB page:
        // CT32 64x32, CT16/CT16S 64x64). B32[by*8+bx], C32[cy*8+cx] give a CT32 pixel's
        // word; B16/B16S[by*4+bx], C16[cy*16+cx] a CT16 pixel's halfword; the IB*/IC*
        // inverses give block/column positions as x | y << 8.
        internal static string ViewConvertGlslTables()
        {
            var sb = new System.Text.StringBuilder(8192);
            void Arr(string name, int n, Func<int, int> f)
            {
                sb.Append("const uint ").Append(name).Append('[').Append(n).Append("] = uint[](");
                for (int i = 0; i < n; i++)
                    sb.Append(i == 0 ? "" : ",").Append(f(i)).Append('u');
                sb.Append(");\n");
            }
            Arr("B32", 32, i => Block32[i / 8, i % 8]);
            Arr("C32", 64, i => Column32[i / 8, i % 8]);
            Arr("B16", 32, i => Block16[i / 4, i % 4]);
            Arr("B16S", 32, i => Block16S[i / 4, i % 4]);
            Arr("C16", 128, i => Column16[i / 16, i % 16]);
            int[] ib32 = new int[32], ic32 = new int[64], ib16 = new int[32], ib16s = new int[32], ic16 = new int[128];
            for (int y = 0; y < 4; y++) for (int x = 0; x < 8; x++) ib32[Block32[y, x]] = x | (y << 8);
            for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) ic32[Column32[y, x]] = x | (y << 8);
            for (int y = 0; y < 8; y++) for (int x = 0; x < 4; x++) { ib16[Block16[y, x]] = x | (y << 8); ib16s[Block16S[y, x]] = x | (y << 8); }
            for (int y = 0; y < 8; y++) for (int x = 0; x < 16; x++) ic16[Column16[y, x]] = x | (y << 8);
            Arr("IB32", 32, i => ib32[i]);
            Arr("IC32", 64, i => ic32[i]);
            Arr("IB16", 32, i => ib16[i]);
            Arr("IB16S", 32, i => ib16s[i]);
            Arr("IC16", 128, i => ic16[i]);
            return sb.ToString();
        }

        private static readonly byte[,] Block8 = Block32;
        private static readonly byte[,] Block4 = Block16;

        private static readonly ushort[,] Column32 = new ushort[,]
        {
            {0,1,4,5,8,9,12,13}, {2,3,6,7,10,11,14,15}, {16,17,20,21,24,25,28,29}, {18,19,22,23,26,27,30,31},
            {32,33,36,37,40,41,44,45}, {34,35,38,39,42,43,46,47}, {48,49,52,53,56,57,60,61}, {50,51,54,55,58,59,62,63}
        };

        private static readonly ushort[,] Column16 = new ushort[,]
        {
            {0,2,8,10,16,18,24,26,1,3,9,11,17,19,25,27}, {4,6,12,14,20,22,28,30,5,7,13,15,21,23,29,31},
            {32,34,40,42,48,50,56,58,33,35,41,43,49,51,57,59}, {36,38,44,46,52,54,60,62,37,39,45,47,53,55,61,63},
            {64,66,72,74,80,82,88,90,65,67,73,75,81,83,89,91}, {68,70,76,78,84,86,92,94,69,71,77,79,85,87,93,95},
            {96,98,104,106,112,114,120,122,97,99,105,107,113,115,121,123}, {100,102,108,110,116,118,124,126,101,103,109,111,117,119,125,127}
        };

        private static readonly ushort[,] Column8 = new ushort[,]
        {
            {0,4,16,20,32,36,48,52,2,6,18,22,34,38,50,54}, {8,12,24,28,40,44,56,60,10,14,26,30,42,46,58,62},
            {33,37,49,53,1,5,17,21,35,39,51,55,3,7,19,23}, {41,45,57,61,9,13,25,29,43,47,59,63,11,15,27,31},
            {96,100,112,116,64,68,80,84,98,102,114,118,66,70,82,86}, {104,108,120,124,72,76,88,92,106,110,122,126,74,78,90,94},
            {65,69,81,85,97,101,113,117,67,71,83,87,99,103,115,119}, {73,77,89,93,105,109,121,125,75,79,91,95,107,111,123,127},
            {128,132,144,148,160,164,176,180,130,134,146,150,162,166,178,182}, {136,140,152,156,168,172,184,188,138,142,154,158,170,174,186,190},
            {161,165,177,181,129,133,145,149,163,167,179,183,131,135,147,151}, {169,173,185,189,137,141,153,157,171,175,187,191,139,143,155,159},
            {224,228,240,244,192,196,208,212,226,230,242,246,194,198,210,214}, {232,236,248,252,200,204,216,220,234,238,250,254,202,206,218,222},
            {193,197,209,213,225,229,241,245,195,199,211,215,227,231,243,247}, {201,205,217,221,233,237,249,253,203,207,219,223,235,239,251,255}
        };

        private static readonly ushort[,] Column4 = new ushort[,]
        {
            {0,8,32,40,64,72,96,104,2,10,34,42,66,74,98,106,4,12,36,44,68,76,100,108,6,14,38,46,70,78,102,110},
            {16,24,48,56,80,88,112,120,18,26,50,58,82,90,114,122,20,28,52,60,84,92,116,124,22,30,54,62,86,94,118,126},
            {65,73,97,105,1,9,33,41,67,75,99,107,3,11,35,43,69,77,101,109,5,13,37,45,71,79,103,111,7,15,39,47},
            {81,89,113,121,17,25,49,57,83,91,115,123,19,27,51,59,85,93,117,125,21,29,53,61,87,95,119,127,23,31,55,63},
            {192,200,224,232,128,136,160,168,194,202,226,234,130,138,162,170,196,204,228,236,132,140,164,172,198,206,230,238,134,142,166,174},
            {208,216,240,248,144,152,176,184,210,218,242,250,146,154,178,186,212,220,244,252,148,156,180,188,214,222,246,254,150,158,182,190},
            {129,137,161,169,193,201,225,233,131,139,163,171,195,203,227,235,133,141,165,173,197,205,229,237,135,143,167,175,199,207,231,239},
            {145,153,177,185,209,217,241,249,147,155,179,187,211,219,243,251,149,157,181,189,213,221,245,253,151,159,183,191,215,223,247,255},
            {256,264,288,296,320,328,352,360,258,266,290,298,322,330,354,362,260,268,292,300,324,332,356,364,262,270,294,302,326,334,358,366},
            {272,280,304,312,336,344,368,376,274,282,306,314,338,346,370,378,276,284,308,316,340,348,372,380,278,286,310,318,342,350,374,382},
            {321,329,353,361,257,265,289,297,323,331,355,363,259,267,291,299,325,333,357,365,261,269,293,301,327,335,359,367,263,271,295,303},
            {337,345,369,377,273,281,305,313,339,347,371,379,275,283,307,315,341,349,373,381,277,285,309,317,343,351,375,383,279,287,311,319},
            {448,456,480,488,384,392,416,424,450,458,482,490,386,394,418,426,452,460,484,492,388,396,420,428,454,462,486,494,390,398,422,430},
            {464,472,496,504,400,408,432,440,466,474,498,506,402,410,434,442,468,476,500,508,404,412,436,444,470,478,502,510,406,414,438,446},
            {385,393,417,425,449,457,481,489,387,395,419,427,451,459,483,491,389,397,421,429,453,461,485,493,391,399,423,431,455,463,487,495},
            {401,409,433,441,465,473,497,505,403,411,435,443,467,475,499,507,405,413,437,445,469,477,501,509,407,415,439,447,471,479,503,511}
        };

        public uint Read32(uint byteAddr)
        {
            return RAM.GS_LOCAL[(int)(((byteAddr & VramMaskBytes) >> 2) & VramMaskWords)];
        }

        public ushort Read16(uint byteAddr)
        {
            uint word = Read32(byteAddr);
            int sh = (int)((byteAddr & 2u) << 3);
            return (ushort)((word >> sh) & 0xFFFFu);
        }

        public byte Read8(uint byteAddr)
        {
            uint word = Read32(byteAddr);
            int sh = (int)((byteAddr & 3u) << 3);
            return (byte)((word >> sh) & 0xFFu);
        }

        public void Write32(uint byteAddr, uint value)
        {
            uint wi = ((byteAddr & VramMaskBytes) >> 2) & VramMaskWords;
            RAM.GS_LOCAL[(int)wi] = value;
            InvalidateWord(wi);
        }

        public void Write16(uint byteAddr, ushort value)
        {
            uint wi = ((byteAddr & VramMaskBytes) >> 2) & VramMaskWords;
            int sh = (int)((byteAddr & 2u) << 3);
            RAM.GS_LOCAL[(int)wi] = (RAM.GS_LOCAL[(int)wi] & ~(0xFFFFu << sh)) | ((uint)value << sh);
            InvalidateWord(wi);
        }

        public void Write8(uint byteAddr, byte value)
        {
            uint wi = ((byteAddr & VramMaskBytes) >> 2) & VramMaskWords;
            int sh = (int)((byteAddr & 3u) << 3);
            RAM.GS_LOCAL[(int)wi] = (RAM.GS_LOCAL[(int)wi] & ~(0xFFu << sh)) | ((uint)value << sh);
            InvalidateWord(wi);
        }

        public static ushort Pack16(uint native)
        {
            uint r = native & 0xFFu;
            uint g = (native >> 8) & 0xFFu;
            uint b = (native >> 16) & 0xFFu;
            uint a = (native >> 24) & 0xFFu;
            return (ushort)((r >> 3) | ((g >> 3) << 5) | ((b >> 3) << 10) | (a != 0 ? 0x8000u : 0u));
        }


        public static uint ToArgb(uint native)
        {
            uint r = native & 0xFFu;
            uint g = (native >> 8) & 0xFFu;
            uint b = (native >> 16) & 0xFFu;
            uint a = (native >> 24) & 0xFFu;
            if (a == 0) a = 0xFF;
            else if (a < 0xFF) a = (a << 1) > 0xFF ? 0xFF : (a << 1); // GS alpha is commonly 0..0x80
            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        public static uint ToDisplayArgb(uint native)
        {
            uint r = native & 0xFFu;
            uint g = (native >> 8) & 0xFFu;
            uint b = (native >> 16) & 0xFFu;
            return 0xFF000000u | (r << 16) | (g << 8) | b;
        }

        public static uint FromArgb(uint argb)
        {
            uint a = (argb >> 24) & 0xFFu;
            uint r = (argb >> 16) & 0xFFu;
            uint g = (argb >> 8) & 0xFFu;
            uint b = argb & 0xFFu;
            return r | (g << 8) | (b << 16) | (a << 24);
        }

        private static uint Mask32To16(uint mask)
        {
            uint r = mask & 0xFFu;
            uint g = (mask >> 8) & 0xFFu;
            uint b = (mask >> 16) & 0xFFu;
            uint a = (mask >> 24) & 0xFFu;
            uint m = 0;
            if (r != 0) m |= 0x001Fu;
            if (g != 0) m |= 0x03E0u;
            if (b != 0) m |= 0x7C00u;
            if (a != 0) m |= 0x8000u;
            return m;
        }
    }
}
