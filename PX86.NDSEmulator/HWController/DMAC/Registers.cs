using System;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class DMAC
    {
        private readonly TLB tlb;
        private readonly CPUIO cpuio;
        private readonly bool isARM9;
        public readonly uint[] Source = new uint[4];
        public readonly uint[] Destination = new uint[4];
        public readonly uint[] Control = new uint[4];
        private readonly uint[] source = new uint[4];
        private readonly uint[] destination = new uint[4];
        private readonly uint[] remaining = new uint[4];
        private uint pendingMask;
        public bool CPUBlocked => pendingMask != 0;
        private readonly int[] geometryBurst = new int[4];
        private int stalledChannel = -1;
        public bool BusStalled => stalledChannel >= 0;
        private readonly uint[] enablePC = new uint[4];
        private readonly uint[] enableControl = new uint[4];
        private readonly uint[] initialSource = new uint[4];
        private readonly uint[] initialDestination = new uint[4];
        public int ErrorChannel = -1;
        public uint ErrorSource, ErrorDestination;
        public string LastError = string.Empty;

        public DMAC(TLB tlb, CPUIO cpuio, bool isARM9)
        {
            this.tlb = tlb;
            this.cpuio = cpuio;
            this.isARM9 = isARM9;
        }

        public void Reset()
        {
            Array.Clear(Source);
            Array.Clear(Destination);
            Array.Clear(Control);
            Array.Clear(source);
            Array.Clear(destination);
            Array.Clear(remaining);
            pendingMask = 0;
            Array.Clear(geometryBurst);
            stalledChannel = -1;
            Array.Clear(enablePC);
            Array.Clear(enableControl);
            Array.Clear(initialSource);
            Array.Clear(initialDestination);
            ErrorSource = ErrorDestination = 0;
            LastError = string.Empty;
            ErrorChannel = -1;
        }

        private uint CountMask(int channel) => isARM9 ? 0x1FFFFFu : channel == 3 ? 0xFFFFu : 0x3FFFu;
        private int Timing(uint control) => isARM9 ? (int)((control >> 27) & 7) : (int)((control >> 28) & 3);

        public uint Read(uint address)
        {
            int index = (int)((address - 0xB0) / 12);
            return ((address - 0xB0) % 12) switch
            {
                0 => Source[index], 4 => Destination[index], _ => Control[index]
            };
        }

        public void Write(uint address, uint data, uint mask, uint pc)
        {
            int channel = (int)((address - 0xB0) / 12);
            uint sourceMask = isARM9 || channel != 0 ? 0x0FFFFFFFu : 0x07FFFFFFu;
            uint destMask = isARM9 || channel == 3 ? 0x0FFFFFFFu : 0x07FFFFFFu;
            switch ((address - 0xB0) % 12)
            {
                case 0: Source[channel] = ((Source[channel] & ~mask) | data) & sourceMask; return;
                case 4: Destination[channel] = ((Destination[channel] & ~mask) | data) & destMask; return;
            }
            uint old = Control[channel];
            Control[channel] = ((old & ~mask) | data) & (isARM9 ? uint.MaxValue : 0xF7E00000u | CountMask(channel));
            uint control = Control[channel];
            if ((control & 0x80000000u) == 0)
            {
                pendingMask &= ~(1u << channel);
                remaining[channel] = 0;
                geometryBurst[channel] = 0;
                if (stalledChannel == channel) stalledChannel = -1;
                return;
            }
            if ((old & 0x80000000u) != 0) return;
            uint align = (control & 0x04000000) != 0 ? 3u : 1u;
            source[channel] = initialSource[channel] = Source[channel] & ~align;
            destination[channel] = initialDestination[channel] = Destination[channel] & ~align;
            enablePC[channel] = pc;
            enableControl[channel] = control;
            remaining[channel] = 0;
            geometryBurst[channel] = 0;
            if (Timing(control) == 0) pendingMask |= 1u << channel;
        }

        public void Trigger(int timing)
        {
            for (int channel = 0; channel < 4; channel++)
                if ((Control[channel] & 0x80000000u) != 0 && Timing(Control[channel]) == timing)
                {
                    if (isARM9 && timing == 7 && (pendingMask & (1u << channel)) == 0) geometryBurst[channel] = 112;
                    pendingMask |= 1u << channel;
                }
        }
    }
}
