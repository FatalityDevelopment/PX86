using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        private const int SpriteAttributeGPUBase = 0x100F4;
        private const int ScrollGPUBase = SpriteAttributeGPUBase + 80 * 4;
        public const int GPUBytes = ScrollGPUBase + 8;
        private ushort lineHScrollA, lineHScrollB, lineVScrollA, lineVScrollB;

        private void LatchLineScroll()
        {
            int mode = Registers[11] & 3;
            int row = mode == 3 ? line : mode == 2 ? line & ~7 : mode == 1 ? line & 7 : 0;
            int address = ((Registers[13] & 63) << 10) + row * 4;
            lineHScrollA = (ushort)(RAM.VRAM[address & 0xFFFF] << 8 | RAM.VRAM[(address + 1) & 0xFFFF]);
            lineHScrollB = (ushort)(RAM.VRAM[(address + 2) & 0xFFFF] << 8 | RAM.VRAM[(address + 3) & 0xFFFF]);
            lineVScrollA = (ushort)(RAM.VSRAM[0] << 8 | RAM.VSRAM[1]);
            lineVScrollB = (ushort)(RAM.VSRAM[2] << 8 | RAM.VSRAM[3]);
            WriteLineScrollGPU();
        }

        private void WriteLineScrollGPU()
        {
            WriteGPU(ScrollGPUBase, (byte)(lineHScrollA >> 8));
            WriteGPU(ScrollGPUBase + 1, (byte)lineHScrollA);
            WriteGPU(ScrollGPUBase + 2, (byte)(lineHScrollB >> 8));
            WriteGPU(ScrollGPUBase + 3, (byte)lineHScrollB);
            WriteGPU(ScrollGPUBase + 4, (byte)(lineVScrollA >> 8));
            WriteGPU(ScrollGPUBase + 5, (byte)lineVScrollA);
            WriteGPU(ScrollGPUBase + 6, (byte)(lineVScrollB >> 8));
            WriteGPU(ScrollGPUBase + 7, (byte)lineVScrollB);
        }
        public const int CommandCapacity = 0x40000;
        public readonly record struct GPUCommand(uint Address, uint Value);
        public Action? FrameReady;
        private readonly uint[] gpuWords = new uint[GPUBytes / 4];
        private readonly bool[] dirty = new bool[GPUBytes / 4];
        private readonly int[] dirtyWords = new int[GPUBytes / 4];
        private readonly GPUCommand[] commands = new GPUCommand[CommandCapacity];
        private int dirtyWordCount;
        private int commandCount;

        private void ResetGPU()
        {
            Array.Clear(gpuWords);
            Array.Clear(dirty);
            dirtyWordCount = 0;
            commandCount = 0;
            commands[commandCount++] = new GPUCommand(uint.MaxValue, 0);
            WriteGPU(0x100F0, pal ? (byte)1 : (byte)0);
        }

        private void WriteGPU(int address, byte value)
        {
            int word = address >> 2;
            int shift = (address & 3) * 8;
            uint updated = (gpuWords[word] & ~(255u << shift)) | ((uint)value << shift);
            if (updated == gpuWords[word])
                return;
            gpuWords[word] = updated;
            if (dirty[word])
                return;
            dirty[word] = true;
            dirtyWords[dirtyWordCount++] = word;
        }

        private void RecordLine(int scanline)
        {
            // The Vulkan buffer persists. Record only dirty words preceding this line.
            Array.Sort(dirtyWords, 0, dirtyWordCount);
            for (int i = 0; i < dirtyWordCount; i++)
            {
                int word = dirtyWords[i];
                commands[commandCount++] = new GPUCommand((uint)(word * 4), gpuWords[word]);
                dirty[word] = false;
            }
            dirtyWordCount = 0;
            commands[commandCount++] = new GPUCommand(0x80000000u, (uint)((320 << 16) | scanline));
        }

        public int TakeFrame(GPUCommand[] destination, int offset)
        {
            Array.Copy(commands, 0, destination, offset, commandCount);
            int next = offset + commandCount;
            commandCount = 0;
            return next;
        }

        internal void RestoreGPU()
        {
            ResetGPU();
            WriteGPU(0x100F1, (byte)((status >> 4) & 1));
            for (int i = 0; i < RAM.SIZE_VRAM; i++)
                WriteGPU(i, RAM.VRAM[i]);
            for (int i = 0; i < RAM.SIZE_CRAM; i++)
                WriteGPU(0x10000 + i, RAM.CRAM[i]);
            for (int i = 0; i < RAM.SIZE_VSRAM; i++)
                WriteGPU(0x10080 + i, RAM.VSRAM[i]);
            for (int i = 0; i < Registers.Length; i++)
                WriteGPU(0x100D0 + i, Registers[i]);
            for (int i = 0; i < spriteAttributes.Length; i++)
                WriteGPU(SpriteAttributeGPUBase + i, spriteAttributes[i]);
            WriteLineScrollGPU();
        }
    }
}
