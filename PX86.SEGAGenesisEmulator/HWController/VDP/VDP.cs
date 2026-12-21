using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        public void Reset(bool pal)
        {
            this.pal = pal;
            Array.Clear(Registers);
            new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).Clear();
            new Span<byte>(RAM.CRAM, RAM.SIZE_CRAM).Clear();
            new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM).Clear();
            address = 0;
            code = 0;
            commandPending = false;
            readBuffer = 0;
            latchedHV = 0;
            Array.Clear(spriteAttributes);
            status = (ushort)(0x200 | (pal ? 1 : 0));
            verticalInterrupt = false;
            horizontalInterrupt = false;
            line = 0;
            lineCycles = 0;
            horizontalCounter = 0;
            Frames = 0;
            dmaRemaining = dmaMode = dmaCycles = 0;
            dmaSource = 0;
            dmaFill = 0;
            dmaWaiting = false;
            ResetGPU();
            SynchronizedCount = 0;
            UpdateNextEvent();
        }

        public void AcknowledgeInterrupt(int level)
        {
            if (level == 6)
            {
                verticalInterrupt = false;
                status &= 0xFF7F;
            }
            else if (level == 4)
                horizontalInterrupt = false;
        }
    }
}
