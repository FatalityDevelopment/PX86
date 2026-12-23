namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PIF
    {
        // CIC-NUS-6105 uses two nibble substitution tables for its PIF challenge.
        private static readonly byte[] Cic6105Lut0 =
        [
            0x4, 0x7, 0xa, 0x7, 0xe, 0x5, 0xe, 0x1,
            0xc, 0xf, 0x8, 0xf, 0x6, 0x3, 0x6, 0x9
        ];
        private static readonly byte[] Cic6105Lut1 =
        [
            0x4, 0x1, 0xa, 0x7, 0xe, 0x5, 0xe, 0x1,
            0xc, 0x9, 0x8, 0x5, 0x6, 0x3, 0xc, 0x9
        ];

        private void ProcessCicChallenge()
        {
            // Both challenge and response occupy all 30 nibbles at 0x30..0x3e.
            int key = 0xb;
            bool secondTable = false;
            for (int i = 0; i < 30; i++)
            {
                int offset = 0x30 + (i >> 1);
                byte dataByte = ReadRAM(offset);
                int challenge = (i & 1) == 0 ? dataByte >> 4 : dataByte & 15;
                int response = (key + 5 * challenge) & 15;
                key = (secondTable ? Cic6105Lut1 : Cic6105Lut0)[response];
                int sign = response >> 3;
                int magnitude = (sign != 0 ? ~response : response) & 7;
                bool nextTable = magnitude % 3 == 1 ? sign != 0 : sign == 0;
                if (secondTable && (response == 1 || response == 9))
                    nextTable = true;
                else if (secondTable && (response == 11 || response == 14))
                    nextTable = false;
                secondTable = nextTable;
                WriteRAM(offset, (byte)((i & 1) == 0
                    ? (dataByte & 0x0f) | (response << 4)
                    : (dataByte & 0xf0) | response));
            }
            WriteRAM(0x2e, 0);
            WriteRAM(0x2f, 0);
        }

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

        // The 63-byte Joybus command area is followed by the PIF control byte.
        // SI writes prepare a command, SI reads collect the device responses.
        // Each Joybus request must execute once, on the read transfer.
        public void ExecuteCommands(bool readTransfer)
        {
            int control = ROMSize + (0x3f ^ 3);
            byte flags = data[control];
            if (!readTransfer)
            {
                // PIF command acknowledgement belongs to the SI-to-PIF transfer.
                // Preserve CIC challenge until the matching read, where the response
                // is generated without interpreting challenge bytes as Joybus data.
                if ((flags & 0x30) != 0)
                    data[control] = 0x80;
                else
                    data[control] &= unchecked((byte)~0x09);
                return;
            }
            if ((flags & 0x02) != 0)
            {
                ProcessCicChallenge();
                data[control] &= unchecked((byte)~0x02);
                return;
            }
            if ((flags & 0x80) != 0)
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
                if (channel < 4 && controller.PortConnected(channel))
                {
                    // A controller is present on this port; the Controller Pak is on port 1.
                    ControllerPak? pak = channel == 0 && ControllerPakEnabled ? Pak : null;
                    if ((command == 0x00 || command == 0xff) && replyLength >= 3)
                    {
                        data[ROMSize + (replyPosition ^ 3)] = 0x05;
                        data[ROMSize + ((replyPosition + 1) ^ 3)] = 0x00;
                        // Bit 0: a pak is in; bit 1: none, or another since the last status.
                        data[ROMSize + ((replyPosition + 2) ^ 3)] = pak == null ? (byte)0x02 : ControllerPakChanged ? (byte)0x03 : (byte)0x01;
                        if (pak != null) ControllerPakChanged = false;
                        answered = true;
                    }
                    else if (command == 0x01 && replyLength >= 4)
                    {
                        int state = controller.PortState(channel);
                        data[ROMSize + (replyPosition ^ 3)] = (byte)(state >> 8);
                        data[ROMSize + ((replyPosition + 1) ^ 3)] = (byte)state;
                        data[ROMSize + ((replyPosition + 2) ^ 3)] = (byte)(state >> 16);
                        data[ROMSize + ((replyPosition + 3) ^ 3)] = (byte)(state >> 24);
                        answered = true;
                    }
                    else if (pak != null && (command == 0x02 || command == 0x03) &&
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
                            if (validAddress && blockAddress < pak.Data.Length)
                                pak.Data.AsSpan(blockAddress, 32).CopyTo(bytes);
                            for (int i = 0; i < 32; i++)
                                data[ROMSize + ((replyPosition + i) ^ 3)] = bytes[i];
                            data[ROMSize + ((replyPosition + 32) ^ 3)] = validAddress
                                ? ControllerPakDataCrc(bytes) : (byte)0xff;
                        }
                        else
                        {
                            for (int i = 0; i < 32; i++)
                                bytes[i] = data[ROMSize + ((commandPosition + 3 + i) ^ 3)];
                            if (validAddress && blockAddress < pak.Data.Length)
                            {
                                bytes.CopyTo(pak.Data.AsSpan(blockAddress, 32));
                                pak.Dirty = true;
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
                    // An unconfigured EEPROM responds as the cartridge's EEPROM size.
                    // Keep the cartridge type undecided until an EEPROM data command so
                    // a cartridge using PI SRAM/FlashRAM can still select its hardware.
                    if ((command == 0x04 || command == 0x05) && sendLength >= 2)
                        cartridge.DetectSave(cartridge.EepromKind);
                    if ((command == 0x00 || command == 0xff) && replyLength >= 3)
                    {
                        Cartridge.SaveKind eeprom = cartridge.SaveType == Cartridge.SaveKind.None
                            ? cartridge.EepromKind : cartridge.SaveType;
                        data[ROMSize + (replyPosition ^ 3)] = 0;
                        data[ROMSize + ((replyPosition + 1) ^ 3)] =
                            eeprom == Cartridge.SaveKind.EEPROM4K ? (byte)0x80 : (byte)0xc0;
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

        }
    }
}
