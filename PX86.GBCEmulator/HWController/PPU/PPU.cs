using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        public const int ScreenWidth = 160, ScreenHeight = 144, FrameCycles = 70224;
        public const int GPUBytes = 0x4180;
        public readonly record struct GPUCommand(uint Address, uint Value);
        private readonly Bus bus;
        private readonly uint[] gpuWords = new uint[GPUBytes / 4];
        private readonly bool[] dirty = new bool[GPUBytes / 4];
        private readonly int[] dirtyWords = new int[GPUBytes / 4];
        private int dirtyWordCount;
        public const int CommandCapacity = 0x40000;
        private readonly GPUCommand[] commands = new GPUCommand[CommandCapacity];
        private int commandCount;
        private int dot, physicalLine, offCycles, windowLine;
        private int hblankDot = 252;
        private int pixelCount, renderedX, renderedLine = -1, fetchDelay, scrollFine;
        private readonly int[] spritePositions = new int[10];
        private int spriteCount, spriteCursor, previousSpriteTile;
        private bool windowStarted;
        private bool statSignal, windowTriggered;
        public int Mode { get; private set; }
        public int Line => physicalLine == 153 && dot >= 4 ? 0 : physicalLine;
        public ulong Frames;
        public Action? FrameReady;

        public PPU(Bus memory) { bus = memory; }

        public void Reset()
        {
            dot = physicalLine = offCycles = windowLine = 0;
            Frames = 0;
            pixelCount = renderedX = fetchDelay = scrollFine = spriteCount = spriteCursor = 0;
            renderedLine = -1;
            previousSpriteTile = int.MinValue;
            windowStarted = false;
            statSignal = windowTriggered = false;
            Mode = (bus.Registers[0x40] & 128) != 0 ? 2 : 0;
            Array.Clear(gpuWords);
            Array.Clear(dirty);
            dirtyWordCount = 0;
            commandCount = 0;
            commands[commandCount++] = new GPUCommand(uint.MaxValue, 0);
            for (int i = 0; i < Memory.RAM.SIZE_Palette; i++)
                RecordWrite(0x40A0 + i, bus.ram.Palette[i]);
            UpdateSTAT();
        }

        public void RecordWrite(int address, byte value)
        {
            if (Mode == 3 && address < 0x4120 && pixelCount > renderedX)
                RecordLine(physicalLine);
            int word = address >> 2;
            int shift = (address & 3) * 8;
            uint updated = (gpuWords[word] & ~(255u << shift)) | ((uint)value << shift);
            if (updated == gpuWords[word]) return;
            gpuWords[word] = updated;
            if (dirty[word]) return;
            dirty[word] = true;
            dirtyWords[dirtyWordCount++] = word;
        }

        public void RecordLine(int line)
        {
            if (renderedLine != line)
            {
                renderedLine = line;
                renderedX = 0;
            }
            int end = Mode == 3 ? pixelCount : ScreenWidth;
            if (end <= renderedX) return;
            for (int register = 0x40; register <= 0x4B; register++)
                RecordWrite(0x4120 + register - 0x40, bus.Registers[register]);
            RecordWrite(0x412C, bus.ColorMode ? (byte)1 : (byte)0);
            RecordWrite(0x412D, (byte)windowLine);
            RecordWrite(0x412E, windowTriggered ? (byte)1 : (byte)0);
            RecordWrite(0x412F, bus.Registers[0x6C]);
            bool switching = bus.SpeedSwitchCycles > 0;
            RecordWrite(0x4130, switching && bus.SpeedSwitchPPUMode < 2 ? (byte)1 : (byte)0);
            if (switching && bus.SpeedSwitchPPUMode == 2)
                RecordWrite(0x4120, (byte)(bus.Registers[0x40] & ~2));
            Array.Sort(dirtyWords, 0, dirtyWordCount);
            for (int i = 0; i < dirtyWordCount; i++)
            {
                int word = dirtyWords[i];
                commands[commandCount++] = new GPUCommand((uint)(word * 4), gpuWords[word]);
                dirty[word] = false;
            }
            dirtyWordCount = 0;
            uint span = (uint)(line | renderedX << 8 | end << 16);
            commands[commandCount++] = new GPUCommand(0x80000000u, span);
            renderedX = end;
        }

        public int TakeFrame(GPUCommand[] destination, int offset)
        {
            Array.Copy(commands, 0, destination, offset, commandCount);
            int next = offset + commandCount;
            commandCount = 0;
            return next;
        }

        public void SetLCDEnabled(bool enabled)
        {
            dot = physicalLine = windowLine = offCycles = 0;
            pixelCount = renderedX = 0;
            renderedLine = -1;
            statSignal = windowTriggered = false;
            Mode = enabled ? 2 : 0;
            if (!enabled) bus.dmac.LCDDisabled();
            UpdateSTAT();
        }

        public void UpdateSTAT()
        {
            bool signal = (bus.Registers[0x40] & 128) != 0 &&
                ((Line == bus.Registers[0x45] && (bus.Registers[0x41] & 64) != 0)
                || (Mode == 0 && (bus.Registers[0x41] & 8) != 0)
                || (Mode == 1 && (bus.Registers[0x41] & 16) != 0)
                || (Mode == 2 && (bus.Registers[0x41] & 32) != 0));
            if (signal && !statSignal) bus.InterruptFlags |= 2;
            statSignal = signal;
        }

        public void Tick()
        {
            if ((bus.Registers[0x40] & 128) == 0)
            {
                if (++offCycles < FrameCycles) return;
                offCycles = 0;
                for (int line = 0; line < ScreenHeight; line++) RecordLine(line);
                Frames++;
                if (FrameReady != null) FrameReady(); else commandCount = 0;
                return;
            }
            if (dot == 0 && physicalLine < 144 && physicalLine == bus.Registers[0x4A])
                windowTriggered = true;
            dot++;
            if (physicalLine < 144)
            {
                if (dot == 80)
                {
                    Mode = 3;
                    pixelCount = renderedX = spriteCursor = 0;
                    renderedLine = physicalLine;
                    scrollFine = bus.Registers[0x43] & 7;
                    fetchDelay = 12 + scrollFine;
                    windowStarted = false;
                    previousSpriteTile = int.MinValue;
                    spriteCount = 0;
                    int height = (bus.Registers[0x40] & 4) != 0 ? 16 : 8;
                    for (int obj = 0; obj < 40 && spriteCount < 10; obj++)
                    {
                        int row = physicalLine + 16 - bus.ram.OAM[obj * 4];
                        if ((uint)row < height)
                            spritePositions[spriteCount++] = bus.ram.OAM[obj * 4 + 1];
                    }
                    Array.Sort(spritePositions, 0, spriteCount);
                }
                else if (Mode == 3)
                {
                    if (fetchDelay > 0)
                        fetchDelay--;
                    else
                    {
                        int windowX = bus.Registers[0x4B] - 7;
                        bool startWindow = !windowStarted && windowTriggered &&
                            (bus.Registers[0x40] & 32) != 0 && windowX < 160 && pixelCount >= windowX &&
                            (bus.ColorMode || (bus.Registers[0x40] & 1) != 0);
                        if (startWindow)
                        {
                            windowStarted = true;
                            fetchDelay = 5;
                        }
                        else
                        {
                            // Sprite fetches stall the pixel output at their X position.
                            // Several sprites on one background tile share its alignment wait.
                            if (spriteCursor < spriteCount && spritePositions[spriteCursor] < 168 &&
                                spritePositions[spriteCursor] - 8 <= pixelCount)
                            {
                                int x = spritePositions[spriteCursor++];
                                if ((bus.Registers[0x40] & 2) != 0)
                                {
                                    int pixel = windowStarted ? x - 8 - windowX : x - 8 + scrollFine;
                                    int tile = (pixel >> 3) + (windowStarted ? 64 : 0);
                                    int penalty = x == 0 ? 11 : 6 +
                                        (tile != previousSpriteTile ? Math.Max(0, 5 - (pixel & 7)) : 0);
                                    previousSpriteTile = tile;
                                    fetchDelay = penalty - 1;
                                }
                            }
                            if (fetchDelay == 0)
                            {
                                pixelCount++;
                                if (pixelCount == ScreenWidth)
                                {
                                    hblankDot = dot;
                                    RecordLine(physicalLine);
                                    if (windowStarted) windowLine++;
                                    Mode = 0;
                                    bus.dmac.HBlank();
                                }
                            }
                        }
                    }
                }
            }
            if (dot == 456)
            {
                dot = 0;
                physicalLine++;
                if (physicalLine == 144)
                {
                    Mode = 1;
                    bus.InterruptFlags |= 1;
                    Frames++;
                    bus.controllers.SyncPads();
                    bus.controllers.CheckEdge();
                    if (FrameReady != null) FrameReady(); else commandCount = 0;
                }
                else if (physicalLine == 154)
                {
                    physicalLine = windowLine = 0;
                    windowTriggered = false;
                    Mode = 2;
                }
                else if (physicalLine < 144) Mode = 2;
            }
            UpdateSTAT();
        }
    }
}
