namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        public byte Read(uint address)
        {
            if ((SRAMControl & 1) != 0 && address >= SRAMStart && address <= SRAMEnd && SRAMSize != 0)
            {
                uint offset = address - SRAMStart;
                if (offset % SRAMStride == 0)
                    return sram[offset / SRAMStride];
            }
            int romOffset = RomOffset(address);
            return romOffset >= 0 ? rom[romOffset] : (byte)0xFF;
        }

        // The ROM byte a cartridge address reads under the current banking; -1 past the ROM.
        public int RomOffset(uint address)
        {
            if (BankedROM)
                address = ((uint)romBanks[(address >> 19) & 7] << 19) | (address & 0x7FFFF);
            return address < ROMSize ? (int)address : -1;
        }

        public void Write(uint address, byte value)
        {
            if ((SRAMControl & 3) != 1 || SRAMSize == 0 || address < SRAMStart || address > SRAMEnd)
                return;
            uint offset = address - SRAMStart;
            if (offset % SRAMStride != 0)
                return;
            uint index = offset / SRAMStride;
            if (sram[index] != value)
            {
                sram[index] = value;
                saveDirty = Battery;
            }
        }

        public void ResetMapper()
        {
            for (int i = 0; i < romBanks.Length; i++)
                romBanks[i] = (byte)i;
        }

        public bool WriteBank(int bank, byte value)
        {
            if (!BankedROM || romBanks[bank] == value)
                return false;
            romBanks[bank] = value;
            return true;
        }

        public void WriteControl(byte value)
        {
            SRAMControl = (byte)(value & 3);
        }
    }
}
