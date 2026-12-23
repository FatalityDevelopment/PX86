namespace PX86.PS1Emulator.HWController
{
    public sealed partial class MemoryCard : IDisposable
    {
        internal const int Size = 0x20000;
        private readonly byte[] memory = new byte[Size];
        private readonly byte[] writeSector = new byte[128];
        private bool inserted, dirty;
        internal bool Inserted => inserted;
        internal string StoragePath => inserted ? storagePath : string.Empty;
        internal bool FolderMode => folderMode;
        // What the game writes stays in this card until it leaves the slot, never in its file.
        internal bool ReadOnly { get; init; }
        internal string Error { get; private set; } = string.Empty;
        private byte command, flag = 8, previous, checksum, writeResult;
        private int position, sector;

        public void Reset()
        {
            position = 0;
            command = previous = checksum = writeResult = 0;
            sector = 0;
        }

        // A card put in during a transfer answers from the next one on.
        internal void SitOut() => position = -1;

        public byte Transfer(byte input, out bool acknowledge)
        {
            acknowledge = false;
            if (!inserted || position < 0)
                return 0xFF;

            byte response = 0xFF;
            acknowledge = true;
            switch (position)
            {
                case 0:
                    acknowledge = input == 0x81;
                    break;
                case 1:
                    command = input;
                    response = flag;
                    acknowledge = command is 0x52 or 0x57 or 0x53;
                    break;
                case 2:
                    response = 0x5A;
                    break;
                case 3:
                    response = 0x5D;
                    break;
                default:
                    switch (command)
                    {
                        case 0x52: // Read sector
                            switch (position)
                            {
                                case 4:
                                    sector = input << 8;
                                    checksum = input;
                                    response = 0;
                                    break;
                                case 5:
                                    sector |= input;
                                    checksum ^= input;
                                    response = previous;
                                    break;
                                case 6:
                                    response = 0x5C;
                                    break;
                                case 7:
                                    response = 0x5D;
                                    break;
                                case 8:
                                    response = sector < 1024 ? (byte)(sector >> 8) : (byte)0xFF;
                                    break;
                                case 9:
                                    response = sector < 1024 ? (byte)sector : (byte)0xFF;
                                    acknowledge = sector < 1024;
                                    break;
                                case >= 10 and <= 137:
                                    response = memory[sector * 128 + position - 10];
                                    checksum ^= response;
                                    break;
                                case 138:
                                    response = checksum;
                                    break;
                                case 139:
                                    response = 0x47;
                                    acknowledge = false;
                                    break;
                            }
                            break;
                        case 0x57: // Write sector
                            switch (position)
                            {
                                case 4:
                                    sector = input << 8;
                                    checksum = input;
                                    response = 0;
                                    break;
                                case 5:
                                    sector |= input;
                                    checksum ^= input;
                                    response = previous;
                                    break;
                                case >= 6 and <= 133:
                                    writeSector[position - 6] = input;
                                    checksum ^= input;
                                    response = previous;
                                    break;
                                case 134:
                                    response = previous;
                                    writeResult = sector >= 1024 ? (byte)0xFF : checksum != input ? (byte)0x4E : (byte)0x47;
                                    break;
                                case 135:
                                    response = 0x5C;
                                    break;
                                case 136:
                                    response = 0x5D;
                                    break;
                                case 137:
                                    if (writeResult == 0x47)
                                    {
                                        Array.Copy(writeSector, 0, memory, sector * 128, 128);
                                        dirty = true;
                                        flag &= 0xF7;
                                    }
                                    response = writeResult;
                                    acknowledge = false;
                                    break;
                            }
                            break;
                        case 0x53: // Get card ID
                            response = position switch
                            {
                                4 => 0x5C,
                                5 => 0x5D,
                                6 => 0x04,
                                7 or 8 => 0,
                                9 => 0x80,
                                _ => 0xFF
                            };
                            acknowledge = position < 9;
                            break;
                    }
                    break;
            }
            previous = input;
            position = acknowledge ? position + 1 : -1;
            return response;
        }

        public void Dispose()
        {
            Flush();
            inserted = false;
        }
    }
}
