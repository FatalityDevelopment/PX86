using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // 128 KiB system flash (JEDEC command set; sectors of 64, 32, 8, 8 and 16 KiB). Programming and
    // erasure complete immediately, so status polling reads the final data.
    public sealed partial class Flash
    {
        private readonly HWController hw;
        private int cycle;      // position in the unlock sequence
        private bool eraseSetup;
        private bool programArmed;
        // Flash contents differ from the persisted copy.
        public bool Dirty;
        // Autoselect: reads return the manufacturer / device codes until reset (F0).
        public bool IdMode;
        private const byte Manufacturer = 0x04, Device = 0xB0;

        public Flash(HWController hw) => this.hw = hw;

        public void Reset()
        {
            cycle = 0;
            eraseSetup = programArmed = false;
            IdMode = false;
        }

        // Autoselect reads: address bits 1-0 select manufacturer, device, sector
        // protection (none); other offsets read the array.
        public int ReadId(uint offset, int bits, out uint value)
        {
            offset &= RAM.SIZE_FLASH - 1;
            value = 0;
            for (int n = 0; n < bits / 8; n++)
            {
                uint at = offset + (uint)n;
                uint data = (at & 3) switch { 0 => Manufacturer, 1 => Device, 2 => 0u, _ => RAM.Bytes(RAM.FLASH)[(int)at] };
                value |= data << (n * 8);
            }
            return 0;
        }

        public int Write(uint offset, int bits, uint value)
        {
            if (bits != 8)
            {
                // The flash sits on an 8-bit bus: wider writes reach it as consecutive byte cycles.
                for (int n = 0; n < bits / 8; n++)
                {
                    int written = Write(offset + (uint)n, 8, value >> (n * 8));
                    if (written < 0) return written;
                }
                return 0;
            }
            offset &= RAM.SIZE_FLASH - 1;
            byte data = (byte)value;
            if (programArmed)
            {
                // Programming can only clear bits.
                RAM.Bytes(RAM.FLASH)[(int)offset] &= data;
                programArmed = false;
                cycle = 0;
                Dirty = true;
                return 0;
            }
            uint unlock = offset & 0x7FFF;
            if (data == 0xF0) { Reset(); return 0; }
            switch (cycle)
            {
                case 0:
                    cycle = unlock == 0x5555 && data == 0xAA ? 1 : 0;
                    return 0;
                case 1:
                    cycle = unlock == 0x2AAA && data == 0x55 ? 2 : 0;
                    return 0;
                case 2:
                    cycle = 0;
                    if (eraseSetup)
                    {
                        eraseSetup = false;
                        if (data == 0x30)
                        {
                            (int start, int size) = offset switch
                            {
                                < 0x10000 => (0, 0x10000),
                                < 0x18000 => (0x10000, 0x8000),
                                < 0x1A000 => (0x18000, 0x2000),
                                < 0x1C000 => (0x1A000, 0x2000),
                                _ => (0x1C000, 0x4000)
                            };
                            RAM.Bytes(RAM.FLASH).Slice(start, size).Fill(0xFF);
                            Dirty = true;
                            return 0;
                        }
                        if (data == 0x10 && unlock == 0x5555)
                        {
                            Array.Fill(RAM.FLASH, 0xFFFFFFFFu);
                            Dirty = true;
                            return 0;
                        }
                        // Any other byte cancels the erase and returns to read mode.
                        return 0;
                    }
                    if (unlock != 0x5555) return 0;
                    switch (data)
                    {
                        case 0xA0: programArmed = true; return 0;
                        case 0x80: eraseSetup = true; return 0;
                        case 0x90: IdMode = true; return 0;
                    }
                    // Unrecognised commands leave the device in read mode.
                    return 0;
            }
            return 0;
        }
    }
}
