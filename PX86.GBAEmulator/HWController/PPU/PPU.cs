using PX86.GBAEmulator.Memory;
using MainCPU = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        private readonly Bus bus;
        private int line;
        private int dot;

        public const int ScreenWidth = 240;
        public const int ScreenHeight = 160;
        public const int LineCycles = 1232;
        public const int FrameCycles = LineCycles * 228;
        // A frame for the renderer: every line's registers, palette and OAM, the sprites on each line, then
        // the VRAM pages each line shows. A page is stored again only when its bytes have changed.
        public const int LineStride = 0x880;
        private const int PageSize = 0x1000;
        private const int LinePages = 0x18000 / PageSize;
        private const int PageTableOffset = LineStride * ScreenHeight;
        private const int SpriteMaskOffset = PageTableOffset + ScreenHeight * LinePages * 4;
        private const int SpriteMaskStride = 16;
        public const int PagesOffset = SpriteMaskOffset + ScreenHeight * SpriteMaskStride;
        public const int FrameStateBytes = PagesOffset + ScreenHeight * LinePages * PageSize;

        public byte[] FrameState = new byte[FrameStateBytes];
        private int storedPages;
        public int UsedFrameBytes => PagesOffset + storedPages * PageSize;
        public readonly int[] ReferenceX = new int[2];
        public readonly int[] ReferenceY = new int[2];
        public Action? FrameReady;
        public ulong Frames;
        public int CyclesToEvent => (dot < 960 ? 960 : LineCycles) - dot;

        public PPU(Bus memory)
        {
            bus = memory;
        }

        public void Reset()
        {
            line = 0;
            dot = 0;
            Frames = 0;
            Array.Clear(ReferenceX);
            Array.Clear(ReferenceY);
            Array.Clear(FrameState);
            storedPages = 0;
            bus.Registers[0] = 0x80;
            Compare();
        }

        public void WriteReference(int offset)
        {
            int channel = offset >= 0x38 ? 1 : 0;
            int baseOffset = channel == 0 ? 0x28 : 0x38;
            int component = (offset - baseOffset) / 4;
            if (component > 1)
                return;

            int value = (int)(bus.ReadRegister32(baseOffset + component * 4) << 4) >> 4;
            if (component == 0)
                ReferenceX[channel] = value;
            else
                ReferenceY[channel] = value;
        }

        public void ResetRegisters()
        {
            // RegisterRamReset initializes both affine backgrounds to identity.
            // It changes display registers, not the running LCD beam or frame clock.
            byte status = (byte)(bus.Registers[4] & 3);
            Array.Clear(bus.Registers, 0, 0x60);
            bus.Registers[0] = 0x80;
            bus.Registers[4] = status;
            bus.Registers[0x21] = 1;
            bus.Registers[0x27] = 1;
            bus.Registers[0x31] = 1;
            bus.Registers[0x37] = 1;
            Array.Clear(ReferenceX);
            Array.Clear(ReferenceY);
            Compare();
        }

        private void Compare()
        {
            bool previous = (bus.Registers[4] & 4) != 0;
            bool match = line == bus.Registers[5];
            bus.Registers[4] = (byte)((bus.Registers[4] & ~4) | (match ? 4 : 0));
            bus.Registers[6] = (byte)line;

            if (match && !previous && (bus.Registers[4] & 32) != 0)
                bus.cpuio.Request(2);
        }

        private void StoreMemory(byte* frame, int row, byte* palette, byte* oam, byte* vram)
        {
            byte* state = frame + row * LineStride;
            Buffer.MemoryCopy(palette, state + 0x80, 0x400, 0x400);
            Buffer.MemoryCopy(oam, state + 0x480, 0x400, 0x400);

            uint* masks = (uint*)(frame + SpriteMaskOffset + row * SpriteMaskStride);
            for (int n = 0; n < 4; n++) masks[n] = 0;
            ushort* attributes = (ushort*)oam;
            for (int i = 0; i < 128; i++)
            {
                int at0 = attributes[i * 4], at1 = attributes[i * 4 + 1];
                bool affine = (at0 & 256) != 0;
                if ((!affine && (at0 & 512) != 0) || (at0 >> 14) == 3) continue;
                int size = at1 >> 14;
                int height = (at0 >> 14) switch
                {
                    0 => 8 << size,
                    1 => size < 2 ? 8 : 16 << (size - 2),
                    _ => size == 0 ? 16 : size == 1 ? 32 : size == 2 ? 32 : 64
                };
                if (affine && (at0 & 512) != 0) height *= 2;
                if (((row - (at0 & 255)) & 255) < height)
                    masks[i >> 5] |= 1u << (i & 31);
            }

            if (row == 0)
                storedPages = 0;
            uint* pages = (uint*)(frame + PageTableOffset) + row * LinePages;
            for (int page = 0; page < LinePages; page++, vram += PageSize)
            {
                if (row != 0)
                {
                    uint previous = pages[page - LinePages];
                    if (new ReadOnlySpan<byte>(vram, PageSize).SequenceEqual(new ReadOnlySpan<byte>(frame + PagesOffset + previous * PageSize, PageSize)))
                    {
                        pages[page] = previous;
                        continue;
                    }
                }
                Buffer.MemoryCopy(vram, frame + PagesOffset + storedPages * PageSize, PageSize, PageSize);
                pages[page] = (uint)storedPages++;
            }
        }

        public void Advance(MainCPU cpu, int cycles)
        {
            dot += cycles;
            if (dot == 960)
            {
                if (line < ScreenHeight)
                {
                    int offset = line * LineStride;
                    Buffer.BlockCopy(bus.Registers, 0, FrameState, offset, 0x60);
                    Buffer.BlockCopy(ReferenceX, 0, FrameState, offset + 0x60, 8);
                    Buffer.BlockCopy(ReferenceY, 0, FrameState, offset + 0x68, 8);
                    fixed (byte* frame = FrameState)
                        StoreMemory(frame, line, RAM.Palette, RAM.OAM, RAM.VRAM);

                    for (int i = 0; i < 2; i++)
                    {
                        ReferenceX[i] += (short)bus.ReadRegister16(0x22 + i * 16);
                        ReferenceY[i] += (short)bus.ReadRegister16(0x26 + i * 16);
                    }

                    bus.dmac.Trigger(cpu, 2);
                }

                bus.Registers[4] |= 2;
                if ((bus.Registers[4] & 16) != 0)
                    bus.cpuio.Request(1);
            }

            if (dot >= LineCycles)
            {
                dot -= LineCycles;
                line++;
                bus.Registers[4] &= 0xfd;

                if (line == ScreenHeight)
                {
                    bus.Registers[4] |= 1;
                    Frames++;
                    if ((bus.Registers[4] & 8) != 0)
                        bus.cpuio.Request(0);

                    FrameReady?.Invoke();
                    bus.dmac.Trigger(cpu, 1);
                }

                if (line == 227)
                    bus.Registers[4] &= 0xfe;

                if (line == 228)
                {
                    line = 0;
                    WriteReference(0x28);
                    WriteReference(0x2c);
                    WriteReference(0x38);
                    WriteReference(0x3c);
                    bus.controllers.SyncPads();
                    bus.controllers.CheckIRQ();
                    if (bus.cpuio.Pending != 0)
                        cpu.runState->Stopped = false;
                }

                Compare();
            }

            if (bus.dmac.HasPending)
                bus.dmac.Run(cpu);
        }
    }
}
