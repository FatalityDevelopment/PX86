using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPU
    {
        private readonly TLB tlb;
        private readonly Channel[] channels = new Channel[16];
        private readonly Capture[] captures = new Capture[2];
        private ushort control, bias;
        private bool speakerEnabled;
        private int outputCycles;
        private uint activeChannels;
        private const uint ChannelMask = 0xFF7F837F;
        public short Left, Right;
        public uint ErrorAddress;

        public SPU(TLB tlb) { this.tlb = tlb; }

        public void Reset()
        {
            Array.Clear(channels);
            Array.Clear(captures);
            control = bias = 0;
            speakerEnabled = true;
            outputCycles = 0;
            activeChannels = 0;
            Left = Right = 0;
            ErrorAddress = 0;
        }

        public void SetPower(bool value)
        {
            speakerEnabled = value;
        }

        public uint Read(uint address)
        {
            if (address < 0x500)
                return (address & 15) == 0 ? channels[(address - 0x400) >> 4].Control : 0;
            return address switch
            {
                0x500 => control,
                0x504 => bias,
                0x508 => (uint)(captures[0].Control | (captures[1].Control << 8)),
                0x510 => captures[0].Destination,
                0x518 => captures[1].Destination,
                _ => 0 // Capture lengths are write-only.
            };
        }

        public void Write(uint address, uint data, uint mask)
        {
            // SOUNDBIAS controls the DAC independently of channel power.
            if (address == 0x504)
            {
                bias = (ushort)(((bias & ~mask) | data) & 0x3FF);
                return;
            }
            if (address < 0x500)
            {
                int index = (int)((address - 0x400) >> 4);
                ref Channel c = ref channels[index];
                switch (address & 15)
                {
                    case 0:
                        uint old = c.Control;
                        c.Control = ((old & ~mask) | data) & ChannelMask;
                        if ((old & 0x80000000) == 0 && (c.Control & 0x80000000) != 0)
                        {
                            c.Offset = c.Phase = c.Sample = c.StepIndex = 0;
                            c.Noise = 0x7FFF;
                            c.HeaderPending = true;
                            c.LoopValid = false;
                            c.Remaining = 2 * (65536 - c.Timer);
                        }
                        else if ((c.Control & 0x80000000) == 0) c.Sample = 0;
                        if ((c.Control & 0x80000000) != 0) activeChannels |= 1u << index;
                        else activeChannels &= ~(1u << index);
                        break;
                    case 4: c.Source = ((c.Source & ~mask) | data) & 0x07FFFFFC; break;
                    case 8:
                        uint word = ((uint)c.Loop << 16) | c.Timer;
                        word = (word & ~mask) | data;
                        c.Timer = (ushort)word;
                        c.Loop = (ushort)(word >> 16);
                        break;
                    case 12: c.Length = ((c.Length & ~mask) | data) & 0x003FFFFF; break;
                }
                return;
            }
            switch (address)
            {
                case 0x500: control = (ushort)(((control & ~mask) | data) & 0xBF7F); break;
                case 0x508:
                    for (int i = 0; i < 2; i++)
                    {
                        if ((mask & (0xFFu << (i * 8))) == 0) continue;
                        ref Capture c = ref captures[i];
                        byte old = c.Control;
                        c.Control = (byte)((data >> (i * 8)) & 0x8F);
                        if ((old & 0x80) == 0 && (c.Control & 0x80) != 0)
                        {
                            c.Offset = 0;
                            c.Remaining = 2 * (65536 - channels[i * 2 + 1].Timer);
                        }
                    }
                    break;
                case 0x510: case 0x518:
                    ref Capture destination = ref captures[(address - 0x510) >> 3];
                    destination.Destination = ((destination.Destination & ~mask) | data) & 0x07FFFFFC;
                    break;
                case 0x514: case 0x51C:
                    ref Capture length = ref captures[(address - 0x514) >> 3];
                    length.Length = (ushort)((length.Length & ~mask) | data);
                    break;
            }
        }
    }
}
