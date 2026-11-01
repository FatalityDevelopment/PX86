using MainCPU = PX86.SNESEmulator.SCPU.SCPU;

namespace PX86.SNESEmulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        private readonly byte[] linesRemaining = new byte[8];
        private readonly bool[] repeat = new bool[8];
        private readonly bool[] transfer = new bool[8];

        // Called at the beginning of the frame, before visible scanlines.
        public int InitializeHDMA(MainCPU cpu)
        {
            HDMAActive = HDMAChannels;
            HDMACompleted = 0;
            System.Array.Clear(transfer);

            if (HDMAActive == 0)
                return 0;

            cpu.runState->Count += 18;

            for (int channel = 0; channel < 8; channel++)
            {
                if ((HDMAActive & (1 << channel)) == 0)
                    continue;

                int baseIndex = channel << 4;
                dmaActive &= (byte)~(1 << channel);
                Registers[baseIndex + 8] = Registers[baseIndex + 2];
                Registers[baseIndex + 9] = Registers[baseIndex + 3];
                linesRemaining[channel] = 0;
                repeat[channel] = false;
                transfer[channel] = true;

                int result = ReloadHDMA(cpu, channel);
                if (result < 0)
                    return result;
            }

            return 0;
        }

        // Called once at the horizontal DMA point of each visible scanline.
        public int RunHDMALine(MainCPU cpu)
        {
            if (HDMAActive == 0)
                return 0;

            cpu.runState->Count += 18;

            for (int channel = 0; channel < 8; channel++)
            {
                if ((HDMAActive & (1 << channel)) == 0)
                    continue;

                int baseIndex = channel << 4;
                dmaActive &= (byte)~(1 << channel);
                byte control = Registers[baseIndex];
                int mode = control & 7;

                if (transfer[channel])
                {
                    int address = (control & 0x40) != 0
                        ? Registers[baseIndex + 5] | (Registers[baseIndex + 6] << 8)
                        : Registers[baseIndex + 8] | (Registers[baseIndex + 9] << 8);
                    uint bank = (uint)Registers[baseIndex + ((control & 0x40) != 0 ? 7 : 4)] << 16;
                    int bbus = Registers[baseIndex + 1];

                    for (int offset = 0; offset < bytesPerMode[mode]; offset++)
                    {
                        uint aAddress = bank | (uint)address;
                        uint bAddress = (uint)(0x2100 | ((bbus + pattern[(mode << 2) | offset]) & 0xFF));

                        int result = TransferByte(cpu, aAddress, bAddress, (control & 0x80) != 0);
                        if (result < 0)
                        {
                            ErrorContext = $"HDMA channel {channel}: transfer ${aAddress:X6} failed.";
                            return result;
                        }

                        address = (address + 1) & 0xFFFF;
                    }

                    if ((control & 0x40) != 0)
                    {
                        Registers[baseIndex + 5] = (byte)address;
                        Registers[baseIndex + 6] = (byte)(address >> 8);
                    }
                    else
                    {
                        Registers[baseIndex + 8] = (byte)address;
                        Registers[baseIndex + 9] = (byte)(address >> 8);
                    }
                }

                linesRemaining[channel]--;
                transfer[channel] = repeat[channel];
                Registers[baseIndex + 10] = (byte)((repeat[channel] ? 0x80 : 0) | (linesRemaining[channel] & 0x7F));

                if (linesRemaining[channel] == 0)
                {
                    int result = ReloadHDMA(cpu, channel);
                    if (result < 0)
                        return result;
                }
            }

            return 0;
        }

        // HDMA cannot reach A-bus I/O, but the access is still a bus cycle,
        // not an unsupported-hardware exception.
        private int ReadHDMATableByte(MainCPU cpu, uint address)
        {
            long before = cpu.runState->Count;
            if (bus.IsABusIO(address))
            {
                cpu.GPr[MainCPU.DMA].u8 = bus.OpenBus = 0;
                cpu.runState->Count += 8;
                return 0;
            }

            bus.DMAAccessDepth++;
            try
            {
                int result = bus.Read_SCPU(cpu, address, MainCPU.DMA, 8);
                cpu.runState->Count = before + 8;
                return result;
            }
            finally { bus.DMAAccessDepth--; }
        }

        private int ReloadHDMA(MainCPU cpu, int channel)
        {
            int baseIndex = channel << 4;
            int address = Registers[baseIndex + 8] | (Registers[baseIndex + 9] << 8);
            uint bank = (uint)Registers[baseIndex + 4] << 16;
            int result = ReadHDMATableByte(cpu, bank | (uint)address);
            if (result < 0)
            {
                ErrorContext = $"HDMA channel {channel}: line descriptor read failed at ${bank | (uint)address:X6}.";
                return result;
            }

            byte descriptor = cpu.GPr[MainCPU.DMA].u8;
            address = (address + 1) & 0xFFFF;

            if (descriptor == 0)
            {
                HDMACompleted |= (byte)(1 << channel);
                HDMAActive &= (byte)~(1 << channel);
                Registers[baseIndex + 8] = (byte)address;
                Registers[baseIndex + 9] = (byte)(address >> 8);
                Registers[baseIndex + 10] = 0;
                return 0;
            }

            linesRemaining[channel] = (byte)((descriptor & 0x7F) == 0 ? 128 : descriptor & 0x7F);
            repeat[channel] = (descriptor & 0x80) != 0;
            transfer[channel] = true;

            if ((Registers[baseIndex] & 0x40) != 0)
            {
                result = ReadHDMATableByte(cpu, bank | (uint)address);
                if (result < 0)
                    return result;

                Registers[baseIndex + 5] = cpu.GPr[MainCPU.DMA].u8;
                address = (address + 1) & 0xFFFF;
                result = ReadHDMATableByte(cpu, bank | (uint)address);
                if (result < 0)
                    return result;

                Registers[baseIndex + 6] = cpu.GPr[MainCPU.DMA].u8;
                address = (address + 1) & 0xFFFF;
            }

            Registers[baseIndex + 8] = (byte)address;
            Registers[baseIndex + 9] = (byte)(address >> 8);
            Registers[baseIndex + 10] = descriptor;
            return 0;
        }
    }
}
