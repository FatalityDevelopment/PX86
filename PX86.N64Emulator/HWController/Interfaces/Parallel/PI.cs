using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PI
    {
        private readonly Bus bus;
        public readonly uint[] Registers = new uint[13];
        private uint remaining;
        private bool toCartridge;
        private long phase;
        public bool Running => remaining != 0;
        public string ErrorMessage = string.Empty;

        public PI(Bus memory)
        {
            bus = memory;
        }

        public void Reset()
        {
            Array.Clear(Registers);
            remaining = 0;
            phase = 0;
            ErrorMessage = string.Empty;
        }

        public uint Read(uint address)
        {
            uint index = (address & 0xffff) >> 2;
            return index < Registers.Length ? Registers[index] : 0;
        }

        public void Write(uint address, uint value)
        {
            uint index = (address & 0xffff) >> 2;
            if (index >= Registers.Length)
                return;
            if (index == 4)
            {
                if ((value & 1) != 0)
                {
                    remaining = 0;
                    phase = 0;
                    Registers[4] = 0;
                }
                if ((value & 2) != 0)
                {
                    Registers[4] &= ~8u;
                    bus.mi.Pending &= ~MI.PI;
                }
                return;
            }
            if ((Registers[4] & 1) != 0)
            {
                Registers[4] |= 4;
                return;
            }

            Registers[index] = value & (index switch
            {
                0 => 0x00fffffe,
                1 => 0xfffffffe,
                2 or 3 => 0x00ffffff,
                7 or 11 => 0xf,
                8 or 12 => 3,
                _ => 0xffu
            });
            if (index == 2 || index == 3)
            {
                remaining = (value & 0xffffff) + 1;
                toCartridge = index == 2;
                bus.cartridge.FlashDmaStart = Registers[1];
                Registers[4] |= 1;
                phase = 0;
            }
        }


    }
}
