using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        public const int ScreenWidth = 256;
        public const int ScreenHeight = 239;
        public readonly byte[] Frame = new byte[ScreenWidth * ScreenHeight * 4];
        private readonly byte[] pixelPriority = new byte[ScreenWidth * ScreenHeight];
        private static readonly int[] smallWidths = { 8, 8, 8, 16, 16, 32, 16, 16 };
        private static readonly int[] smallHeights = { 8, 8, 8, 16, 16, 32, 32, 32 };
        private static readonly int[] largeWidths = { 16, 32, 64, 32, 64, 64, 32, 32 };
        private static readonly int[] largeHeights = { 16, 32, 64, 32, 64, 64, 64, 32 };

        // This is a frame-based Mode 0/1 PPU implementation. Mid-scanline
        // effects, Mode 2-7, windows and color math need their own hardware paths.
        public int RenderFrame()
        {
            int lines = Overscan ? 239 : 224;
            ushort backdrop = (ushort)(RAM.CGRAM[0] | (RAM.CGRAM[1] << 8));
            byte mainScreen = Registers[0x2C];

            for (int y = 0; y < ScreenHeight; y++)
            {
                for (int x = 0; x < ScreenWidth; x++)
                {
                    int pixel = y * ScreenWidth + x;
                    pixelPriority[pixel] = 0;
                    SetColor(pixel, y >= lines || ForcedBlank ? (ushort)0 : backdrop);
                }
            }

            if (ForcedBlank || Brightness == 0)
                return 0;

            if (BGMode != 0 && BGMode != 1)
                return -2;

            int layers = BGMode == 0 ? 4 : 3;
            for (int layer = layers - 1; layer >= 0; layer--)
            {
                if ((mainScreen & (1 << layer)) == 0)
                    continue;

                RenderBackground(layer, lines);
            }

            if ((mainScreen & 0x10) != 0)
                RenderSprites(lines);

            return 0;
        }

        private void RenderBackground(int layer, int lines)
        {
            int depth = BGMode == 0 || layer == 2 ? 2 : 4;
            int bytesPerTile = depth * 8;
            int screen = Registers[7 + layer];
            int mapBase = (screen & 0xFC) << 9;
            int mapWidth = (screen & 1) != 0 ? 64 : 32;
            int mapHeight = (screen & 2) != 0 ? 64 : 32;
            int name = Registers[0x0B + (layer >> 1)];
            int chrBase = ((name >> ((layer & 1) << 2)) & 15) << 13;
            int tileSize = (Registers[5] & (0x10 << layer)) != 0 ? 16 : 8;
            int scrollX = BGScrollX[layer];
            int scrollY = BGScrollY[layer];
            int paletteOffset = BGMode == 0 ? layer * 32 : 0;

            for (int y = 0; y < lines; y++)
            {
                int yScrolled = (y + scrollY) & (mapHeight * tileSize - 1);
                int tileY = yScrolled / tileSize;

                for (int x = 0; x < ScreenWidth; x++)
                {
                    int xScrolled = (x + scrollX) & (mapWidth * tileSize - 1);
                    int tileX = xScrolled / tileSize;
                    int screenBlock = (tileX >> 5) + ((tileY >> 5) << ((screen & 1) != 0 ? 1 : 0));
                    int mapX = tileX & 31;
                    int mapY = tileY & 31;
                    int mapAddress = (mapBase + screenBlock * 0x800 + (mapY * 32 + mapX) * 2) & 0xFFFF;
                    int entry = RAM.VRAM[mapAddress] | (RAM.VRAM[(mapAddress + 1) & 0xFFFF] << 8);
                    int priority = BackgroundPriority(layer, (entry & 0x2000) != 0);
                    int pixel = y * ScreenWidth + x;

                    if (priority < pixelPriority[pixel])
                        continue;

                    int inX = xScrolled % tileSize;
                    int inY = yScrolled % tileSize;

                    if ((entry & 0x4000) != 0)
                        inX = tileSize - 1 - inX;

                    if ((entry & 0x8000) != 0)
                        inY = tileSize - 1 - inY;

                    int tile = (entry & 0x03FF) + (inX >> 3) + ((inY >> 3) << 4);
                    int color = DecodeTile(chrBase + tile * bytesPerTile, inX & 7, inY & 7, depth);

                    if (color == 0)
                        continue;

                    int palette = ((entry >> 10) & 7) * (1 << depth) + paletteOffset + color;
                    int colorAddress = (palette & 255) << 1;
                    ushort rgb = (ushort)(RAM.CGRAM[colorAddress] | (RAM.CGRAM[colorAddress + 1] << 8));
                    SetColor(pixel, rgb);
                    pixelPriority[pixel] = (byte)priority;
                }
            }
        }

        private int BackgroundPriority(int layer, bool high)
        {
            if (BGMode == 1)
            {
                switch (layer)
                {
                    case 0: return high ? 10 : 6;
                    case 1: return high ? 8 : 4;
                    default: return high ? ((Registers[5] & 8) != 0 ? 13 : 5) : 2;
                }
            }

            switch (layer)
            {
                case 0: return high ? 10 : 6;
                case 1: return high ? 9 : 5;
                case 2: return high ? 7 : 3;
                default: return high ? 4 : 1;
            }
        }

        private void RenderSprites(int lines)
        {
            int sizeMode = (Registers[1] >> 5) & 7;
            int baseAddress = (Registers[1] & 7) << 14;
            int gapAddress = (((Registers[1] >> 3) & 3) + 1) << 13;

            // Later OAM entries have lower priority at identical screen priority.
            for (int sprite = 127; sprite >= 0; sprite--)
            {
                int index = sprite << 2;
                byte flags = RAM.OAM[index + 3];
                int high = (RAM.OAM[0x200 + (sprite >> 2)] >> ((sprite & 3) << 1)) & 3;
                int xPosition = RAM.OAM[index] | ((high & 1) << 8);
                int yPosition = RAM.OAM[index + 1];
                bool large = (high & 2) != 0;
                int width = large ? largeWidths[sizeMode] : smallWidths[sizeMode];
                int height = large ? largeHeights[sizeMode] : smallHeights[sizeMode];
                int priority = 3 + ((flags >> 4) & 3) * 3;

                if (xPosition >= 256)
                    xPosition -= 512;

                if (xPosition + width <= 0 || xPosition >= ScreenWidth)
                    continue;

                for (int y = 0; y < lines; y++)
                {
                    int localY = (y - yPosition) & 255;
                    if (localY >= height)
                        continue;

                    if ((flags & 0x80) != 0)
                        localY = height - 1 - localY;

                    for (int localX = 0; localX < width; localX++)
                    {
                        int x = xPosition + localX;
                        if (x < 0 || x >= ScreenWidth)
                            continue;

                        int pixel = y * ScreenWidth + x;
                        if (priority < pixelPriority[pixel])
                            continue;

                        int tileX = (flags & 0x40) != 0 ? width - 1 - localX : localX;
                        int tile = RAM.OAM[index + 2];
                        tile = (tile & 0xF0) + (((tile & 15) + (tileX >> 3)) & 15) + ((localY >> 3) << 4);
                        int chrAddress = baseAddress + ((flags & 1) != 0 ? gapAddress : 0) + tile * 32;
                        int color = DecodeTile(chrAddress, tileX & 7, localY & 7, 4);

                        if (color == 0)
                            continue;

                        int palette = 128 + (((flags >> 1) & 7) << 4) + color;
                        int colorAddress = palette << 1;
                        ushort rgb = (ushort)(RAM.CGRAM[colorAddress] | (RAM.CGRAM[colorAddress + 1] << 8));
                        SetColor(pixel, rgb);
                        pixelPriority[pixel] = (byte)priority;
                    }
                }
            }
        }

        private static int DecodeTile(int address, int x, int y, int depth)
        {
            int shift = 7 - x;
            int color = 0;

            for (int plane = 0; plane < depth; plane += 2)
            {
                int row = (address + (plane << 3) + y * 2) & 0xFFFF;
                color |= ((RAM.VRAM[row] >> shift) & 1) << plane;
                color |= ((RAM.VRAM[(row + 1) & 0xFFFF] >> shift) & 1) << (plane + 1);
            }

            return color;
        }

        private void SetColor(int pixel, ushort color)
        {
            int offset = pixel * 4;
            int brightness = Brightness;
            Frame[offset] = (byte)(((color >> 10) & 31) * brightness * 255 / 465);
            Frame[offset + 1] = (byte)(((color >> 5) & 31) * brightness * 255 / 465);
            Frame[offset + 2] = (byte)((color & 31) * brightness * 255 / 465);
            Frame[offset + 3] = 255;
        }
    }
}
