namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PIF
    {
        private static byte ControllerPakAddressCrc(ushort address)
        {
            byte crc = 0;
            for (int bit = 15; bit >= 0; bit--)
            {
                byte tap = (byte)((crc & 0x10) != 0 ? 0x15 : 0);
                crc = (byte)(((crc << 1) | ((address >> bit) & 1)) ^ tap);
            }
            return (byte)(crc & 0x1f);
        }

        private static byte ControllerPakDataCrc(ReadOnlySpan<byte> block)
        {
            byte crc = 0;
            for (int i = 0; i <= 32; i++)
            {
                byte value = i == 32 ? (byte)0 : block[i];
                for (int bit = 7; bit >= 0; bit--)
                {
                    byte tap = (byte)((crc & 0x80) != 0 ? 0x85 : 0);
                    crc = (byte)((crc << 1) | ((value >> bit) & 1));
                    crc ^= tap;
                }
            }
            return crc;
        }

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
                    // Controller present on port 1; accessory status reflects the selected Pak.
                    if ((command == 0x00 || command == 0xff) && replyLength >= 3)
                    {
                        data[ROMSize + (replyPosition ^ 3)] = 0x05;
                        data[ROMSize + ((replyPosition + 1) ^ 3)] = 0x00;
                        data[ROMSize + ((replyPosition + 2) ^ 3)] = ControllerPakEnabled ? (byte)0x01 : (byte)0x02;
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
                    else if (ControllerPakEnabled && (command == 0x02 || command == 0x03) &&
                             sendLength >= (command == 0x02 ? 3 : 35) &&
                             replyLength >= (command == 0x02 ? 33 : 1))
                    {
                        ushort encoded = (ushort)((data[ROMSize + ((commandPosition + 1) ^ 3)] << 8) |
                            data[ROMSize + ((commandPosition + 2) ^ 3)]);
                        int blockAddress = encoded & 0xffe0;
                        bool validAddress = (encoded & 31) == ControllerPakAddressCrc((ushort)blockAddress);
                        Span<byte> bytes = stackalloc byte[32];
                        if (command == 0x02)
                        {
                            bytes.Clear();
                            if (validAddress && blockAddress < controllerPak.Length)
                                controllerPak.AsSpan(blockAddress, 32).CopyTo(bytes);
                            for (int i = 0; i < 32; i++)
                                data[ROMSize + ((replyPosition + i) ^ 3)] = bytes[i];
                            data[ROMSize + ((replyPosition + 32) ^ 3)] = validAddress
                                ? ControllerPakDataCrc(bytes) : (byte)0xff;
                        }
                        else
                        {
                            for (int i = 0; i < 32; i++)
                                bytes[i] = data[ROMSize + ((commandPosition + 3 + i) ^ 3)];
                            if (validAddress && blockAddress < controllerPak.Length)
                            {
                                bytes.CopyTo(controllerPak.AsSpan(blockAddress, 32));
                                controllerPakDirty = true;
                            }
                            data[ROMSize + (replyPosition ^ 3)] = validAddress
                                ? ControllerPakDataCrc(bytes) : (byte)0xff;
                        }
                        answered = true;
                    }
                }
                else if (channel == 4 &&
                    (cartridge.SaveType == Cartridge.SaveKind.EEPROM4K ||
                     cartridge.SaveType == Cartridge.SaveKind.EEPROM16K ||
                     cartridge.SaveType == Cartridge.SaveKind.None))
                {
                    // An unconfigured EEPROM responds as a 16-Kbit device. Keep the
                    // cartridge type undecided until an EEPROM data command so a
                    // cartridge using PI SRAM/FlashRAM can still select its hardware.
                    if ((command == 0x04 || command == 0x05) && sendLength >= 2)
                        cartridge.DetectSave(Cartridge.SaveKind.EEPROM16K);
                    if ((command == 0x00 || command == 0xff) && replyLength >= 3)
                    {
                        data[ROMSize + (replyPosition ^ 3)] = 0;
                        data[ROMSize + ((replyPosition + 1) ^ 3)] =
                            cartridge.SaveType == Cartridge.SaveKind.EEPROM4K ? (byte)0x80 : (byte)0xc0;
                        data[ROMSize + ((replyPosition + 2) ^ 3)] = 0;
                        answered = true;
                    }
                    else if (command == 0x04 && sendLength >= 2 && replyLength >= 8)
                    {
                        int address = data[ROMSize + ((commandPosition + 1) ^ 3)] * 8;
                        int capacity = cartridge.SaveType == Cartridge.SaveKind.EEPROM4K ? 512 : 2048;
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
                        int capacity = cartridge.SaveType == Cartridge.SaveKind.EEPROM4K ? 512 : 2048;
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
