using PX86.SEGASaturnEmulator.GPU;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class VDP1
    {
        public const int VRAMBase = RAM.SIZE_VDP2_VRAM + RAM.SIZE_VDP2_CRAM + 0x200;
        public const int FramebufferBase = VRAMBase + RAM.SIZE_VDP1_VRAM;
        public const int DisplayBase = FramebufferBase + RAM.SIZE_VDP1_FRAMEBUFFER0 + RAM.SIZE_VDP1_FRAMEBUFFER1;
        public const int ScratchBase = DisplayBase + 0x20;
        public const int GPUBytes = ScratchBase + 8 + RAM.SIZE_VDP1_FRAMEBUFFER0 / 4 * 12;
        public const int FramebufferPlaneBytes = RAM.SIZE_VDP1_FRAMEBUFFER0 + RAM.SIZE_VDP1_FRAMEBUFFER1;

        private readonly ushort[] registers = new ushort[12];
        private readonly VideoWrites writes = new(RAM.SIZE_VDP1_VRAM);
        private readonly uint[] framebufferWrites = new uint[RAM.SIZE_VDP1_FRAMEBUFFER0 / 4 * 3];
        private readonly int[] framebufferIndices = new int[RAM.SIZE_VDP1_FRAMEBUFFER0 / 4];
        private int framebufferWriteCount;
        private int drawBank;
        internal ulong FramebufferSwaps { get; private set; }
        private bool frameControlWritten, erasedAtBlank, eraseDuringDisplay;
        private bool drawing;
        private int commandAddress, returnAddress, drawCycles;
        private int localX, localY, systemX, systemY;
        private int userLeft, userTop, userRight, userBottom;
        public SCU scu = null!;
        public SaturnVulkan Renderer = null!;
        public string Error = string.Empty;

        public int DisplayAddress => FramebufferBase + (drawBank ^ 1) * RAM.SIZE_VDP1_FRAMEBUFFER0;
        public int PixelBytes => (registers[0] & 1) != 0 ? 1 : 2;
        public int FrameWidth => (registers[0] & 3) == 1 ? 1024 : 512;
        public int FrameHeight => RAM.SIZE_VDP1_FRAMEBUFFER0 / (FrameWidth * PixelBytes);
        public int TVMode => registers[0] & 7;
        internal ushort EDSR => registers[8];
        internal ushort PTMR => registers[2];
        internal bool Drawing => drawing;
        public int FrameControl => registers[1];
        private int DrawAddress => FramebufferBase + drawBank * RAM.SIZE_VDP1_FRAMEBUFFER0;

        public void Reset()
        {
            Array.Clear(registers);
            new Span<byte>(RAM.VDP1_VRAM, RAM.SIZE_VDP1_VRAM).Clear();
            writes.Reset();
            Array.Fill(framebufferIndices, -1);
            framebufferWriteCount = 0;
            drawBank = 0;
            frameControlWritten = drawing = erasedAtBlank = false;
            eraseDuringDisplay = true;
            commandAddress = drawCycles = packetCount = 0;
            returnAddress = -1;
            localX = localY = userLeft = userTop = 0;
            systemX = userRight = 1023;
            systemY = userBottom = 511;
            Error = string.Empty;
        }

        // Framebuffer data lives in Vulkan. Accumulate CPU writes with byte
        // enables until the next ordered hardware operation consumes them.
        private int FlushFramebufferWrites()
        {
            if (framebufferWriteCount == 0) return 0;
            int result = Renderer.QueueVDP1Writes(framebufferWrites, framebufferWriteCount);
            if (result < 0) { Error = Renderer.ErrorContext; return result; }
            for (int i = 0; i < framebufferWriteCount; i++)
                framebufferIndices[(int)framebufferWrites[i * 3] - DrawAddress / 4] = -1;
            framebufferWriteCount = 0;
            return 0;
        }

        private void WriteFramebuffer(uint offset, int width, uint value)
        {
            int index = (int)(offset >> 2);
            int slot = framebufferIndices[index];
            if (slot < 0)
            {
                slot = framebufferWriteCount++ * 3;
                framebufferIndices[index] = slot;
                framebufferWrites[slot] = (uint)(DrawAddress / 4 + index);
                framebufferWrites[slot + 1] = framebufferWrites[slot + 2] = 0;
            }
            int shift = (int)(offset & 3) * 8;
            uint mask = width == 4 ? uint.MaxValue : ((1u << (width * 8)) - 1) << shift;
            uint raw = width switch
            {
                1 => value & 0xFF,
                2 => (value & 0xFF) << 8 | (value >> 8 & 0xFF),
                _ => value << 24 | (value & 0xFF00) << 8 | (value >> 8 & 0xFF00) | value >> 24
            };
            framebufferWrites[slot + 1] = (framebufferWrites[slot + 1] & ~mask) | ((raw << shift) & mask);
            framebufferWrites[slot + 2] |= mask;
        }

        public int VBlankIn()
        {
            int result = FlushDraws();
            if (result < 0) return result;
            result = FlushFramebufferWrites();
            if (result < 0) return result;
            // Capture display before the erase operation, which acts on the
            // displayed bank. It becomes the drawing bank on the next swap.
            return 0;
        }

        // VBE=0 erases displayed pixels after scanout. QueueFrame must have
        // captured this field before the GPU receives the erase command.
        public int EndActiveDisplay()
        {
            if (!eraseDuringDisplay || (registers[0] & 8) != 0) return 0;
            int result = Erase(DisplayAddress);
            if (result >= 0) erasedAtBlank = true;
            return result;
        }

        public int EndVBlank()
        {
            if ((registers[0] & 8) == 0 || erasedAtBlank) return 0;
            int result = FlushDraws();
            if (result < 0) return result;
            result = FlushFramebufferWrites();
            if (result < 0) return result;
            result = Erase(DisplayAddress);
            if (result >= 0) erasedAtBlank = true;
            return result;
        }

        public int FieldChange()
        {
            int result = FlushDraws();
            if (result < 0) return result;
            result = FlushFramebufferWrites();
            if (result < 0) return result;

            int mode = registers[1] & 3;
            bool automatic = (mode & 2) == 0;
            bool change = automatic || (frameControlWritten && mode == 3);
            // Latch the erase request for the new field. In manual erase-only
            // mode the current display bank remains selected and must still be
            // visible for this field. Clearing it here loses that entire field.
            eraseDuringDisplay = automatic || (frameControlWritten && mode == 2);
            if (change)
            {
                registers[9] = registers[10];
                drawing = false;
                drawBank ^= 1;
                FramebufferSwaps++;
                registers[8] = (ushort)((registers[8] >> 1) & 1);
                if (registers[2] == 2) StartDraw();
            }
            frameControlWritten = erasedAtBlank = false;
            return 0;
        }

        internal int ReadFramebufferDMA(uint offset, byte* destination, int bytes)
        {
            if (offset >= RAM.SIZE_VDP1_FRAMEBUFFER0 || bytes <= 0 ||
                (uint)bytes > RAM.SIZE_VDP1_FRAMEBUFFER0 - offset) return -2;
            int result = FlushDraws();
            if (result < 0) return result;
            result = FlushFramebufferWrites();
            if (result < 0) return result;
            result = Renderer.ReadVDP1Range(DrawAddress + (int)offset, destination, bytes);
            if (result < 0) Error = Renderer.ErrorContext;
            return result;
        }

        public int Read(uint address, int width, out uint value)
        {
            value = 0;
            uint offset = address - 0x05C00000u;
            if (width is not (1 or 2 or 4)) return -2;
            if (offset < 0x80000)
            {
                if (offset + width > RAM.SIZE_VDP1_VRAM) return -2;
                if (Debugger.MemoryWatches.VideoActive)
                {
                    int watch = Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VDP1, offset, width, false);
                    if (watch < 0) return watch;
                }
                byte* p = RAM.VDP1_VRAM;
                byte* b = p + offset;
                switch (width)
                {
                    case 1: value = *b; break;
                    case 2: value = (uint)(b[0] << 8 | b[1]); break;
                    case 4: value = (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3]; break;
                }
                return 0;
            }
            if (offset < 0xC0000)
            {
                offset -= 0x80000;
                if (offset + width > RAM.SIZE_VDP1_FRAMEBUFFER0) return -2;
                if (packetCount != 0)
                {
                    int flush = FlushDraws();
                    if (flush < 0) return flush;
                }
                int slot = framebufferIndices[offset >> 2];
                int shift = (int)(offset & 3) * 8;
                uint mask = width == 4 ? uint.MaxValue : ((1u << (width * 8)) - 1) << shift;
                uint raw;
                if (slot >= 0 && (framebufferWrites[slot + 2] & mask) == mask)
                    raw = framebufferWrites[slot + 1];
                else
                {
                    int result = FlushFramebufferWrites();
                    if (result < 0) return result;
                    result = Renderer.ReadVDP1Word(DrawAddress + (int)(offset & ~3u), out raw);
                    if (result < 0) { Error = Renderer.ErrorContext; return result; }
                }
                raw >>= shift;
                value = width switch
                {
                    1 => raw & 0xFF,
                    2 => (raw & 0xFF) << 8 | (raw >> 8 & 0xFF),
                    _ => raw << 24 | (raw & 0xFF00) << 8 | (raw >> 8 & 0xFF00) | raw >> 24
                };
                return 0;
            }
            if (offset < 0x100000 || offset >= 0x180000) return -2;
            // The register bus is 16-bit: a byte is a lane of its word, a long is two words.
            if (width == 1)
            {
                int status = Read(address & ~1u, 2, out value);
                value = (address & 1) == 0 ? value >> 8 : value & 0xFF;
                return status;
            }
            if (width == 4)
            {
                int status = Read(address, 2, out uint high);
                if (status >= 0) status = Read(address + 2, 2, out value);
                value |= high << 16;
                return status;
            }
            uint reg = offset & 0x1F;
            switch (reg)
            {
                case 0x10: case 0x12: case 0x14:
                    value = registers[reg >> 1];
                    return 0;
                case 0x16:
                    value = 0x1000u | ((uint)(registers[2] & 2) << 7) |
                        ((uint)(registers[1] & 0x1E) << 3) | (uint)(registers[0] & 0xF);
                    return 0;
                default: return -2;
            }
        }

        public int Write(uint address, int width, uint value)
        {
            uint offset = address - 0x05C00000u;
            if (width is not (1 or 2 or 4)) return -2;
            if (offset < 0x80000)
            {
                if (offset + width > RAM.SIZE_VDP1_VRAM) return -2;
                if (Debugger.MemoryWatches.VideoActive)
                {
                    int watch = Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VDP1, offset, width, true, value);
                    if (watch < 0) return watch;
                }
                if (packetCount != 0)
                {
                    int flush = FlushDraws();
                    if (flush < 0) return flush;
                }
                byte* p = RAM.VDP1_VRAM;
                byte* b = p + offset;
                switch (width)
                {
                    case 1: *b = (byte)value; break;
                    case 2: *(ushort*)b = (ushort)(value << 8 | (value >> 8 & 255)); break;
                    case 4: *(uint*)b = value << 24 | (value & 0xFF00) << 8 | (value >> 8 & 0xFF00) | value >> 24; break;
                }
                writes.Write((int)offset, value, width, true);
                return 0;
            }
            if (offset < 0xC0000)
            {
                offset -= 0x80000;
                if (offset + width > RAM.SIZE_VDP1_FRAMEBUFFER0) return -2;
                if (packetCount != 0)
                {
                    int flush = FlushDraws();
                    if (flush < 0) return flush;
                }
                WriteFramebuffer(offset, width, value);
                return 0;
            }
            if (offset < 0x100000 || offset >= 0x180000 || width != 2) return -2;
            uint reg = offset & 0x1F;
            switch (reg)
            {
                case 0x00: registers[0] = (ushort)(value & 0xF); return 0;
                case 0x02:
                    registers[1] = (ushort)(value & 0x1F);
                    frameControlWritten = true;
                    return 0;
                case 0x04:
                    registers[2] = (ushort)(value & 3);
                    if (registers[2] == 1)
                    {
                        registers[8] = (ushort)((registers[8] >> 1) & 1);
                        StartDraw();
                    }
                    return 0;
                case 0x06: registers[3] = (ushort)value; return 0;
                case 0x08: registers[4] = (ushort)(value & 0x7FFF); return 0;
                case 0x0A: registers[5] = (ushort)value; return 0;
                case 0x0C:
                    if (drawing) registers[9] = registers[10];
                    drawing = false;
                    return 0;
                // The status registers are read-only.
                case 0x10: case 0x12: case 0x14: case 0x16: return 0;
                default: return -2;
            }
        }
    }
}
