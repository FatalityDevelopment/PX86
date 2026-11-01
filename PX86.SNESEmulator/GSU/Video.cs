using System;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        // PLOT writes native SNES bitplanes to cartridge RAM, not to Vulkan VRAM.
        // The S-CPU transfers these bitplanes to the PPU using its regular DMA.
        private byte ResolveColor(byte value)
        {
            if ((plotOptions & 4) != 0)
                return (byte)((color & 0xF0) | (value >> 4));
            if ((plotOptions & 8) != 0)
                return (byte)((color & 0xF0) | (value & 15));
            return value;
        }

        internal void FlushPixelCache()
        {
            FlushPixelRun(pixel1Offset, pixel1Mask, pixel1);
            FlushPixelRun(pixel0Offset, pixel0Mask, pixel0);
            pixel1Offset = -1;
            pixel0Offset = -1;
            pixel1Mask = 0;
            pixel0Mask = 0;
        }

        private void FlushPixelRun(int offset, byte mask, byte[] pixels)
        {
            if (offset < 0 || mask == 0)
                return;

            SyncRAM();
            int x = (offset & 31) << 3;
            int y = offset >> 5;
            int address = TileAddress(x, y);
            int bpp = (screenMode & 3) == 0 ? 2 : (screenMode & 3) == 3 ? 8 : 4;

            for (int plane = 0; plane < bpp; plane++)
            {
                int position = address + ((plane >> 1) << 4) + (plane & 1);
                int bits = 0;
                for (int i = 0; i < 8; i++)
                {
                    if ((pixels[i] & (1 << plane)) != 0)
                        bits |= 1 << i;
                }
                if (mask != 0xFF)
                {
                    Step(clockSelect != 0 ? 5 : 6);
                    bus.Read_GSU(this, 0x700000u | (uint)position, PIXEL, 8);
                    bits = (bits & mask) | (GPr[PIXEL].u16 & ~mask);
                }
                GPr[PIXEL].u16 = (ushort)bits;
                bus.Write_GSU(this, 0x700000u | (uint)position, PIXEL, 8);
                Step(clockSelect != 0 ? 5 : 6);
            }
        }

        private void MovePixelRun()
        {
            FlushPixelRun(pixel1Offset, pixel1Mask, pixel1);
            (pixel0, pixel1) = (pixel1, pixel0);
            pixel1Offset = pixel0Offset;
            pixel1Mask = pixel0Mask;
            pixel0Offset = -1;
            pixel0Mask = 0;
        }

        private int TileAddress(int x, int y)
        {
            int heightMode = (plotOptions & 16) != 0 ? 3 : (((screenMode >> 5) & 1) << 1) | ((screenMode >> 2) & 1);
            int tile = heightMode switch
            {
                0 => ((x & 0xF8) << 1) + ((y & 0xF8) >> 3),
                1 => ((x & 0xF8) << 1) + ((x & 0xF8) >> 1) + ((y & 0xF8) >> 3),
                2 => ((x & 0xF8) * 3) + ((y & 0xF8) >> 3),
                _ => ((y & 0x80) << 2) + ((x & 0x80) << 1) + ((y & 0x78) << 1) + ((x & 0x78) >> 3)
            };
            int bpp = (screenMode & 3) == 0 ? 2 : (screenMode & 3) == 3 ? 8 : 4;
            return (screenBase << 10) + tile * (bpp << 3) + ((y & 7) << 1);
        }

        private void PlotPixel()
        {
            int x = GPr[1].u16 & 255;
            int y = GPr[2].u16 & 255;
            int bpp = (screenMode & 3) == 0 ? 2 : (screenMode & 3) == 3 ? 8 : 4;
            int value = color;

            if ((plotOptions & 1) == 0)
            {
                bool transparent = (screenMode & 3) == 3
                    ? ((plotOptions & 8) != 0 ? (value & 15) == 0 : value == 0)
                    : (value & 15) == 0;
                if (transparent)
                    return;
            }
            if ((plotOptions & 2) != 0 && bpp != 8)
            {
                if (((x ^ y) & 1) != 0)
                    value >>= 4;
                value &= 15;
            }

            int offset = (y << 5) | (x >> 3);
            if (pixel0Offset != offset)
            {
                MovePixelRun();
                pixel0Offset = offset;
                Array.Clear(pixel0);
            }

            int bit = 7 ^ (x & 7);
            pixel0[bit] = (byte)value;
            pixel0Mask |= (byte)(1 << bit);
            if (pixel0Mask == 0xFF)
                MovePixelRun();
        }

        private int ReadPixel()
        {
            FlushPixelCache();
            int x = GPr[1].u16 & 255;
            int y = GPr[2].u16 & 255;
            int bpp = (screenMode & 3) == 0 ? 2 : (screenMode & 3) == 3 ? 8 : 4;

            int address = TileAddress(x, y);
            int bit = 0x80 >> (x & 7);
            int result = 0;
            for (int plane = 0; plane < bpp; plane++)
            {
                int position = address + ((plane >> 1) << 4) + (plane & 1);
                bus.Read_GSU(this, 0x700000u | (uint)position, PIXEL, 8);
                if ((GPr[PIXEL].u16 & bit) != 0)
                    result |= 1 << plane;
                Step(clockSelect != 0 ? 5 : 6);
            }
            return result;
        }
    }
}
