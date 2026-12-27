using PX86.SEGASaturnEmulator.GPU;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class VDP2
    {
        private const int RegisterBase = RAM.SIZE_VDP2_VRAM + RAM.SIZE_VDP2_CRAM;
        public const int GPUBytes = VDP1.GPUBytes;
        private readonly byte[] registers = new byte[0x200];
        private readonly VideoWrites writes = new(VDP1.DisplayBase + 0x20);
        public SaturnVulkan? Renderer;
        public SCU scu = null!;
        internal SMPC smpc = null!;
        public VDP1 vdp1 = null!;
        private bool hblank, fieldChangePending;
        private bool oddField;
        public ulong Frames { get; private set; }
        private long linePhase;
        private int line;
        private int fieldVisibleLines = 224;
        public bool Pal;
        public string Error = string.Empty;
        internal ushort TVMD => (ushort)(registers[0] << 8 | registers[1]);
        internal ushort BGON => (ushort)(registers[0x20] << 8 | registers[0x21]);

        public void Reset(bool preserveFrameCount = false)
        {
            new Span<byte>(RAM.VDP2_VRAM, RAM.SIZE_VDP2_VRAM).Clear();
            new Span<byte>(RAM.VDP2_CRAM, RAM.SIZE_VDP2_CRAM).Clear();
            Array.Clear(registers);
            writes.Reset();
            line = 0;
            fieldVisibleLines = 224;
            linePhase = 0;
            hblank = fieldChangePending = false;
            oddField = true;
            if (!preserveFrameCount) Frames = 0;
            Error = string.Empty;
        }

        internal bool Clock352;
        public uint Clock => (uint)(Pal ? (Clock352 ? 28437500 : 26687700) : (Clock352 ? 28636360 : 26874100));
        // Horizontal modes 4-7 are for a 31 kHz or Hi-Vision monitor: 480 lines at 60 Hz, no interlace.
        internal const int MonitorLines = 480;
        private bool Monitor => fieldVisibleLines == MonitorLines;
        private int ProgrammedVisibleLines => (registers[1] & 4) != 0 ? MonitorLines :
            ((registers[1] >> 4) & 3) switch { 1 => 240, 2 => 256, _ => 224 };
        private int VisibleLines => fieldVisibleLines;
        private int TotalLines => Monitor ? (registers[1] & 1) != 0 ? 562 : 525 : Pal ? 313 : 263;
        private int LineRate => TotalLines * (Pal && !Monitor ? 50 : 60);
        // Remaining guest clocks until the current active-display period ends.
        // The calculation uses the same raster phase as Advance.
        internal int CyclesUntilVBlankIn
        {
            get
            {
                if (line >= VisibleLines) return 0;
                int rate = LineRate;
                return (int)(((long)(VisibleLines - line) * Clock - linePhase + rate - 1) / rate);
            }
        }
        internal int SlaveInterruptLevel => line >= VisibleLines ? 6 : hblank ? 2 : 0;
        public int Advance(long cycles)
        {
            // One raster pass is one field, in both progressive and interlaced modes.
            int total = TotalLines;
            int rate = LineRate;
            long blankStart = Clock * 4L / 5;
            while (cycles > 0)
            {
                long boundary = hblank ? Clock : blankStart;
                int step = (int)Math.Min(cycles, Math.Max(1, (boundary - linePhase + rate - 1) / rate));
                scu.Advance(step);
                int drawResult = vdp1.Advance(step);
                if (drawResult < 0) { Error = vdp1.Error; return drawResult; }
                linePhase += (long)step * rate;
                cycles -= step;
                if (!hblank && linePhase >= blankStart)
                {
                    hblank = true;
                    if (line == 0 && fieldChangePending)
                    {
                        fieldChangePending = false;
                        int result = vdp1.FieldChange();
                        if (result < 0) { Error = vdp1.Error; return result; }
                    }
                    scu.HBlankIn();
                }
                if (linePhase < Clock) continue;
                linePhase -= Clock;
                hblank = false;
                line++;
                if (line == VisibleLines)
                {
                    scu.RaiseInterrupt(0);
                    smpc.VBlankIn();
                    int width = (registers[1] & 3) switch { 0 => 320, 1 => 352, 2 => 640, _ => 704 };
                    int result = vdp1.VBlankIn();
                    if (result < 0) { Error = vdp1.Error; return result; }
                    writes.Write(VDP1.DisplayBase, (uint)vdp1.DisplayAddress, 4, false);
                    writes.Write(VDP1.DisplayBase + 4, (uint)vdp1.FrameWidth, 4, false);
                    writes.Write(VDP1.DisplayBase + 8, (uint)vdp1.FrameHeight, 4, false);
                    writes.Write(VDP1.DisplayBase + 12, (uint)vdp1.PixelBytes, 4, false);
                    int interlace = Monitor ? 0 : (TVMD >> 6) & 3;
                    bool doubleDensity = interlace == 3 || (interlace == 2 && (vdp1.FrameControl & 8) != 0);
                    // Capture the field and mode with the same ordered GPU writes as the framebuffer descriptor.
                    // Odd field uses the odd logical scanlines in double-density mode.
                    uint field = (uint)(interlace | (oddField ? 4 : 0) | (doubleDensity ? 8 : 0));
                    writes.Write(VDP1.DisplayBase + 16, field, 4, false);
                    Renderer?.QueueFrame(writes.Words, writes.Indices, writes.Count, width,
                        doubleDensity ? VisibleLines * 2 : VisibleLines);
                    writes.Clear();
                    // VDP1 normal erase is ordered after the displayed field,
                    // not before the next field's pixels have been captured.
                    result = vdp1.EndActiveDisplay();
                    if (result < 0) { Error = vdp1.Error; return result; }
                    Frames++;
                }
                if (line >= total)
                {
                    line = 0;
                    fieldVisibleLines = ProgrammedVisibleLines;
                    total = TotalLines;
                    rate = LineRate;
                    oddField = !oddField;
                    int result = vdp1.EndVBlank();
                    if (result < 0) { Error = vdp1.Error; return result; }
                    fieldChangePending = true;
                    scu.VBlankOut();
                    smpc.VBlankOut();
                }
            }
            return 0;
        }

        public int Read(uint address, int width, out uint value)
        {
            value = 0;
            uint offset = address - 0x05E00000u;
            Span<byte> data;
            if (offset < 0x100000)
            {
                data = new(RAM.VDP2_VRAM, RAM.SIZE_VDP2_VRAM);
                offset &= 0x7FFFF;
                if (Debugger.MemoryWatches.VideoActive)
                {
                    int watch = Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VDP2, offset, width, false);
                    if (watch < 0) return watch;
                }
            }
            else if (offset < 0x180000)
            {
                data = new(RAM.VDP2_CRAM, RAM.SIZE_VDP2_CRAM);
                offset &= 0xFFF;
                if (Debugger.MemoryWatches.VideoActive)
                {
                    int watch = Debugger.MemoryWatches.Test(Debugger.MemoryWatches.CRAM, offset, width, false);
                    if (watch < 0) return watch;
                }
            }
            else if (offset < 0x1C0000)
            {
                data = registers;
                offset &= 0x1FF;
                // TVSTAT is generated by the raster, independently of bus writes.
                bool interlaced = (registers[1] & 0x80) != 0;
                bool verticalBlank = (registers[0] & 0x80) == 0 || line >= VisibleLines;
                ushort status = (ushort)((Pal ? 1 : 0) | (!interlaced || oddField ? 2 : 0)
                    | (hblank ? 4 : 0) | (verticalBlank ? 8 : 0));
                registers[4] = (byte)(status >> 8);
                registers[5] = (byte)status;

                // Reading EXTEN latches both counters when EXLTEN is clear.
                // Counter position follows the current scanline timing model.
                if (offset < 4 && offset + width > 2 && (registers[2] & 2) == 0)
                {
                    int dots = (registers[1] & 1) == 0 ? 426 : 455;
                    int horizontal = (int)(linePhase * dots / Clock) << 1;
                    int vertical = line;
                    if ((registers[1] & 0xC0) == 0xC0)
                        vertical = (line << 1) | (oddField ? 1 : 0);
                    registers[8] = (byte)(horizontal >> 8);
                    registers[9] = (byte)horizontal;
                    registers[0xA] = (byte)(vertical >> 8);
                    registers[0xB] = (byte)vertical;
                }
            }
            else return -2;
            if (offset + width > data.Length) return -2;
            fixed (byte* p = data)
            {
                byte* b = p + offset;
                switch (width)
                {
                    case 1: value = *b; break;
                    case 2: value = (uint)(b[0] << 8 | b[1]); break;
                    case 4: value = (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3]; break;
                    default: return -2;
                }
            }
            return 0;
        }

        public int Write(uint address, int width, uint value)
        {
            uint offset = address - 0x05E00000u;
            Span<byte> data;
            int gpuBase;
            if (offset < 0x100000)
            {
                data = new(RAM.VDP2_VRAM, RAM.SIZE_VDP2_VRAM);
                offset &= 0x7FFFF;
                gpuBase = 0;
                if (Debugger.MemoryWatches.VideoActive)
                {
                    int watch = Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VDP2, offset, width, true, value);
                    if (watch < 0) return watch;
                }
            }
            else if (offset < 0x180000)
            {
                data = new(RAM.VDP2_CRAM, RAM.SIZE_VDP2_CRAM);
                offset &= 0xFFF;
                gpuBase = RAM.SIZE_VDP2_VRAM;
                if (Debugger.MemoryWatches.VideoActive)
                {
                    int watch = Debugger.MemoryWatches.Test(Debugger.MemoryWatches.CRAM, offset, width, true, value);
                    if (watch < 0) return watch;
                }
            }
            else if (offset < 0x1C0000)
            {
                offset &= 0x1FF;
                if (width is not (1 or 2 or 4) || offset + width > registers.Length) return -2;

                // The register bus is 16-bit. A long write may straddle a
                // read-only register and a writable register (TVSTAT/VRSIZE).
                // Apply permissions per word/byte lane, not per CPU transaction.
                for (int lane = 0; lane < width; lane++)
                {
                    uint reg = offset + (uint)lane;
                    uint word = reg & ~1u;
                    if (word is 0x04 or 0x08 or 0x0A)
                        continue;
                    // Unconnected register slots have no storage.
                    if (word is 0x0C or 0xFE || word > 0x11E)
                        continue;
                    byte next = (byte)(value >> ((width - lane - 1) << 3));
                    if (word == 0x06)
                    {
                        // VRSIZE bit 15 is writable; version and reserved bits are not.
                        if ((reg & 1) != 0) continue;
                        next &= 0x80;
                    }
                    registers[reg] = next;
                    writes.Write(RegisterBase + (int)reg, next, 1, true);
                }
                return 0;
            }
            else return -2;
            if (offset + width > data.Length || width is not (1 or 2 or 4)) return -2;
            fixed (byte* p = data)
            {
                byte* b = p + offset;
                switch (width)
                {
                    case 1:
                        byte nextByte = (byte)value;
                        *b = nextByte;
                        break;
                    case 2:
                        ushort nextWord = (ushort)(value << 8 | (value >> 8 & 255));
                        *(ushort*)b = nextWord;
                        break;
                    case 4:
                        uint nextLong = value << 24 | (value & 0xFF00) << 8 | (value >> 8 & 0xFF00) | value >> 24;
                        *(uint*)b = nextLong;
                        break;
                }
            }
            writes.Write(gpuBase + (int)offset, value, width, true);
            return 0;
        }
    }
}
