using PX86.NESEmulator.Memory;

namespace PX86.NESEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        public const int ScreenWidth = 256;
        public const int ScreenHeight = 240;
        public const int GPUBytes = 0x3200;
        public readonly record struct GPUCommand(uint Address, uint Value);
        private readonly Bus bus;
        private readonly uint[] gpuWords = new uint[GPUBytes / 4];
        private readonly bool[] dirty = new bool[GPUBytes / 4];
        private readonly int[] dirtyWords = new int[GPUBytes / 4];
        private int dirtyWordCount;
        private readonly bool[] dirtyNametable = new bool[0x1000];
        private readonly int[] dirtyNametableBytes = new int[0x1000];
        private int dirtyNametableCount;
        private readonly int[] nametableBases = new int[4];
        private bool gpuMemoryDirty;
        public const int CommandCapacity = 0x40000;
        private readonly GPUCommand[] commands = new GPUCommand[CommandCapacity];
        private int commandCount;
        private int scanline, dot;
        private bool oddFrame, latch, nmiLine;
        private bool a12High;
        private int a12LowDots;
        private int evaluationSprite, evaluationByte, evaluationCount;
        private readonly byte[] spritePatternBanks = new byte[8];
        private ushort v, t, lineV;
        private byte lineFineX;
        private int lineStart, lineOrigin;
        private byte fineX, buffered, openBus, control, mask, status, oamAddress;
        private byte scrollX, scrollY;
        private bool chrDirty;
        public ulong Frames;
        public bool NMI;
        public Action? FrameReady;
        public int Scanline => scanline;

        public PPU(Bus memory) { bus = memory; }

        public void Reset()
        {
            scanline = 261;
            dot = 0;
            oddFrame = latch = nmiLine = NMI = a12High = false;
            a12LowDots = 16;
            evaluationSprite = evaluationByte = evaluationCount = 0;
            Array.Clear(spritePatternBanks);
            v = t = lineV = 0;
            lineFineX = 0;
            lineStart = lineOrigin = 0;
            fineX = buffered = openBus = control = mask = status = oamAddress = scrollX = scrollY = 0;
            Frames = 0;
            chrDirty = true;
            Array.Clear(gpuWords);
            Array.Clear(dirty);
            dirtyWordCount = 0;
            Array.Clear(dirtyNametable);
            dirtyNametableCount = 0;
            Array.Fill(nametableBases, -1);
            gpuMemoryDirty = true;
            commandCount = 0;
            commands[commandCount++] = new GPUCommand(uint.MaxValue, 0);
        }

        public void InvalidateCHR() { chrDirty = true; }

        private void WriteGPU(int address, byte value)
        {
            int word = address >> 2;
            int shift = (address & 3) * 8;
            uint updated = (gpuWords[word] & ~(255u << shift)) | ((uint)value << shift);
            if (updated == gpuWords[word]) return;
            gpuWords[word] = updated;
            if (dirty[word]) return;
            dirty[word] = true;
            dirtyWords[dirtyWordCount++] = word;
        }

        private void RecordSpan(int endX)
        {
            if (scanline >= 240 || endX <= lineStart) return;
            if (chrDirty)
            {
                for (int i = 0; i < 0x2000; i++) WriteGPU(i, bus.cartridge.ReadCHR(i));
                chrDirty = false;
            }
            // Refresh a nametable only when the mapper changes its physical page.
            // Normal PPU writes update only their physical VRAM offsets below.
            for (int page = 0; page < 4; page++)
            {
                int physical = bus.cartridge.Nametable(0x2000 + page * 0x400);
                if (nametableBases[page] == physical) continue;
                nametableBases[page] = physical;
                for (int i = 0; i < 0x400; i++)
                    WriteGPU(0x2000 + page * 0x400 + i, bus.ram.VRAM[physical + i]);
            }
            for (int i = 0; i < dirtyNametableCount; i++)
            {
                int physical = dirtyNametableBytes[i];
                for (int page = 0; page < 4; page++)
                {
                    int offset = physical - nametableBases[page];
                    if ((uint)offset < 0x400)
                        WriteGPU(0x2000 + page * 0x400 + offset, bus.ram.VRAM[physical]);
                }
                dirtyNametable[physical] = false;
            }
            dirtyNametableCount = 0;
            if (gpuMemoryDirty)
            {
                for (int i = 0; i < 32; i++) WriteGPU(0x3000 + i, bus.ram.Palette[i]);
                for (int i = 0; i < 256; i++) WriteGPU(0x3020 + i, bus.ram.OAM[i]);
                gpuMemoryDirty = false;
            }
            WriteGPU(0x3120, control);
            WriteGPU(0x3121, mask);
            // The shader uses the same latched visible-scanline address as sprite-zero detection.
            WriteGPU(0x3122, (byte)lineV);
            WriteGPU(0x3123, (byte)(lineV >> 8));
            WriteGPU(0x3124, lineFineX);
            WriteGPU(0x3125, (byte)lineOrigin);
            Array.Sort(dirtyWords, 0, dirtyWordCount);
            for (int i = 0; i < dirtyWordCount; i++)
            {
                int word = dirtyWords[i];
                commands[commandCount++] = new GPUCommand((uint)(word * 4), gpuWords[word]);
                dirty[word] = false;
            }
            dirtyWordCount = 0;
            // Each marker draws just the pixels whose PPU state has been recorded.
            // Full lines remain a single compute dispatch when nothing changes.
            commands[commandCount++] = new GPUCommand(0x80000000u | (uint)lineStart, (uint)((endX << 16) | scanline));
            lineStart = endX;
        }

        // Complete pixels before a CPU/mapper write changes the current raster state.
        public void FlushRaster()
        {
            if (scanline < 240 && dot >= 1 && dot <= 256)
                RecordSpan(dot - 1);
        }

        public int TakeFrame(GPUCommand[] destination, int offset)
        {
            Array.Copy(commands, 0, destination, offset, commandCount);
            int next = offset + commandCount;
            commandCount = 0;
            return next;
        }

        private void UpdateNMI()
        {
            bool now = (control & 0x80) != 0 && (status & 0x80) != 0;
            if (now && !nmiLine) NMI = true;
            nmiLine = now;
        }

        public byte ReadRegister(int address)
        {
            switch (address & 7)
            {
                case 2:
                    byte result = (byte)((status & 0xE0) | (openBus & 0x1F));
                    status &= 0x7F;
                    latch = false;
                    UpdateNMI();
                    openBus = result;
                    return result;
                case 4:
                    return openBus = bus.ram.OAM[oamAddress];
                case 7:
                    int ppuAddress = v & 0x3FFF;
                    byte data = ReadVRAM(ppuAddress);
                    byte read = ppuAddress >= 0x3F00 ? data : buffered;
                    buffered = ReadVRAM(ppuAddress >= 0x3F00 ? ppuAddress - 0x1000 : ppuAddress);
                    v += (ushort)((control & 4) != 0 ? 32 : 1);
                    return openBus = read;
                default:
                    return openBus;
            }
        }

        public void WriteRegister(int address, byte value)
        {
            openBus = value;
            switch (address & 7)
            {
                case 0:
                    FlushRaster();
                    control = value;
                    t = (ushort)((t & 0xF3FF) | ((value & 3) << 10));
                    UpdateNMI();
                    break;
                case 1:
                    FlushRaster();
                    mask = value;
                    break;
                case 3:
                    oamAddress = value;
                    break;
                case 4:
                    FlushRaster();
                    bus.ram.OAM[oamAddress] = value;
                    WriteGPU(0x3020 + oamAddress, value);
                    oamAddress++;
                    break;
                case 5:
                    FlushRaster();
                    if (!latch)
                    {
                        fineX = (byte)(value & 7);
                        lineFineX = fineX;
                        scrollX = value;
                        t = (ushort)((t & 0xFFE0) | (value >> 3));
                    }
                    else
                    {
                        scrollY = value;
                        t = (ushort)((t & 0x8FFF) | ((value & 7) << 12));
                        t = (ushort)((t & 0xFC1F) | ((value & 0xF8) << 2));
                    }
                    latch = !latch;
                    break;
                case 6:
                    FlushRaster();
                    if (!latch) t = (ushort)((t & 0x00FF) | ((value & 0x3F) << 8));
                    else
                    {
                        t = (ushort)((t & 0xFF00) | value);
                        v = t;
                        if (scanline < 240 && dot >= 1 && dot <= 256)
                        {
                            lineV = v;
                            lineOrigin = lineStart;
                        }
                    }
                    latch = !latch;
                    break;
                case 7:
                    WriteVRAM(v & 0x3FFF, value);
                    v += (ushort)((control & 4) != 0 ? 32 : 1);
                    break;
            }
        }

        public byte ReadVRAM(int address)
        {
            address &= 0x3FFF;
            if (address < 0x2000) return bus.cartridge.ReadCHR(address);
            if (address < 0x3F00) return bus.ram.VRAM[bus.cartridge.Nametable(address < 0x3000 ? address : address - 0x1000)];
            int index = address & 0x1F;
            if ((index & 3) == 0) index &= 0x0F;
            return bus.ram.Palette[index];
        }

        public void WriteVRAM(int address, byte value)
        {
            FlushRaster();
            address &= 0x3FFF;
            if (address < 0x2000) bus.cartridge.WriteCHR(address, value);
            else if (address < 0x3F00)
            {
                int physical = bus.cartridge.Nametable(address < 0x3000 ? address : address - 0x1000);
                if (bus.ram.VRAM[physical] == value) return;
                bus.ram.VRAM[physical] = value;
                if (!dirtyNametable[physical])
                {
                    dirtyNametable[physical] = true;
                    dirtyNametableBytes[dirtyNametableCount++] = physical;
                }
            }
            else
            {
                int index = address & 0x1F;
                if ((index & 3) == 0) index &= 0x0F;
                value &= 0x3F;
                bus.ram.Palette[index] = value;
                WriteGPU(0x3000 + index, value);
            }
        }

        public void OAMDMA(byte value)
        {
            FlushRaster();
            bus.ram.OAM[oamAddress] = value;
            WriteGPU(0x3020 + oamAddress, value);
            oamAddress++;
        }

        // Approximate the optical luminance of the same 64-color palette used by
        // the Vulkan shader. Only pixels under the Zapper's sensor are evaluated.
        private static readonly byte[] ZapperLuma =
        [
            84, 30, 23, 23, 27, 28, 31, 38, 45, 50, 53, 52, 49, 0, 0, 0,
            150, 72, 63, 61, 62, 66, 75, 84, 95, 106, 106, 102, 96, 0, 0, 0,
            235, 145, 132, 126, 129, 134, 149, 165, 172, 182, 184, 176, 170, 84, 0, 0,
            255, 205, 197, 195, 196, 198, 204, 215, 222, 223, 223, 220, 219, 180, 0, 0
        ];

        private bool ZapperBrightPixel(int x, int y)
        {
            int bg = 0, bgPalette = 0;
            if ((mask & 8) != 0 && (x >= 8 || (mask & 2) != 0))
            {
                int px = (lineV & 31) * 8 + lineFineX + x - lineOrigin;
                int table = ((lineV >> 10) & 3) ^ ((px >> 8) & 1);
                int tx = (px >> 3) & 31;
                int ty = (lineV >> 5) & 31;
                int baseAddress = 0x2000 + table * 0x400;
                int tile = ReadVRAM(baseAddress + ty * 32 + tx);
                int attribute = ReadVRAM(baseAddress + 0x3C0 + (ty >> 2) * 8 + (tx >> 2));
                bgPalette = (attribute >> (((ty & 2) << 1) | (tx & 2))) & 3;
                int pattern = ((control & 0x10) != 0 ? 0x1000 : 0) + tile * 16 + ((lineV >> 12) & 7);
                int bit = 7 - (px & 7);
                bg = ((bus.cartridge.ReadCHR(pattern) >> bit) & 1) |
                    (((bus.cartridge.ReadCHR(pattern + 8) >> bit) & 1) << 1);
            }
            int color = ReadVRAM(0x3F00 + (bg == 0 ? 0 : bgPalette * 4 + bg));
            if ((mask & 0x10) != 0 && (x >= 8 || (mask & 4) != 0))
            {
                int height = (control & 0x20) != 0 ? 16 : 8;
                int selected = 0;
                for (int i = 0; i < 64; i++)
                {
                    int address = i * 4;
                    int top = bus.ram.OAM[address] + 1;
                    if (y < top || y >= top + height) continue;
                    if (selected++ >= 8) break;
                    int sx = bus.ram.OAM[address + 3];
                    if (x < sx || x >= sx + 8) continue;
                    int attr = bus.ram.OAM[address + 2];
                    int row = y - top, column = x - sx;
                    if ((attr & 0x80) != 0) row = height - 1 - row;
                    if ((attr & 0x40) != 0) column = 7 - column;
                    int tile = bus.ram.OAM[address + 1];
                    int pattern = height == 16
                        ? (tile & 1) * 0x1000 + (tile & 0xFE) * 16 + (row >= 8 ? 16 : 0) + (row & 7)
                        : ((control & 8) != 0 ? 0x1000 : 0) + tile * 16 + row;
                    int bit = 7 - column;
                    int pixel = ((bus.cartridge.ReadCHR(pattern) >> bit) & 1) |
                        (((bus.cartridge.ReadCHR(pattern + 8) >> bit) & 1) << 1);
                    if (pixel == 0) continue;
                    if ((attr & 0x20) == 0 || bg == 0)
                        color = ReadVRAM(0x3F10 + (attr & 3) * 4 + pixel);
                    break;
                }
            }
            if ((mask & 1) != 0) color &= 0x30;
            return ZapperLuma[color & 63] >= 150;
        }

        private bool SpriteZeroOpaque(int x, int y)
        {
            int top = bus.ram.OAM[0] + 1;
            int height = (control & 0x20) != 0 ? 16 : 8;
            if (y < top || y >= top + height || x < bus.ram.OAM[3] || x >= bus.ram.OAM[3] + 8) return false;
            int row = y - top;
            int column = x - bus.ram.OAM[3];
            if ((bus.ram.OAM[2] & 0x80) != 0) row = height - 1 - row;
            if ((bus.ram.OAM[2] & 0x40) != 0) column = 7 - column;
            int tile = bus.ram.OAM[1];
            int pattern = height == 16 ? (tile & 1) * 0x1000 + (tile & 0xFE) * 16 + (row >= 8 ? 16 : 0) + (row & 7)
                : ((control & 8) != 0 ? 0x1000 : 0) + tile * 16 + row;
            int bit = 7 - column;
            return ((bus.cartridge.ReadCHR(pattern) | bus.cartridge.ReadCHR(pattern + 8)) & (1 << bit)) != 0;
        }

        private bool BackgroundOpaque(int x, int y)
        {
            int px = (lineV & 31) * 8 + lineFineX + x - lineOrigin;
            int table = ((lineV >> 10) & 3) ^ ((px >> 8) & 1);
            int nameAddress = 0x2000 + table * 0x400 + ((lineV >> 5) & 31) * 32 + ((px >> 3) & 31);
            int tile = ReadVRAM(nameAddress);
            int pattern = ((control & 0x10) != 0 ? 0x1000 : 0) + tile * 16 + ((lineV >> 12) & 7);
            return ((bus.cartridge.ReadCHR(pattern) | bus.cartridge.ReadCHR(pattern + 8)) & (0x80 >> (px & 7))) != 0;
        }

        // Normal 2C02 loopy-v scrolling: horizontal increments during tile fetches,
        // vertical increment after visible pixels, and the two render-time t -> v copies.
        private void IncrementX()
        {
            if ((v & 0x001F) == 31) v = (ushort)((v & ~0x001F) ^ 0x0400);
            else v++;
        }

        private void IncrementY()
        {
            if ((v & 0x7000) != 0x7000)
            {
                v += 0x1000;
                return;
            }
            v &= 0x8FFF;
            int y = (v & 0x03E0) >> 5;
            if (y == 29) { y = 0; v ^= 0x0800; }
            else if (y == 31) y = 0;
            else y++;
            v = (ushort)((v & ~0x03E0) | (y << 5));
        }

        // The MMC3 observes the PPU pattern-fetch address line A12. A rise is
        // counted only after A12 has remained low for roughly three CPU cycles.
        // Both background and sprite fetches occur even with just one layer enabled.
        private void ClockMapperA12(bool rendering)
        {
            bool high = false;
            if (rendering && (scanline < 240 || scanline == 261))
            {
                if ((dot >= 1 && dot <= 256) || (dot >= 321 && dot <= 336))
                {
                    // The background fetch reads its pattern table in the
                    // second half of every eight-dot tile-fetch sequence.
                    high = (dot & 7) >= 4 && (control & 0x10) != 0;
                }
                else if (dot >= 257 && dot <= 320)
                {
                    // Sprite pattern fetches occur in the second half of each
                    // eight-dot sequence. 8x16 sprites select the table from
                    // their tile's low bit rather than PPUCTRL bit 3.
                    if ((dot & 7) >= 4)
                    {
                        int slot = (dot - 257) >> 3;
                        high = (control & 0x20) == 0
                            ? (control & 8) != 0 : spritePatternBanks[slot] != 0;
                    }
                }
            }

            if (high)
            {
                if (!a12High && a12LowDots >= 10) bus.cartridge.ClockA12();
                a12LowDots = 0;
            }
            else if (a12LowDots < 16) a12LowDots++;
            a12High = high;
        }

        public void Tick()
        {
            // The optical sensor responds only when the beam reaches the mouse aim.
            // Hold light briefly to model the Zapper photodiode's decay (~20 lines).
            if (bus.controllers.ZapperEnabled)
            {
                bus.controllers.TickZapper();
                if (scanline < 240 && dot >= 1 && dot <= 256)
                {
                    int aimX = bus.controllers.ZapperX;
                    int aimY = bus.controllers.ZapperY;
                    if (aimX >= 0 && aimY >= 0 && Math.Abs(dot - 1 - aimX) <= 5 &&
                        Math.Abs(scanline - aimY) <= 5 && ZapperBrightPixel(dot - 1, scanline))
                        bus.controllers.SenseZapperLight();
                }
            }
            bool rendering = (mask & 0x18) != 0;
            if (scanline < 240 && rendering)
            {
                if (dot == 65) evaluationSprite = evaluationByte = evaluationCount = 0;
                if (dot >= 66 && dot <= 256 && (dot & 1) == 0 && evaluationSprite < 64)
                {
                    int height = (control & 0x20) != 0 ? 16 : 8;
                    int row = scanline - bus.ram.OAM[evaluationSprite * 4 + evaluationByte];
                    if (evaluationCount < 8)
                    {
                        if (evaluationByte != 0 || (uint)row < height)
                        {
                            if (++evaluationByte == 4)
                            {
                                evaluationByte = 0;
                                evaluationSprite++;
                                evaluationCount++;
                            }
                        }
                        else evaluationSprite++;
                    }
                    else if ((uint)row < height)
                    {
                        status |= 0x20;
                        // Overflow is latched until pre-render; subsequent reads
                        // cannot change its CPU-visible value this frame.
                        evaluationSprite = 64;
                    }
                    else
                    {
                        // Full secondary OAM makes the comparator walk diagonally:
                        // tile/attribute/X bytes can be mistaken for Y coordinates.
                        evaluationSprite++;
                        evaluationByte = (evaluationByte + 1) & 3;
                    }
                }
            }
            if (scanline < 240 && dot == 257)
                RecordSpan(256);
            if (scanline < 240 && dot >= 1 && dot <= 255 && rendering && (status & 0x40) == 0
                && (mask & 0x18) == 0x18 && (dot > 8 || (mask & 6) == 6)
                && SpriteZeroOpaque(dot - 1, scanline) && BackgroundOpaque(dot - 1, scanline))
                status |= 0x40;
            if (bus.cartridge.Mapper == 4)
            {
                if (dot == 257 && (control & 0x20) != 0 && rendering && (scanline < 240 || scanline == 261))
                {
                    // Evaluate the eight sprite slots that the next line fetches.
                    // Unused slots retain $FF tile fetches (pattern table $1000).
                    Array.Fill(spritePatternBanks, (byte)1);
                    int nextLine = scanline == 261 ? 0 : scanline + 1;
                    int count = 0;
                    for (int i = 0; i < 64 && count < 8; i++)
                    {
                        int baseAddress = i * 4;
                        int top = bus.ram.OAM[baseAddress] + 1;
                        if (nextLine >= top && nextLine < top + 16)
                            spritePatternBanks[count++] = (byte)(bus.ram.OAM[baseAddress + 1] & 1);
                    }
                }
                ClockMapperA12(rendering);
            }
            if (scanline == 241 && dot == 1)
            {
                status |= 0x80;
                UpdateNMI();
                Frames++;
                if (FrameReady != null) FrameReady(); else commandCount = 0;
            }
            if (scanline == 261 && dot == 1)
            {
                status &= 0x1F;
                UpdateNMI();
            }
            if (rendering && (scanline < 240 || scanline == 261))
            {
                if (((dot >= 1 && dot <= 256) || (dot >= 321 && dot <= 336)) && (dot & 7) == 0)
                    IncrementX();
                if (dot == 256) IncrementY();
                if (dot == 257) v = (ushort)((v & ~0x041F) | (t & 0x041F));
                if (scanline == 261 && dot >= 280 && dot <= 304)
                    v = (ushort)((v & ~0x7BE0) | (t & 0x7BE0));
                if (dot == 321)
                {
                    // The prefetch address starts the next visible scanline.
                    lineV = v;
                    lineFineX = fineX;
                    lineOrigin = 0;
                }
            }
            dot++;
            if (scanline == 261 && dot == 340 && oddFrame && rendering)
                dot++;
            if (dot >= 341)
            {
                dot = 0;
                if (++scanline >= 262) { scanline = 0; oddFrame = !oddFrame; }
                lineStart = 0;
            }
        }
    }
}
