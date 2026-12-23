namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Cartridge
    {
        private bool eeprom;
        private int eepromAddressBits;
        // The game has addressed the chip: its size is known.
        private bool eepromSized;
        private int eepromCommand;
        private int eepromInputBits;
        private int eepromAddress;
        private int eepromReadBit;
        private ulong eepromWriteData;
        private long eepromReadyAt;

        private void ResetEEPROM(bool present)
        {
            eeprom = present;
            eepromAddressBits = 6;
            eepromSized = false;
            eepromCommand = 0;
            eepromInputBits = 0;
            eepromAddress = 0;
            eepromReadBit = 68;
            eepromWriteData = 0;
            eepromReadyAt = 0;
        }

        public bool IsEEPROM(uint address)
        {
            return eeprom && (address >> 24) == 0x0d &&
                (ROMSize <= 0x1000000 || address >= 0x0dffff00);
        }

        public void BeginEEPROMTransfer(int halfwords)
        {
            // Each halfword clocks one serial bit. Command length identifies
            // the address width of the 512-byte or 8-KiB cartridge device.
            if (halfwords is 9 or 73)
                eepromAddressBits = 6;
            else if (halfwords is 17 or 81)
                eepromAddressBits = 14;
            else
                return;

            eepromSized = true;
            eepromCommand = 0;
            eepromInputBits = 0;
            eepromAddress = 0;
            eepromWriteData = 0;
            eepromReadBit = 68;
        }

        public void WriteEEPROM(uint value, long cycles)
        {
            int bit = (int)(value & 1);
            int position = eepromInputBits++;
            if (position < 2)
            {
                eepromCommand = (eepromCommand << 1) | bit;
                return;
            }

            int payloadStart = 2 + eepromAddressBits;
            if (position < payloadStart)
            {
                eepromAddress = ((eepromAddress << 1) | bit) & 1023;
                return;
            }

            if (eepromCommand == 3 && position == payloadStart)
            {
                eepromReadBit = 0;
                return;
            }

            if (eepromCommand != 2)
                return;

            if (position < payloadStart + 64)
            {
                eepromWriteData = (eepromWriteData << 1) | (uint)bit;
                return;
            }

            if (position == payloadStart + 64)
            {
                int offset = eepromAddress * 8;
                for (int index = 0; index < 8; index++)
                    Save[offset + index] = (byte)(eepromWriteData >> (56 - index * 8));

                Dirty = true;
                eepromReadyAt = cycles + 108368;
            }
        }

        public uint ReadEEPROM(long cycles)
        {
            if (cycles < eepromReadyAt)
                return 0;
            if (eepromReadBit >= 68)
                return 1;

            int bit = eepromReadBit++ - 4;
            if (bit < 0)
                return 0;

            int offset = eepromAddress * 8 + bit / 8;
            return (uint)(Save[offset] >> (7 - (bit & 7))) & 1;
        }
    }
}
