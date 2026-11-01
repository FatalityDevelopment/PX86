using PX86.GBAEmulator.Memory;
using MainCPU = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        private readonly Bus bus;
        private readonly uint[] source = new uint[4];
        private readonly uint[] destination = new uint[4];
        private readonly bool[] pending = new bool[4];
        private readonly int[] remaining = new int[4];
        private readonly int[] transferControl = new int[4];
        private readonly int[] transferBits = new int[4];
        private readonly int[] sourceStep = new int[4];
        private readonly int[] destinationStep = new int[4];
        private bool active;
        public bool HasPending;

        public DMAC(Bus memory)
        {
            bus = memory;
        }

        public void Reset()
        {
            Array.Clear(source);
            Array.Clear(destination);
            Array.Clear(pending);
            Array.Clear(remaining);
            Array.Clear(transferControl);
            Array.Clear(transferBits);
            Array.Clear(sourceStep);
            Array.Clear(destinationStep);
            active = false;
            HasPending = false;
        }

        public void Control(MainCPU cpu, int channel, byte previous)
        {
            int offset = 0xb0 + channel * 12;
            int control = bus.ReadRegister16(offset + 10);
            if ((control & 0x8000) == 0 || (previous & 128) != 0)
                return;

            source[channel] = bus.ReadRegister32(offset) & (channel == 0 ? 0x07ffffffu : 0x0fffffffu);
            destination[channel] = bus.ReadRegister32(offset + 4) & (channel == 3 ? 0x0fffffffu : 0x07ffffffu);

            if ((control & 0x3000) == 0)
            {
                pending[channel] = true;
                HasPending = true;
                Run(cpu);
            }
        }

        public void Trigger(MainCPU cpu, int timing)
        {
            for (int channel = 0; channel < 4; channel++)
            {
                int control = bus.ReadRegister16(0xba + channel * 12);
                if (remaining[channel] == 0 && (control & 0x8000) != 0 && ((control >> 12) & 3) == timing)
                {
                    pending[channel] = true;
                    HasPending = true;
                }
            }

            // The bus services requests after the current hardware event completes.
        }

        public void RequestFIFO(int fifo)
        {
            for (int channel = 1; channel <= 2; channel++)
            {
                int control = bus.ReadRegister16(0xba + channel * 12);
                if (remaining[channel] == 0 && (control & 0xb000) == 0xb000 && (destination[channel] & ~3u) == 0x040000a0u + (uint)fifo * 4)
                {
                    pending[channel] = true;
                    HasPending = true;
                }
            }
        }

        public void Run(MainCPU cpu)
        {
            if (active || !HasPending)
                return;

            active = true;
            uint scratch = cpu.GPr[MainCPU.DMA].u32;
            int previousChannel = -1;

            while (true)
            {
                int channel = 0;
                while (channel < 4 && remaining[channel] == 0 && !pending[channel])
                    channel++;
                if (channel == 4)
                    break;

                int offset = 0xb0 + channel * 12;
                if (remaining[channel] == 0)
                {
                    pending[channel] = false;
                    int requested = bus.ReadRegister16(offset + 10);
                    if ((requested & 0x8000) == 0)
                        continue;

                    transferControl[channel] = requested;
                    bool sound = channel is 1 or 2 && (requested & 0x3000) == 0x3000;
                    int count = sound ? 4 : bus.ReadRegister16(offset + 8) & (channel == 3 ? 0xffff : 0x3fff);
                    remaining[channel] = count == 0 ? (channel == 3 ? 0x10000 : 0x4000) : count;
                    int alignment = sound || (requested & 0x400) != 0 ? 4 : 2;
                    source[channel] &= (uint)-alignment;
                    destination[channel] &= (uint)-alignment;
                    if (channel == 3 && alignment == 2 && bus.cartridge.IsEEPROM(destination[channel]))
                        bus.cartridge.BeginEEPROMTransfer(remaining[channel]);

                    transferBits[channel] = alignment * 8;
                    sourceStep[channel] = ((requested >> 7) & 3) switch
                    {
                        0 => alignment,
                        1 => -alignment,
                        _ => 0
                    };
                    destinationStep[channel] = sound ? 0 : ((requested >> 5) & 3) switch
                    {
                        0 or 3 => alignment,
                        1 => -alignment,
                        _ => 0
                    };

                    cpu.runState->Count += 2;
                    previousChannel = -1;
                }

                int control = transferControl[channel];
                int bits = transferBits[channel];
                bool sequential = previousChannel == channel;
                bus.Read_CPU(cpu, source[channel], MainCPU.DMA, bits, sequential);
                bus.Write_CPU(cpu, destination[channel], MainCPU.DMA, bits, sequential);
                source[channel] += (uint)sourceStep[channel];
                destination[channel] += (uint)destinationStep[channel];
                previousChannel = channel;
                bus.Advance(cpu);
                if (--remaining[channel] != 0)
                    continue;

                if ((control & 0x4000) != 0)
                    bus.cpuio.Request(8 + channel);

                // FIFO timing forces a four-word burst, but it does not force repeat.
                // Without bit 9 the channel must disarm after the burst so the
                // game's DMA IRQ handler can program the next audio buffer.
                if ((control & 0x200) == 0 || (control & 0x3000) == 0)
                {
                    bus.Registers[offset + 11] &= 0x7f;
                }
                else if ((control & 0x60) == 0x60)
                {
                    destination[channel] = bus.ReadRegister32(offset + 4) & (channel == 3 ? 0x0fffffffu : 0x07ffffffu);
                }
            }

            cpu.GPr[MainCPU.DMA].u32 = scratch;
            HasPending = false;
            active = false;
        }
    }
}
