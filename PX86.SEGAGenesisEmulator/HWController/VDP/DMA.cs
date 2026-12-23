using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        internal TLB tlb = null!;
        private int dmaRemaining;
        private uint dmaSource;
        private int dmaMode;
        private int dmaCycles;
        private ushort dmaFill;
        private bool dmaWaiting;
        public bool BusBlocked => dmaRemaining != 0 && dmaMode < 2;

        private void StartDMA()
        {
            dmaRemaining = Registers[19] | (Registers[20] << 8);
            if (dmaRemaining == 0)
                dmaRemaining = 0x10000;
            dmaMode = Registers[23] >> 6;
            dmaSource = (uint)(Registers[21] | (Registers[22] << 8));
            if (dmaMode < 2)
                dmaSource |= (uint)(Registers[23] & 0x7F) << 16;
            dmaWaiting = dmaMode == 2;
            dmaCycles = 0;
            status |= 2;
        }

        private int DMATransfersPerLine()
        {
            bool blank = line >= VisibleLines || (Registers[1] & 0x40) == 0;
            bool h40 = (Registers[12] & 1) != 0;
            return dmaMode switch
            {
                0 or 1 => blank ? (h40 ? 205 : 167) : (h40 ? 18 : 16),
                2 => blank ? (h40 ? 204 : 166) : (h40 ? 17 : 15),
                _ => blank ? (h40 ? 102 : 83) : (h40 ? 9 : 8)
            };
        }

        private int AdvanceDMA(int masterCycles)
        {
            if (dmaRemaining == 0 || dmaWaiting)
                return 0;
            int transfers = DMATransfersPerLine();
            // External DMA reads a word, but 64 KiB VRAM accepts one byte per access slot.
            // CRAM and VSRAM accept an entire word per slot.
            int transferCycles = dmaMode < 2 && (code & 0x0F) == 1 ? ScanlineCycles * 2 : ScanlineCycles;
            dmaCycles += masterCycles * transfers;
            // The transfers are the VDP's accesses, not the CPU's that is running.
            int accessor = Debugger.MemoryWatches.Cpu;
            Debugger.MemoryWatches.Cpu = -1;
            while (dmaCycles >= transferCycles && dmaRemaining != 0)
            {
                dmaCycles -= transferCycles;
                switch (dmaMode)
                {
                    case 0:
                    case 1:
                    {
                        int result = tlb.TLB_Read(dmaSource << 1, 16, out uint data);
                        if (result >= 0)
                            result = WriteData((ushort)data);
                        if (result < 0)
                        {
                            Debugger.MemoryWatches.Cpu = accessor;
                            return result;
                        }
                        dmaSource = (dmaSource & 0x7F0000) | ((dmaSource + 1) & 0xFFFF);
                        break;
                    }
                    case 2:
                        if (Debugger.MemoryWatches.VideoActive)
                            Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VRAM, (uint)(address ^ 1), 1, true, (uint)(dmaFill >> 8));
                        RAM.VRAM[address ^ 1] = (byte)(dmaFill >> 8);
                        WriteGPU(address ^ 1, (byte)(dmaFill >> 8));
                        WriteSpriteAttribute(address ^ 1, (byte)(dmaFill >> 8));
                        address += Registers[15];
                        break;
                    case 3:
                        if (Debugger.MemoryWatches.VideoActive)
                        {
                            Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VRAM, (ushort)dmaSource, 1, false);
                            Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VRAM, address, 1, true, RAM.VRAM[(ushort)dmaSource]);
                        }
                        RAM.VRAM[address] = RAM.VRAM[(ushort)dmaSource];
                        WriteGPU(address, RAM.VRAM[address]);
                        WriteSpriteAttribute(address, RAM.VRAM[address]);
                        address += Registers[15];
                        dmaSource = (dmaSource + 1) & 0xFFFF;
                        break;
                }
                dmaRemaining--;
                Registers[19] = (byte)dmaRemaining;
                Registers[20] = (byte)(dmaRemaining >> 8);
                Registers[21] = (byte)dmaSource;
                Registers[22] = (byte)(dmaSource >> 8);
                if (dmaMode < 2)
                    Registers[23] = (byte)(dmaSource >> 16);
            }
            Debugger.MemoryWatches.Cpu = accessor;
            if (dmaRemaining == 0)
            {
                status &= 0xFFFD;
                dmaCycles = 0;
                code &= 0x1F;
            }
            return 0;
        }
    }
}
