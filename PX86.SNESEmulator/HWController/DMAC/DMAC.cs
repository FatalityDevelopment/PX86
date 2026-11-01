using PX86.SNESEmulator.Memory;
using MainCPU = PX86.SNESEmulator.SCPU.SCPU;

namespace PX86.SNESEmulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        // $4300-$437F: eight consecutive 16-byte channel register blocks.
        public readonly byte[] Registers = new byte[0x80];
        public byte HDMAChannels;
        public byte HDMAActive;
        public byte HDMACompleted;
        public string ErrorContext = string.Empty;

        private readonly Bus bus;
        private byte dmaActive;
        private static readonly byte[] pattern =
        {
            0, 0, 0, 0, // Mode 0
            0, 1, 0, 1, // Mode 1
            0, 0, 0, 0, // Mode 2
            0, 0, 1, 1, // Mode 3
            0, 1, 2, 3, // Mode 4
            0, 1, 0, 1, // Mode 5
            0, 0, 0, 0, // Mode 6
            0, 0, 1, 1  // Mode 7
        };
        private static readonly byte[] bytesPerMode = { 1, 2, 2, 4, 4, 4, 2, 4 };

        public DMAC(Bus memory)
        {
            bus = memory;
        }

        public void Reset()
        {
            System.Array.Clear(Registers);
            HDMAChannels = 0;
            HDMAActive = 0;
            HDMACompleted = 0;
            dmaActive = 0;
            System.Array.Clear(linesRemaining);
            System.Array.Clear(repeat);
            System.Array.Clear(transfer);
            ErrorContext = string.Empty;
        }

        public byte ReadRegister(ushort address)
        {
            int index = address - 0x4300;
            int slot = index & 15;

            if (slot == 15)
                slot = 11;

            return Registers[(index & 0x70) | slot];
        }

        public void WriteRegister(ushort address, byte value)
        {
            int index = address - 0x4300;
            int slot = index & 15;

            if (slot == 15)
                slot = 11;

            Registers[(index & 0x70) | slot] = value;
            if (slot == 10)
            {
                int channel = index >> 4;
                linesRemaining[channel] = (byte)((value & 0x7F) == 0 ? 128 : value & 0x7F);
                repeat[channel] = (value & 0x80) != 0;
            }
        }

        // Writing MDMAEN immediately runs the selected channels, in ascending order.
        // DMA stalls the main CPU; the transfer is not a new thread or a CPU instruction.
        public int StartDMA(MainCPU cpu, byte enabled)
        {
            ErrorContext = string.Empty;

            if (enabled == 0) return 0;
            dmaActive = enabled;
            cpu.runState->Count += 8 - (cpu.runState->Count & 7);
            cpu.runState->Count += 8;
            int synchronization = bus.SynchronizeDevices(cpu);
            if (synchronization < 0) return synchronization;

            for (int channel = 0; channel < 8; channel++)
            {
                if ((dmaActive & (1 << channel)) == 0)
                    continue;

                int result = TransferChannel(cpu, channel);
                if (result < 0)
                    return result;
                dmaActive &= (byte)~(1 << channel);
            }

            return 0;
        }

        private int TransferChannel(MainCPU cpu, int channel)
        {
            int baseIndex = channel << 4;
            byte control = Registers[baseIndex];
            int mode = control & 7;
            int count = Registers[baseIndex + 5] | (Registers[baseIndex + 6] << 8);
            int address = Registers[baseIndex + 2] | (Registers[baseIndex + 3] << 8);
            uint bank = (uint)Registers[baseIndex + 4] << 16;
            int bbus = Registers[baseIndex + 1];
            bool reverse = (control & 0x80) != 0;
            int adjustment = (control & 0x08) != 0 ? 0 : (control & 0x10) != 0 ? -1 : 1;

            if (count == 0)
                count = 0x10000;

            // Channel setup costs 8 master clocks, independent of the transfer length.
            cpu.runState->Count += 8;

            for (int transferred = 0; transferred < count && (dmaActive & (1 << channel)) != 0; transferred++)
            {
                uint aAddress = bank | (uint)address;
                uint bAddress = (uint)(0x2100 | ((bbus + pattern[(mode << 2) | (transferred & 3)]) & 0xFF));

                // A-bus I/O is not accessible to DMA. It responds as open bus
                // (or ignores writes); this is not an unsupported-hardware error.
                int result = TransferByte(cpu, aAddress, bAddress, reverse);
                if (result < 0)
                {
                    ErrorContext = $"DMA channel {channel}: transfer ${aAddress:X6} {(reverse ? "<-" : "->")} ${bAddress:X4} failed.";
                    return result;
                }

                address = (address + adjustment) & 0xFFFF;
                Registers[baseIndex + 2] = (byte)address;
                Registers[baseIndex + 3] = (byte)(address >> 8);
                Registers[baseIndex + 5] = (byte)(count - transferred - 1);
                Registers[baseIndex + 6] = (byte)((count - transferred - 1) >> 8);
                result = bus.SynchronizeDevices(cpu);
                if (result < 0) return result;
            }

            return 0;
        }

        private int TransferByte(MainCPU cpu, uint aAddress, uint bAddress, bool reverse)
        {
            int result;
            bus.DMAAccessDepth++;
            try { result = TransferByteCore(cpu, aAddress, bAddress, reverse); }
            finally { bus.DMAAccessDepth--; }
            return result;
        }

        private int TransferByteCore(MainCPU cpu, uint aAddress, uint bAddress, bool reverse)
        {
            long before = cpu.runState->Count;
            int result;
            bool validB = bAddress != 0x2180 ||
                ((aAddress & 0xFE0000) != 0x7E0000 && (aAddress & 0x40E000) != 0);

            if (reverse)
            {
                if (validB)
                    result = bus.Read_SCPU(cpu, bAddress, MainCPU.DMA, 8);
                else
                {
                    cpu.GPr[MainCPU.DMA].u8 = bus.OpenBus = 0;
                    result = 0;
                }
                if (result < 0)
                    return result;

                if (bus.IsABusIO(aAddress))
                    result = 0;
                else
                    result = bus.Write_SCPU(cpu, aAddress, MainCPU.DMA, 8);
            }
            else
            {
                if (bus.IsABusIO(aAddress))
                {
                    cpu.GPr[MainCPU.DMA].u8 = bus.OpenBus = 0;
                }
                else
                {
                    result = bus.Read_SCPU(cpu, aAddress, MainCPU.DMA, 8);
                    if (result < 0)
                        return result;
                }

                result = validB ? bus.Write_SCPU(cpu, bAddress, MainCPU.DMA, 8) : 0;
            }

            if (result < 0)
                return result;

            // DMA transfers consume eight master clocks per byte, not two CPU bus accesses.
            cpu.runState->Count = before + 8;
            return 0;
        }
    }
}
