namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PIF
    {
        // Joybus command buffer is 63 bytes; byte 63 controls execution.
        // All accesses use the native-word byte layout of PIF RAM.
        public void ExecuteCommands(bool readTransfer)
        {
            int control = ROMSize + (0x3f ^ 3);
            byte flags = data[control];
            if ((flags & 1) == 0 && !readTransfer)
                return;

            int cursor = 0;
            int channel = 0;
            while (cursor < 0x3f && channel < 5)
            {
                byte send = data[ROMSize + (cursor ^ 3)];
                if (send == 0xfe)
                    break;
                if (send == 0xff)
                {
                    cursor++;
                    continue;
                }
                if (send == 0 || send == 0xfd)
                {
                    cursor++;
                    channel++;
                    continue;
                }
                if (cursor + 2 >= 0x3f)
                    break;

                int sendLength = send & 0x3f;
                int replyLength = data[ROMSize + ((cursor + 1) ^ 3)] & 0x3f;
                int commandPosition = cursor + 2;
                int replyPosition = commandPosition + sendLength;
                if (sendLength == 0 || replyPosition + replyLength > 0x3f)
                    break;

                byte command = data[ROMSize + (commandPosition ^ 3)];
                bool answered = false;
                if (channel == 0)
                {
                    // Controller plugged into port 0, no accessory plugged in.
                    if ((command == 0x00 || command == 0xff) && replyLength >= 3)
                    {
                        data[ROMSize + (replyPosition ^ 3)] = 0x05;
                        data[ROMSize + ((replyPosition + 1) ^ 3)] = 0x00;
                        data[ROMSize + ((replyPosition + 2) ^ 3)] = 0x02;
                        answered = true;
                    }
                    else if (command == 0x01 && replyLength >= 4)
                    {
                        int state = controller.State;
                        data[ROMSize + (replyPosition ^ 3)] = (byte)(state >> 8);
                        data[ROMSize + ((replyPosition + 1) ^ 3)] = (byte)state;
                        data[ROMSize + ((replyPosition + 2) ^ 3)] = (byte)(state >> 16);
                        data[ROMSize + ((replyPosition + 3) ^ 3)] = (byte)(state >> 24);
                        answered = true;
                    }
                }
                else if (channel == 4 &&
                    (cartridge.SaveType == Cartridge.SaveKind.EEPROM4K ||
                     cartridge.SaveType == Cartridge.SaveKind.EEPROM16K ||
                     cartridge.SaveType == Cartridge.SaveKind.None))
                {
                    // A read or write decides the EEPROM; a block past 4 Kbit makes it 16 Kbit.
                    if ((command == 0x04 || command == 0x05) && sendLength >= 2)
                    {
                        cartridge.DetectSave(Cartridge.SaveKind.EEPROM4K);
                        if (data[ROMSize + ((commandPosition + 1) ^ 3)] >= 64)
                            cartridge.SaveType = Cartridge.SaveKind.EEPROM16K;
                    }
                    if ((command == 0x00 || command == 0xff) && replyLength >= 3)
                    {
                        data[ROMSize + (replyPosition ^ 3)] = 0;
                        data[ROMSize + ((replyPosition + 1) ^ 3)] =
                            cartridge.SaveType == Cartridge.SaveKind.EEPROM16K ? (byte)0xc0 : (byte)0x80;
                        data[ROMSize + ((replyPosition + 2) ^ 3)] = 0;
                        answered = true;
                    }
                    else if (command == 0x04 && sendLength >= 2 && replyLength >= 8)
                    {
                        int address = data[ROMSize + ((commandPosition + 1) ^ 3)] * 8;
                        int capacity = cartridge.SaveType == Cartridge.SaveKind.EEPROM16K ? 2048 : 512;
                        if (address + 8 <= capacity)
                        {
                            for (int i = 0; i < 8; i++)
                                data[ROMSize + ((replyPosition + i) ^ 3)] = cartridge.Save[(address + i) ^ 3];
                            answered = true;
                        }
                    }
                    else if (command == 0x05 && sendLength >= 10 && replyLength >= 1)
                    {
                        int address = data[ROMSize + ((commandPosition + 1) ^ 3)] * 8;
                        int capacity = cartridge.SaveType == Cartridge.SaveKind.EEPROM16K ? 2048 : 512;
                        if (address + 8 <= capacity)
                        {
                            for (int i = 0; i < 8; i++)
                                cartridge.Save[(address + i) ^ 3] = data[ROMSize + ((commandPosition + 2 + i) ^ 3)];
                            data[ROMSize + (replyPosition ^ 3)] = 0;
                            cartridge.Dirty = true;
                            answered = true;
                        }
                    }
                }

                int replyDescriptor = ROMSize + ((cursor + 1) ^ 3);
                data[replyDescriptor] = answered
                    ? (byte)(data[replyDescriptor] & 0x3f)
                    : (byte)((data[replyDescriptor] & 0x3f) | 0x80);
                cursor = replyPosition + replyLength;
                channel++;
            }

            data[control] &= unchecked((byte)~1);
        }
    }
}
