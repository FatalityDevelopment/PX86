namespace PX86.PS1Emulator.HWController
{
    public sealed partial class MemoryCard
    {
        private const int BlockSize = 0x2000;
        private const int FrameSize = 128;
        private string storagePath = string.Empty;
        private bool folderMode;
        private readonly Dictionary<string, string> savePaths = new(StringComparer.Ordinal);

        public bool SetMCDir(string path)
        {
            if (!Flush())
                return false;

            inserted = false;
            dirty = false;
            folderMode = true;
            savePaths.Clear();
            Format();
            Reset();
            flag = 8;
            Array.Clear(writeSector);

            try
            {
                storagePath = Path.GetFullPath(path, AppContext.BaseDirectory);
                Directory.CreateDirectory(storagePath);
                int block = 1;

                foreach (string file in Directory.GetFiles(storagePath, "*.mcs").OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
                {
                    byte[] save = File.ReadAllBytes(file);
                    int length = save.Length - FrameSize;
                    int blocks = length / BlockSize;

                    if (length <= 0 || length % BlockSize != 0 || blocks > 16 - block || save[0] != 0x51 ||
                        (uint)(save[4] | (save[5] << 8) | (save[6] << 16) | (save[7] << 24)) != (uint)length)
                        throw new InvalidDataException("Invalid save or insufficient memory card capacity: " + file);

                    string key = Convert.ToHexString(save, 10, 20);
                    if (!savePaths.TryAdd(key, file))
                        throw new InvalidDataException("Duplicate memory card save name: " + file);

                    for (int i = 0; i < blocks; i++, block++)
                    {
                        int entry = block * FrameSize;
                        Array.Clear(memory, entry, FrameSize);

                        if (i == 0)
                            Array.Copy(save, 0, memory, entry, FrameSize);
                        else
                            memory[entry] = (byte)(i == blocks - 1 ? 0x53 : 0x52);

                        int next = i == blocks - 1 ? 0xFFFF : block;
                        memory[entry + 8] = (byte)next;
                        memory[entry + 9] = (byte)(next >> 8);
                        memory[entry + 127] = 0;
                        for (int j = 0; j < 127; j++)
                            memory[entry + 127] ^= memory[entry + j];

                        Array.Copy(save, FrameSize + i * BlockSize, memory, block * BlockSize, BlockSize);
                    }
                }

                inserted = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS1 memory card folder: " + (Error = ex.Message));
                return false;
            }
        }

        public bool SetMCImage(string path)
        {
            if (!Flush())
                return false;

            inserted = false;
            dirty = false;
            folderMode = false;
            savePaths.Clear();
            Format();
            Reset();
            flag = 8;
            Array.Clear(writeSector);

            try
            {
                storagePath = Path.GetFullPath(path, AppContext.BaseDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(storagePath) ?? ".");

                if (File.Exists(storagePath))
                {
                    byte[] data = File.ReadAllBytes(storagePath);
                    if (data.Length != Size)
                        throw new InvalidDataException("PS1 memory card must be a raw 128 KiB image: " + storagePath);
                    Array.Copy(data, memory, Size);
                }
                else
                    File.WriteAllBytes(storagePath, memory);

                inserted = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS1 memory card image: " + (Error = ex.Message));
                return false;
            }
        }

        internal static void CreateImage(string path)
        {
            MemoryCard card = new();
            card.Format();
            using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(card.memory);
        }

        private void Format()
        {
            Array.Clear(memory);
            memory[0] = 0x4D;
            memory[1] = 0x43;
            memory[127] = 0x0E;

            for (int i = 1; i <= 15; i++)
            {
                int entry = i * FrameSize;
                memory[entry] = 0xA0;
                memory[entry + 8] = memory[entry + 9] = 0xFF;
                memory[entry + 127] = 0xA0;
            }

            for (int i = 16; i <= 35; i++)
                Array.Fill(memory, (byte)0xFF, i * FrameSize, 4);

            Array.Fill(memory, (byte)0xFF, 36 * FrameSize, 27 * FrameSize);
            Array.Copy(memory, 0, memory, 63 * FrameSize, FrameSize);
        }

        public bool Flush()
        {
            if (!inserted || !dirty || ReadOnly)
                return true;

            try
            {
                if (folderMode)
                    ExportDirectory();
                else
                {
                    string temporary = storagePath + ".tmp";
                    File.WriteAllBytes(temporary, memory);
                    File.Move(temporary, storagePath, true);
                }

                dirty = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS1 memory card save: " + (Error = ex.Message));
                return false;
            }
        }

        private void ExportDirectory()
        {
            // Validate the entire guest directory before changing any host files.
            if (memory[0] != 0x4D || memory[1] != 0x43)
                throw new InvalidDataException("Invalid memory card header.");

            int visited = 0;
            Dictionary<string, byte[]> saves = new(StringComparer.Ordinal);

            for (int first = 1; first <= 15; first++)
            {
                int entry = first * FrameSize;
                if (memory[entry] != 0x51)
                    continue;

                uint length = (uint)(memory[entry + 4] | (memory[entry + 5] << 8) |
                    (memory[entry + 6] << 16) | (memory[entry + 7] << 24));
                if (length == 0 || length > 15 * BlockSize || length % BlockSize != 0)
                    throw new InvalidDataException("Invalid memory card save length.");

                int blocks = (int)length / BlockSize;
                byte[] save = new byte[FrameSize + (int)length];
                Array.Copy(memory, entry, save, 0, FrameSize);
                int block = first;

                for (int i = 0; i < blocks; i++)
                {
                    if (block < 1 || block > 15 || (visited & (1 << block)) != 0)
                        throw new InvalidDataException("Invalid memory card allocation chain.");

                    visited |= 1 << block;
                    int offset = block * FrameSize;
                    int state = i == 0 ? 0x51 : i == blocks - 1 ? 0x53 : 0x52;
                    if (memory[offset] != state)
                        throw new InvalidDataException("Invalid memory card allocation state.");

                    Array.Copy(memory, block * BlockSize, save, FrameSize + i * BlockSize, BlockSize);
                    int next = memory[offset + 8] | (memory[offset + 9] << 8);
                    if ((i == blocks - 1) != (next == 0xFFFF))
                        throw new InvalidDataException("Invalid memory card allocation chain length.");
                    block = next + 1;
                }

                string key = Convert.ToHexString(save, 10, 20);
                if (!saves.TryAdd(key, save))
                    throw new InvalidDataException("Duplicate memory card save name.");
            }

            for (int block = 1; block <= 15; block++)
            {
                switch (memory[block * FrameSize])
                {
                    case 0x51:
                    case 0x52:
                    case 0x53:
                        if ((visited & (1 << block)) == 0)
                            throw new InvalidDataException("Unreferenced memory card block.");
                        break;
                    case 0xA0:
                    case 0xA1:
                    case 0xA2:
                    case 0xA3:
                        break;
                    default:
                        throw new InvalidDataException("Invalid memory card directory state.");
                }
            }

            // Each file is one standard MCS save, not a card image.
            foreach (var save in saves)
            {
                if (!savePaths.TryGetValue(save.Key, out string? path))
                {
                    string name = System.Text.Encoding.ASCII.GetString(save.Value, 10, 20).Split('\0')[0];
                    if (name.Length != 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                        path = Path.Combine(storagePath, "Save-" + name + ".mcs");
                    else
                        path = Path.Combine(storagePath, "Save-" + save.Key + ".mcs");

                    if (File.Exists(path))
                        path = Path.Combine(storagePath, "Save-" + save.Key + ".mcs");
                    if (File.Exists(path))
                        throw new IOException("Memory card save path already exists: " + path);
                }

                if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(save.Value))
                {
                    string temporary = path + ".tmp";
                    File.WriteAllBytes(temporary, save.Value);
                    File.Move(temporary, path, true);
                }
                savePaths[save.Key] = path;
            }

            foreach (string key in savePaths.Keys.ToArray())
            {
                if (saves.ContainsKey(key))
                    continue;
                File.Delete(savePaths[key]);
                savePaths.Remove(key);
            }
        }
    }
}
