using PX86.PS1Emulator.Memory;
using PX86.PS1Emulator.GPU;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class GPU
    {
        private readonly PS1Vulkan renderer;
        public uint Status, DisplayStart, HorizontalRange, VerticalRange;
        public uint TextureWindow, DrawAreaStart, DrawAreaEnd, DrawOffset;
        private uint drawMode, readLatch;
        private long clockRemainder;
        private int horizontal, line;
        private int field;
        public ulong Frames;
        internal ulong TimingFields;
        private long picture; // Host-only: how often the game moved the display; not guest state.
        internal long GP0Words, GP1Words, GP0Packets;
        public uint DotClocks, HBlanks;
        public bool InHBlank => horizontal < (HorizontalRange & 0xFFF) || horizontal >= ((HorizontalRange >> 12) & 0xFFF);
        public bool InVBlank => line < (VerticalRange & 0x3FF) || line >= ((VerticalRange >> 10) & 0x3FF);

        public struct TimerClock
        {
            public uint SystemClocks, DotClocks, HBlanks;
            public bool HBlank, VBlank;
        }

        public readonly TimerClock[] TimerClocks = new TimerClock[8];
        public int TimerClockCount;
        public string LastError = string.Empty;

        private readonly uint[] packet = new uint[12];
        private int packetCount, packetLength;
        private bool polyline, gouraudLine, lineColorPending;
        private uint lineVertex, lineColor, nextLineColor, lineCommand;
        private uint[] upload = Array.Empty<uint>();
        private int uploadWords, uploadCount, uploadPixels, uploadStart, uploadWidth, uploadHeight;
        private uint uploadDestination;
        private uint[] download = Array.Empty<uint>();
        private int downloadIndex;
        private bool downloadPending;
        private bool downloadIssued;
        private long downloadSerial; // Host-only result ticket; not guest state.
        private readonly Queue<(PS1Vulkan.Draw Command, uint[]? Data)> drawFIFO = new();
        // Present one coherent VRAM image at the existing VBlank boundary.
        // The rasterizer commits primitives atomically, so constructing a scanout
        // from pieces captured around those commits invents intra-frame transitions.
        // Keep guest display timing, field selection and GPU clocks independent.
        private int CaptureDisplay()
        {
            int vStart = (int)(VerticalRange & 0x3FF);
            int vEnd = (int)((VerticalRange >> 10) & 0x3FF);
            int dotDivider = (Status & (1u << 16)) != 0 ? 7 : ((Status >> 17) & 3) switch
            {
                0 => 10, 1 => 8, 2 => 5, _ => 4
            };
            int width = (((((int)(HorizontalRange >> 12) & 0xFFF) - (int)(HorizontalRange & 0xFFF)) / dotDivider) + 2) & ~3;
            int height = (vEnd - vStart) * ((Status & 0x480000u) == 0x480000u ? 2 : 1);
            uint displayFlags = Status;
            if (width <= 0 || height <= 0)
            {
                displayFlags |= 0x00800000u;
                width = 256;
                height = 240;
            }
            width = Math.Min(width, 1024);
            height = Math.Min(height, 512);
            int result = renderer.Frame(new PS1Vulkan.Draw
            {
                Kind = 8,
                Width = width,
                Height = height,
                Count = (uint)height,
                Source = (DisplayStart & 1023) | ((DisplayStart >> 10) << 16),
                DisplayFlags = displayFlags,
                Start = (uint)(field ^ 1)
            }, picture);
            if (result < 0) LastError = renderer.ErrorContext;
            return result;
        }

        public GPU(PS1Vulkan renderer)
        {
            this.renderer = renderer;
        }

        public void Reset()
        {
            Status = 0x14802000;
            DisplayStart = TextureWindow = DrawAreaStart = DrawAreaEnd = DrawOffset = drawMode = readLatch = 0;
            HorizontalRange = 0x00C00200;
            VerticalRange = 0x00040010;
            clockRemainder = horizontal = line = 0;
            field = 1;
            Frames = TimingFields = 0;
            DotClocks = HBlanks = 0;
            packetCount = packetLength = uploadWords = uploadCount = uploadPixels = uploadStart = downloadIndex = 0;
            uploadWidth = uploadHeight = 0;
            uploadDestination = 0;
            Array.Clear(packet);
            polyline = gouraudLine = lineColorPending = false;
            lineVertex = lineColor = nextLineColor = lineCommand = 0;
            textureDisableAllowed = false;
            upload = download = Array.Empty<uint>();
            downloadPending = downloadIssued = false;
            downloadSerial = 0;
            drawFIFO.Clear();
            LastError = string.Empty;
        }

        public bool DMAReadReady => downloadIssued && downloadIndex < download.Length;
        // GPUSTAT keeps reporting the guest C0 transfer state. The DMA engine
        // can consume it only after Vulkan has produced the actual words.
        internal bool DMAReadAvailable => DMAReadReady &&
            (!downloadPending || downloadSerial == 0 || renderer.ReadVRAMReady(downloadSerial));
        // DREQ is a guest protocol condition, not host worker capacity.
        // Ordinary decoded operations are drained immediately; a pending read
        // can hold later commands in order until its data is consumed.
        public bool DMAWriteReady => renderer.Result == 0 && drawFIFO.Count == 0 &&
            (download.Length == 0 || downloadIssued);

        public int Read(uint offset, out uint value)
        {
            value = 0;
            switch (offset)
            {
                case 0x0810:
                    if (DMAReadReady)
                    {
                        if (downloadPending)
                        {
                            int result = renderer.ReadVRAM(download, downloadSerial);
                            if (result < 0)
                            {
                                LastError = renderer.ErrorContext;
                                return result;
                            }
                            downloadPending = false;
                            downloadSerial = 0;
                        }
                        readLatch = download[downloadIndex++];
                        if (downloadIndex == download.Length)
                        {
                            download = Array.Empty<uint>();
                            downloadIndex = 0;
                            downloadIssued = false;
                            Status &= ~0x08000000u;
                            if (drawFIFO.Count != 0)
                            {
                                int readyResult = StartDraw();
                                if (readyResult < 0) return readyResult;
                            }
                        }
                    }
                    value = readLatch;
                    return 0;

                case 0x0814:
                    // Command readiness depends on guest input/read state only,
                    // never on completion of asynchronous Vulkan work.
                    value = Status & ~0x1E000000u;
                    bool idle = drawFIFO.Count == 0;
                    bool reading = download.Length != 0;
                    bool receivingPolygonOrLine = packetCount != 0 && (packet[0] >> 24) is >= 0x20 and <= 0x5F;
                    if (idle && !reading && !polyline && packetCount == 0 && uploadWords == 0)
                        value |= 0x04000000u;
                    if (drawFIFO.Count == 0 && !polyline && !receivingPolygonOrLine && DMAWriteReady)
                        value |= 0x10000000u;
                    if (DMAReadReady)
                        value |= 0x08000000u;
                    switch ((Status >> 29) & 3)
                    {
                        case 1:
                            if (DMAWriteReady)
                                value |= 0x02000000u;
                            break;
                        case 2:
                            value |= (value & 0x10000000u) >> 3;
                            break;
                        case 3:
                            value |= (value & 0x08000000u) >> 2;
                            break;
                    }
                    return 0;
            }
            return Processor.UnknownInstruction;
        }

        public int Write(uint offset, uint value)
        {
            switch (offset)
            {
                case 0x0810:
                    GP0Words++;
                    {
                        int result = GP0(value);
                        if (result < 0) return result;
                        if (drawFIFO.Count != 0 && !downloadIssued)
                            return StartDraw();
                        return 0;
                    }

                case 0x0814:
                    GP1Words++;
                    switch (value >> 24)
                    {
                        case 0x00:
                        case 0x01:
                        {
                            drawFIFO.Clear();
                            // GP1(01h) clears the command input. An already active
                            // C0h transfer retains its read data, index and DREQ.
                            // GP1(00h) is the full GPU reset and clears both stages.
                            if ((value >> 24) == 0 || !downloadIssued)
                            {
                                download = Array.Empty<uint>();
                                downloadIndex = 0;
                                downloadPending = downloadIssued = false;
                                downloadSerial = 0;
                                Status &= ~0x08000000u;
                            }
                            packetCount = packetLength = uploadWords = uploadCount = uploadPixels = uploadStart = 0;
                            polyline = gouraudLine = lineColorPending = false;
                            upload = Array.Empty<uint>();
                            if ((value >> 24) == 0)
                            {
                                textureDisableAllowed = false;
                                Status = 0x14802000;
                                field = 1;
                                DisplayStart = TextureWindow = DrawAreaStart = DrawAreaEnd = DrawOffset = drawMode = readLatch = 0;
                                HorizontalRange = 0x00C00200;
                                VerticalRange = 0x00040010;
                            }
                            return 0;
                        }

                        case 0x02:
                            Status &= ~0x01000000u;
                            return 0;

                        case 0x03:
                            Status = (Status & ~0x00800000u) | ((value & 1) << 23);
                            return 0;

                        case 0x04:
                            Status = (Status & ~0x60000000u) | ((value & 3) << 29);
                            return 0;

                        case 0x05:
                            if (DisplayStart != (value & 0x7FFFE)) picture++;
                            DisplayStart = value & 0x7FFFE;
                            return 0;

                        case 0x06:
                            HorizontalRange = value & 0xFFFFFF;
                            return 0;

                        case 0x07:
                            VerticalRange = value & 0xFFFFF;
                            return 0;

                        case 0x08:
                            Status = (Status & ~0x007F4000u) | ((value & 0x3F) << 17) | ((value & 0x40) << 10) | ((value & 0x80) << 7);
                            return 0;

                        case 0x09:
                            // Texture-disable permission is controlled by GP1(09).
                            textureDisableAllowed = (value & 1) != 0;
                            if (!textureDisableAllowed)
                                Status &= ~0x8000u;
                            return 0;

                        case >= 0x10 and <= 0x1F:
                            switch (value & 15)
                            {
                                case 2: readLatch = TextureWindow; break;
                                case 3: readLatch = DrawAreaStart; break;
                                case 4: readLatch = DrawAreaEnd; break;
                                case 5: readLatch = DrawOffset; break;
                                case 7: readLatch = 2; break;
                                case 8: readLatch = 0; break;
                            }
                            return 0;
                    }
                    break;
            }
            LastError = $"GPU GP{(offset == 0x810 ? 0 : 1)} command {value:X8} is unsupported.";
            return Processor.NotImplementedYet;
        }

        // Submit complete GP0 operations in their original order. Vulkan owns
        // execution and VRAM; guest command admission never waits for a draw timer.
        // A VRAM read remains an ordered dependency until its last word is consumed.
        private int StartDraw()
        {
            while (drawFIFO.Count != 0 && !downloadIssued)
            {
                var job = drawFIFO.Dequeue();
                PS1Vulkan.Draw draw = job.Command;
                draw.Mode = (draw.Mode & ~0x80480000u) | (Status & 0x80480000u);

                switch (draw.Kind)
                {
                    case 11:
                        // GP0(03h): no known drawing or VRAM side effect.
                        continue;
                    case 10:
                        Status |= 0x01000000u;
                        RAM.HW_REGS[0x70 >> 2] |= 2;
                        continue;
                }

                int result;
                if (draw.Kind == 7)
                {
                    int words = (int)((draw.TransferWidth * draw.TransferHeight + 1u) / 2u);
                    download = new uint[words];
                    result = renderer.EnqueueReadVRAM(draw, download, out downloadSerial);
                    if (result >= 0)
                    {
                        downloadIndex = 0;
                        downloadPending = downloadIssued = true;
                        Status |= 0x08000000u;
                    }
                }
                else
                    result = renderer.Enqueue(draw, job.Data);

                if (result < 0)
                {
                    LastError = renderer.ErrorContext;
                    return result;
                }
            }
            return 0;
        }

        public int Advance(long cycles, DMAC dmac, ref uint dmaBudget)
        {
            bool pal = (Status & (1u << 20)) != 0;
            int lineClocks = pal ? 3406 : 3413;
            bool interlaced = (Status & 0x400000) != 0;
            bool doubleHeight = (Status & 0x480000) == 0x480000;
            int lines = pal ? (interlaced ? 312 + field : 314) : (interlaced ? 262 + field : 263);
            int vStart = (int)(VerticalRange & 0x3FF);
            int vEnd = (int)((VerticalRange >> 10) & 0x3FF);
            int dotDivider = (Status & (1u << 16)) != 0 ? 7 : ((Status >> 17) & 3) switch
            {
                0 => 10,
                1 => 8,
                2 => 5,
                _ => 4
            };
            long clock = pal ? 53203425 : 53693175;
            long initialRemainder = clockRemainder;
            clockRemainder += cycles * clock;
            int ticks = (int)(clockRemainder / HWController.Clock);
            clockRemainder %= HWController.Clock;
            DotClocks = HBlanks = 0;
            TimerClockCount = 0;
            int totalTicks = ticks;
            long elapsedSystem = 0;
            int hStart = (int)(HorizontalRange & 0xFFF);
            int hEnd = (int)((HorizontalRange >> 12) & 0xFFF);
            // Drain any decoded work restored from a save before advancing the display.
            if (drawFIFO.Count != 0 && !downloadIssued)
            {
                int readyResult = StartDraw();
                if (readyResult < 0) return readyResult;
            }
            // Retain the bounded DMA scheduling introduced for circular guest lists.
            // No draw completion or host renderer readiness gates normal GP0 input.
            if (DMAWriteReady && (RAM.HW_REGS[0xA8 >> 2] & 0x01000001u) == 0x01000001u)
            {
                int readyResult = dmac.GPURequest(ref dmaBudget);
                if (readyResult < 0) { LastError = dmac.LastError; return readyResult; }
            }
            while (ticks > 0)
            {
                //------------------------------------------------------------------- Display timing
                int step = Math.Min(ticks, lineClocks - horizontal);
                if (horizontal < hStart)
                    step = Math.Min(step, hStart - horizontal);
                if (horizontal < hEnd)
                    step = Math.Min(step, hEnd - horizontal);
                int end = horizontal + step;
                uint dots = (uint)(end / dotDivider - horizontal / dotDivider);
                DotClocks += dots;

                // Preserve the order of blanking edges and clock pulses within this CPU slice.
                long systemEnd = Math.Clamp(((long)(totalTicks - ticks + step) * HWController.Clock - initialRemainder + clock - 1) / clock, elapsedSystem, cycles);
                var timerClock = new TimerClock
                {
                    SystemClocks = (uint)(systemEnd - elapsedSystem),
                    DotClocks = dots,
                    HBlank = InHBlank,
                    VBlank = InVBlank
                };
                elapsedSystem = systemEnd;
                if (TimerClockCount != 0 && TimerClocks[TimerClockCount - 1].HBlank == timerClock.HBlank && TimerClocks[TimerClockCount - 1].VBlank == timerClock.VBlank)
                {
                    ref TimerClock previous = ref TimerClocks[TimerClockCount - 1];
                    previous.SystemClocks += timerClock.SystemClocks;
                    previous.DotClocks += timerClock.DotClocks;
                }
                else
                    TimerClocks[TimerClockCount++] = timerClock;

                if (horizontal < hEnd && end >= hEnd && hEnd > hStart)
                {
                    HBlanks++;
                    TimerClocks[TimerClockCount++] = new TimerClock { HBlank = true, VBlank = InVBlank, HBlanks = 1 };
                }
                horizontal = end;
                ticks -= step;
                if (horizontal != lineClocks)
                    continue;
                horizontal = 0;
                if (++line >= lines)
                {
                    line = 0;
                    TimingFields++;
                    if (interlaced)
                        field ^= 1;
                    lines = pal ? (interlaced ? 312 + field : 314) : (interlaced ? 262 + field : 263);
                }

                // ODE2 identifies the long field and changes on its last scanline.
                // ODE identifies the displayed VRAM row: even in the long field,
                // odd in the short field, relative to the display start Y.
                int displayY = (int)(DisplayStart >> 10);
                int parity = 0;
                if (line >= vStart && line < vEnd)
                    parity = (displayY + (doubleHeight ? field ^ 1 : (line - vStart) & 1)) & 1;

                int fieldStatus = !interlaced ? 1 : line == lines - 1 ? field ^ 1 : field;
                Status = (Status & ~0x80002000u) |
                    ((uint)fieldStatus << 13) |
                    ((uint)parity << 31);

                if (line == vEnd)
                {
                    Frames++;
                    RAM.HW_REGS[0x70 >> 2] |= 1;
                    int result = CaptureDisplay();
                    if (result < 0) return result;
                }
            }
            TimerClocks[TimerClockCount++] = new TimerClock
            {
                SystemClocks = (uint)(cycles - elapsedSystem),
                HBlank = InHBlank,
                VBlank = InVBlank
            };
            if (renderer.Result < 0)
                LastError = renderer.ErrorContext;
            return renderer.Result;
        }
    }
}
