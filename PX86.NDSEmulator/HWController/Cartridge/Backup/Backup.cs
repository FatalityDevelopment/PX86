using System.IO;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Backup
    {
        public const string Automatic = "Automatic";
        public static readonly string[] Types = [Automatic, "None", "EEPROM 512 B", "EEPROM 8 KiB", "EEPROM 64 KiB", "EEPROM 128 KiB", "FRAM 8 KiB", "FRAM 32 KiB", "FLASH 256 KiB", "FLASH 512 KiB", "FLASH 1 MiB", "FLASH 2 MiB", "FLASH 8 MiB"];
        // The debugger writes the file out from its own thread; the chip's writes and this console's
        // flushes hold it too, reads never.
        private readonly object gate = new();
        private byte[] storage = [];
        private int dataSize;
        public Span<byte> Data => storage.AsSpan(0, dataSize);
        internal string DeviceType => dataSize == 0 ? "None" :
            $"{(addressBytes == 0 ? "NAND" : flash ? "FLASH" : fram ? "FRAM" : "EEPROM")} " +
            (dataSize >= 1048576 && dataSize % 1048576 == 0 ? $"{dataSize / 1048576} MiB" :
             dataSize >= 1024 && dataSize % 1024 == 0 ? $"{dataSize / 1024} KiB" : $"{dataSize} B");
        internal string Selection { get; set; } = string.Empty;
        public string Path = string.Empty;
        private string romDataPath = string.Empty;

        // Keep the established ROM hash; only the hardware-specific suffix varies.
        internal static string StoragePath(string path, string type)
        {
            if (type == "None" || path.Length == 0) return string.Empty;
            string suffix = type.ToLowerInvariant().Replace(" ", "").Replace("kib", "kb").Replace("mib", "mb");
            int split = type.IndexOf(' ');
            return System.IO.Path.ChangeExtension(path, null) + "_" + suffix.Insert(split, "_") + ".bin";
        }

        internal int PrepareStateLoad(string path)
        {
            if (Flush() < 0) return -2;
            Configure("None");
            romDataPath = path;
            Path = string.Empty;
            return 0;
        }

        // A file the debugger put in place of the game's own for this run ("": no chip at all), and
        // the only hardware it holds. Null: the game's own.
        private string? sessionFile;
        private string sessionType = string.Empty;
        internal bool ReadOnly { get; private set; }
        internal void UseFile(string? file, string type, bool readOnly)
        {
            sessionFile = file;
            sessionType = type;
            ReadOnly = readOnly;
        }

        internal int Detach()
        {
            if (PrepareStateLoad(string.Empty) < 0) return -2;
            UseFile(null, string.Empty, false);
            return 0;
        }
        public string Error = string.Empty;
        public bool Dirty { get; private set; }
        private bool flash, fram, small, selected, asleep, writeEnable, changed;
        private int addressBytes, pageSize, position, address, pageBase, busyCycles;
        private byte command, protection, pendingStatus;
        private readonly byte[] page = new byte[256];
        private readonly bool[] written = new bool[256];
        private int writeCount;

        public int Configure(string type, byte[]? existing = null)
        {
            int result = ConfigureStorage(type, existing?.Length ?? -1);
            if (result == 0)
            {
                if (existing != null) existing.AsSpan().CopyTo(Data);
                Selection = string.Empty;
            }
            return result;
        }

        internal static int Capacity(string type) => type switch
        {
            "None" => 0, "EEPROM 512 B" => 512, "EEPROM 8 KiB" or "FRAM 8 KiB" => 8192,
            "FRAM 32 KiB" => 32768, "EEPROM 64 KiB" => 65536, "EEPROM 128 KiB" => 131072,
            "FLASH 256 KiB" => 262144, "FLASH 512 KiB" => 524288, "FLASH 1 MiB" => 1048576,
            "FLASH 2 MiB" => 2097152, "FLASH 8 MiB" => 8388608, _ => -1
        };

        private int ConfigureStorage(string type, int existingSize)
        {
            int size = Capacity(type);
            if (size < 0 || (existingSize >= 0 && existingSize != size))
            {
                Error = size < 0
                    ? "Nintendo DS backup hardware could not be identified or is unsupported; select its actual device type."
                    : $"Nintendo DS backup requires {type} ({size} bytes); its device-specific RomData contains {existingSize} bytes. Existing data has not been modified.";
                return -2;
            }
            if (storage.Length < size) storage = new byte[size];
            dataSize = size;
            if (existingSize < 0) Data.Fill(0xFF);
            flash = type.StartsWith("FLASH", StringComparison.Ordinal);
            fram = type.StartsWith("FRAM", StringComparison.Ordinal);
            small = size == 512;
            addressBytes = small ? 1 : size <= 65536 ? 2 : 3;
            pageSize = flash ? 256 : small ? 16 : size == 8192 ? 32 : 128;
            protection = 0;
            Dirty = false;
            Error = string.Empty;
            Reset();
            return 0;
        }

        public void Reset()
        {
            selected = asleep = writeEnable = changed = false;
            position = address = pageBase = busyCycles = writeCount = 0;
            command = pendingStatus = 0;
            Array.Clear(written);
        }

        public void Advance(int cycles)
        {
            if (busyCycles != 0) busyCycles = Math.Max(0, busyCycles - cycles);
        }

        private byte Status => (byte)((small ? 0xF0 : 0) | protection | (writeEnable ? 2 : 0) | (busyCycles != 0 ? 1 : 0));
        private bool Protected(int offset) => ((protection >> 2) & 3) switch
        {
            1 => offset >= dataSize * 3 / 4,
            2 => offset >= dataSize / 2,
            3 => true,
            _ => false
        };

        public byte Transfer(byte value)
        {
            if (dataSize == 0 || addressBytes == 0) return 0xFF;
            if (!selected)
            {
                selected = true;
                command = value;
                position = address = pageBase = writeCount = 0;
                changed = false;
                Array.Clear(written);
                if ((asleep && command != 0xAB) || (busyCycles != 0 && command != 0x05)) command = 0xFF;
                if (small && (command == 0x0A || command == 0x0B))
                {
                    address = 1;
                    command -= 8;
                }
                return 0xFF;
            }
            int index = position++;
            switch (command)
            {
                case 0x05: return Status;
                case 0x01:
                    if (!flash && index == 0 && writeEnable) { pendingStatus = (byte)(value & (small ? 0x0C : 0x8C)); changed = true; }
                    return 0xFF;
                case 0x9F:
                    if (!flash) return 0xFF;
                    return index switch { 0 => 0x20, 1 => 0x40, 2 => (byte)System.Numerics.BitOperations.Log2((uint)dataSize), _ => 0xFF };
                case 0x03: case 0x02: case 0x0A: case 0x0B: case 0xDB: case 0xD8: case 0x20:
                    if (command != 0x03 && command != 0x02 && !flash) return 0xFF;
                    if (index < addressBytes)
                    {
                        address = ((address << 8) | value) & (dataSize - 1);
                        if (index == addressBytes - 1) pageBase = address & ~(pageSize - 1);
                        return 0xFF;
                    }
                    if (command == 0x03 || command == 0x0B)
                    {
                        if (command == 0x0B && index == addressBytes) return 0xFF;
                        byte result = storage[address];
                        address = (address + 1) & (dataSize - 1);
                        return result;
                    }
                    if ((command == 0x02 || command == 0x0A) && writeEnable)
                    {
                        if (fram)
                        {
                            if (!Protected(address)) lock (gate) { storage[address] = value; Dirty = true; changed = true; }
                            address = (address + 1) & (dataSize - 1);
                        }
                        else
                        {
                            int offset = address & (pageSize - 1);
                            page[offset] = value;
                            written[offset] = true;
                            address = pageBase | ((offset + 1) & (pageSize - 1));
                        }
                        writeCount++;
                    }
                    return 0xFF;
                default: return 0xFF; // An unsupported chip opcode does not halt either CPU.
            }
        }

        public void Deselect()
        {
            if (!selected) return;
            selected = false;
            switch (command)
            {
                case 0x06: if (position == 0) writeEnable = true; break;
                case 0x04: if (position == 0) writeEnable = false; break;
                case 0x01:
                    if (changed) { protection = pendingStatus; writeEnable = false; if (!fram) busyCycles = 167570; }
                    break;
                case 0x02: case 0x0A:
                    if (writeEnable && writeCount != 0)
                    {
                        if (!fram)
                            lock (gate)
                            for (int i = 0; i < pageSize; i++)
                                if (written[i] && !Protected(pageBase + i))
                                {
                                    int offset = pageBase + i;
                                    storage[offset] = flash && command == 0x02 ? (byte)(storage[offset] & page[i]) : page[i];
                                    Dirty = true;
                                }
                        writeEnable = false;
                        if (!fram) busyCycles = flash ? command == 0x02 ? 40217 : 368654 : 167570;
                    }
                    break;
                case 0xDB: case 0xD8: case 0x20: case 0x60: case 0xC7:
                    if (flash && writeEnable && (command is 0x60 or 0xC7 ? position == 0 : position >= addressBytes))
                    {
                        int length = command switch { 0xDB => 256, 0x20 => 4096, 0xD8 => 65536, _ => dataSize };
                        int start = address & ~(length - 1);
                        lock (gate)
                        for (int i = start; i < start + length; i++)
                            if (!Protected(i)) { storage[i] = 0xFF; Dirty = true; }
                        writeEnable = false;
                        busyCycles = command == 0xDB ? 335140 : 33513982;
                    }
                    break;
                case 0xB9: if (flash && position == 0) asleep = true; break;
                case 0xAB: if (flash) asleep = false; break;
            }
        }

        internal int LoadNAND(string path, int size)
        {
            if (Flush() < 0) return -2;
            string target = StoragePath(path, $"NAND {size / 1048576} MiB");
            try
            {
                if (File.Exists(target))
                {
                    using FileStream file = new(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (file.Length != size) { Error = "Nintendo DS NAND backup size differs from the cartridge."; return -2; }
                    if (storage.Length < size) storage = new byte[size];
                    dataSize = size;
                    file.ReadExactly(Data);
                }
                else
                {
                    if (storage.Length < size) storage = new byte[size];
                    dataSize = size;
                    Data.Fill(0xFF);
                }
                romDataPath = path;
                Path = target;
                Selection = "Cartridge NAND";
                flash = fram = small = false;
                addressBytes = pageSize = 0;
                protection = 0;
                Dirty = false;
                Error = string.Empty;
                Reset();
                if (!File.Exists(target)) { Dirty = true; return Flush(); }
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = "Nintendo DS NAND backup load: " + ex.Message;
                return -2;
            }
        }

        internal void ProgramNAND(int offset, ReadOnlySpan<byte> data)
        {
            lock (gate)
            {
                data.CopyTo(Data.Slice(offset, data.Length));
                Dirty = true;
            }
        }

        public int Load(string path, string type)
        {
            if (Flush() < 0) return -2;
            if (Capacity(type) < 0)
            {
                Error = "Nintendo DS backup hardware could not be identified from the ROM; select its actual device type.";
                return -2;
            }
            string target = sessionFile ?? StoragePath(path, type);
            try
            {
                if (target.Length != 0 && File.Exists(target))
                {
                    using FileStream file = new(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (file.Length != Capacity(type))
                    {
                        Error = $"Nintendo DS backup file {System.IO.Path.GetFileName(target)} has an invalid length ({file.Length} bytes); expected {Capacity(type)}. Existing data has not been modified.";
                        return -2;
                    }
                    if (ConfigureStorage(type, (int)file.Length) < 0) return -2;
                    file.ReadExactly(Data);
                }
                else if (ConfigureStorage(type, -1) < 0) return -2;
                romDataPath = path;
                Path = target;
                Selection = "Manual";
                if (target.Length != 0 && !ReadOnly && !File.Exists(target))
                {
                    Dirty = true;
                    return Flush();
                }
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = "Nintendo DS backup load: " + ex.Message;
                return -2;
            }
        }

        public int Flush()
        {
            lock (gate) return Write();
        }

        private int Write()
        {
            if (ReadOnly) Dirty = false;
            if (!Dirty || Path.Length == 0) return 0;
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                using (FileStream file = new(Path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                    file.Write(Data);
                File.Move(Path + ".tmp", Path, true);
                Dirty = false;
                Error = string.Empty;
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = "Nintendo DS backup write: " + ex.Message;
                return -2;
            }
        }
    }
}
