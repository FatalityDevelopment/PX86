using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        private void WriteSpriteAttribute(int address, byte value)
        {
            bool h40 = (Registers[12] & 1) != 0;
            int table = (Registers[5] & (h40 ? 0x7E : 0x7F)) << 9;
            int offset = (address - table) & 0xFFFF;
            if (offset >= (h40 ? 80 : 64) * 8 || (offset & 4) != 0)
                return;
            int index = (offset >> 3) * 4 + (offset & 3);
            spriteAttributes[index] = value;
            WriteGPU(SpriteAttributeGPUBase + index, value);
        }

        private void EvaluateSprites(int scanline)
        {
            bool interlace = (Registers[12] & 6) == 6;
            int tileHeight = interlace ? 16 : 8;
            int tileMask = interlace ? 1023 : 2047;
            if (interlace)
                scanline = scanline * 2 + ((status >> 4) & 1);
            bool h40 = (Registers[12] & 1) != 0;
            int width = h40 ? 320 : 256;
            int table = (Registers[5] & (h40 ? 0x7E : 0x7F)) << 9;
            int limit = h40 ? 80 : 64;
            int count = 0;
            int pixels = 0;
            int link = 0;
            bool nonzeroX = false;
            ulong* occupied = stackalloc ulong[5];
            for (int i = 0; i < 5; i++)
                occupied[i] = 0;
            byte* vram = RAM.VRAM;
            fixed (byte* sat = spriteAttributes)
            {
                for (int i = 0; i < limit; i++)
                {
                    int entry = link * 4;
                    int y = (((sat[entry] << 8) | sat[entry + 1]) & (interlace ? 1023 : 511)) - (interlace ? 256 : 128);
                    int size = sat[entry + 2];
                    int sw = ((size >> 2) & 3) + 1;
                    int sh = (size & 3) + 1;
                    int dy = scanline - y;
                    if (dy >= 0 && dy < sh * tileHeight)
                    {
                        if (++count > (h40 ? 20 : 16))
                        {
                            status |= 0x40;
                            break;
                        }
                        int offset = table + link * 8;
                        int attr = (vram[(offset + 4) & 0xFFFF] << 8) | vram[(offset + 5) & 0xFFFF];
                        int rawX = ((vram[(offset + 6) & 0xFFFF] << 8) | vram[(offset + 7) & 0xFFFF]) & 511;
                        if (rawX == 0 && nonzeroX)
                            break;
                        nonzeroX |= rawX != 0;
                        int x = rawX - 128;
                        if ((attr & 0x1000) != 0)
                            dy = sh * tileHeight - 1 - dy;
                        int available = Math.Min(sw * 8, width - pixels);
                        for (int dx = 0; dx < available; dx++)
                        {
                            int screenX = x + dx;
                            if ((uint)screenX >= (uint)width)
                                continue;
                            int tx = (attr & 0x0800) != 0 ? sw * 8 - 1 - dx : dx;
                            int tile = ((attr & tileMask) + (tx >> 3) * sh + dy / tileHeight) & tileMask;
                            int pattern = tile * tileHeight * 4 + (dy & (tileHeight - 1)) * 4 + ((tx & 7) >> 1);
                            int color = (vram[pattern] >> ((1 - (tx & 1)) * 4)) & 15;
                            if (color == 0)
                                continue;
                            ulong mask = 1UL << (screenX & 63);
                            if ((occupied[screenX >> 6] & mask) != 0)
                                status |= 0x20;
                            occupied[screenX >> 6] |= mask;
                        }
                        pixels += sw * 8;
                        if (pixels >= width)
                            break;
                    }
                    link = sat[entry + 3] & 127;
                    if (link == 0 || link >= limit)
                        break;
                }
            }
        }
    }
}
