using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class BackupRAM
    {
        // Written by the emulation thread, taken by whichever thread saves.
        private volatile bool dirty;
        public bool Dirty { get => dirty; private set => dirty = value; }
        private readonly object saveLock = new();
        private string fileName = string.Empty;
        internal string FileName => fileName;
        internal bool ReadOnly { get; private set; }
        internal bool Loaded => fileName.Length != 0;
        internal bool PerGame { get; private set; }
        public string Error { get; private set; } = string.Empty;

        public int Load(string selected, bool perGame, bool readOnly)
        {
            if (string.Equals(fileName, selected, StringComparison.OrdinalIgnoreCase))
            {
                ReadOnly = readOnly;
                return 0;
            }
            int saved = Save();
            if (saved < 0) return saved;
            Error = string.Empty;
            try
            {
                // Do not change the active backing file or memory until the new
                // image has been read and validated successfully.
                if (File.Exists(selected))
                {
                    byte[] data = File.ReadAllBytes(selected);
                    if (data.Length != RAM.SIZE_BACKUP_RAM)
                    {
                        Error = "Invalid Saturn internal backup RAM size: " + selected;
                        return -2;
                    }
                    data.CopyTo(RAM.BACKUP_RAM, 0);
                    Dirty = false;
                }
                else
                {
                    Format(RAM.BACKUP_RAM);
                    Dirty = true;
                }
                fileName = selected;
                PerGame = perGame;
                ReadOnly = readOnly;
                return 0;
            }
            catch (IOException e) { Error = e.Message; return -2; }
            catch (UnauthorizedAccessException e) { Error = e.Message; return -2; }
        }

        internal static void Format(Span<byte> data)
        {
            data.Clear();
            // A new internal device has the standard filesystem signature
            // in the first 64-byte header block; the second is zeroed.
            ReadOnlySpan<byte> signature = "BackUpRam Format"u8;
            for (int offset = 0; offset < 64; offset += signature.Length)
                signature.CopyTo(data[offset..]);
        }

        internal void Unload()
        {
            fileName = string.Empty;
            Dirty = false;
            PerGame = ReadOnly = false;
        }

        public int Save()
        {
            lock (saveLock)
            {
                if (!Loaded || !Dirty || ReadOnly) return 0;
                // A write of the game's from here on belongs to the next save.
                Dirty = false;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fileName)!);
                    string temporary = fileName + ".tmp";
                    File.WriteAllBytes(temporary, RAM.BACKUP_RAM);
                    File.Move(temporary, fileName, true);
                    return 0;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Dirty = true;
                    Error = e.Message;
                    return -2;
                }
            }
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            uint index = (address >> 1) & 0x7FFFu;
            fixed (byte* p = RAM.BACKUP_RAM)
            {
                switch (bits)
                {
                    case 8: value = (address & 1u) == 0 ? 0xFFu : p[index]; return 0;
                    case 16: value = 0xFF00u | p[index]; return 0;
                    case 32: value = 0xFF00FF00u | ((uint)p[index] << 16) | p[(index + 1) & 0x7FFFu]; return 0;
                }
            }
            return -2;
        }

        public int Write(uint address, int bits, uint value)
        {
            uint index = (address >> 1) & 0x7FFFu;
            fixed (byte* p = RAM.BACKUP_RAM)
            {
                switch (bits)
                {
                    case 8:
                        if ((address & 1u) == 0) return 0;
                        p[index] = (byte)value;
                        break;
                    case 16: p[index] = (byte)value; break;
                    case 32:
                        p[index] = (byte)(value >> 16);
                        p[(index + 1) & 0x7FFFu] = (byte)value;
                        break;
                    default: return -2;
                }
            }
            Dirty = true;
            return 0;
        }
    }
}
