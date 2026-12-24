using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PX86.N64Emulator.HWController
{
    public sealed partial class Cartridge
    {
        public enum SaveKind { None, SRAM, EEPROM4K, EEPROM16K, FlashRAM }

        public readonly byte[] ROM = new byte[64 * 1024 * 1024];
        public readonly byte[] Save = new byte[128 * 1024];
        public int ROMSize;
        public SaveKind SaveType;
        // The EEPROM size an unconfigured cartridge reports. Dumps do not record
        // the save chip, and games halt when the probe reports the wrong size.
        public SaveKind EepromKind = SaveKind.EEPROM4K;

        // Header game IDs (0x3B-0x3D) of cartridges built with a 16-Kbit EEPROM;
        // every other EEPROM cartridge carries the 4-Kbit part.
        private static readonly HashSet<string> Eeprom16KGames =
        [
            "N3D", "NB7", "NCW", "NCZ", "ND2", "ND6", "NDO", "NEP", "NEV", "NFU",
            "NGC", "NGT", "NIM", "NM8", "NMV", "NMX", "NNB", "NPD", "NPP", "NR7",
            "NRZ", "NUB", "NYS"
        ];
        public string Title = string.Empty;
        public string Error = string.Empty;
        public string SavePath = string.Empty;
        public bool Dirty;
        // The save file is never written (a medium put in read-only).
        internal bool SaveReadOnly;
        // The save file the next reset puts in ("" = none); null: the one there stays.
        internal (string Path, SaveKind Kind, bool ReadOnly)? NextSave;
        private readonly object flushLock = new();
        public byte Region;

        public int Load(string path, SaveKind saveType)
        {
            Error = string.Empty;
            if (!Flush())
                return -2;

            ROMSize = 0;
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 0x1000 || stream.Length > ROM.Length || (stream.Length & 3) != 0)
                {
                    Error = "Invalid Nintendo 64 cartridge size.";
                    return -2;
                }

                int size = (int)stream.Length;
                Span<byte> header = stackalloc byte[0x40];
                stream.ReadExactly(header);
                uint signature = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (signature is not (0x80371240 or 0x37804012 or 0x40123780))
                {
                    Error = "Unrecognized Nintendo 64 cartridge byte order.";
                    return -2;
                }
                ToBigEndian(header, signature);
                stream.Position = 0;
                string identity = ReadROM(stream, path, size, signature);

                Title = Encoding.ASCII.GetString(header.Slice(0x20, 20)).TrimEnd('\0', ' ');
                if (Title.Length == 0)
                    Title = Path.GetFileNameWithoutExtension(path);
                Region = header[0x3e];
                string gameId = Encoding.ASCII.GetString(header.Slice(0x3b, 3));
                EepromKind = Eeprom16KGames.Contains(gameId) ||
                    (Region == (byte)'J' && gameId is "ND3" or "ND4")
                    ? SaveKind.EEPROM16K : SaveKind.EEPROM4K;
                SaveType = saveType;
                SaveReadOnly = false;
                NextSave = null;
                FlashMode = 0;
                FlashStatusValue = 0;
                FlashOffset = 0;
                Array.Fill(Save, (byte)0xff);
                SavePath = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles",
                    "Nintendo 64", "RomData", identity + ".bin");
                // Existing save data identifies the installed cartridge memory by size.
                // Without a saved file, an EEPROM probe reports EepromKind; PI
                // SRAM and FlashRAM commands still select their own devices.
                if (File.Exists(SavePath))
                {
                    using FileStream saved = new(SavePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (SaveType == SaveKind.None)
                    {
                        SaveType = saved.Length switch
                        {
                            512 => SaveKind.EEPROM4K,
                            2048 => SaveKind.EEPROM16K,
                            0x8000 => SaveKind.SRAM,
                            0x20000 => SaveKind.FlashRAM,
                            _ => SaveKind.None
                        };
                    }
                    saved.ReadExactly(Save.AsSpan(0, (int)Math.Min(saved.Length, Save.Length)));
                }
                SwapWords(Save);

                Dirty = false;
                ROMSize = size;
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return -2;
            }
        }

        // The identity (hash of the big-endian image) of every file read, while it is unchanged.
        private readonly Dictionary<(string Path, long Length, DateTime Written), string> identities = [];

        // Reads, hashes and converts one piece after another, each while it is in the cache.
        // Host backing is stored as native 32-bit words: both cartridge and RDRAM instruction
        // words are then read directly by the CPU.
        private string ReadROM(FileStream stream, string path, int size, uint signature)
        {
            var file = (path, stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle));
            bool known = identities.TryGetValue(file, out string? identity);
            using IncrementalHash? hash = known ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int offset = 0; offset < size;)
            {
                Span<byte> piece = ROM.AsSpan(offset, Math.Min(256 * 1024, size - offset));
                stream.ReadExactly(piece);
                ToBigEndian(piece, signature);
                hash?.AppendData(piece);
                SwapWords(piece);
                offset += piece.Length;
            }
            return identity ?? (identities[file] = Convert.ToHexString(hash!.GetHashAndReset()));
        }

        private static void ToBigEndian(Span<byte> data, uint signature)
        {
            if (signature == 0x37804012)
            {
                Span<ushort> halves = MemoryMarshal.Cast<byte, ushort>(data);
                BinaryPrimitives.ReverseEndianness(halves, halves);
            }
            else if (signature == 0x40123780)
                SwapWords(data);
        }

        private static void SwapWords(Span<byte> data)
        {
            Span<uint> words = MemoryMarshal.Cast<byte, uint>(data);
            BinaryPrimitives.ReverseEndianness(words, words);
        }

        internal static int SaveLength(SaveKind kind) => kind switch
        {
            SaveKind.SRAM => 0x8000,
            SaveKind.EEPROM4K => 512,
            SaveKind.EEPROM16K => 2048,
            SaveKind.FlashRAM => 0x20000,
            _ => 0
        };

        // From any thread: the game may be writing its save meanwhile.
        public bool Flush()
        {
            lock (flushLock)
            {
                if (!Dirty || SaveReadOnly || SavePath.Length == 0 || SaveType == SaveKind.None)
                    return true;

                int length = SaveLength(SaveType);
                // Clean before the copy: a byte the game writes from here on marks it again.
                Dirty = false;
                Interlocked.MemoryBarrier();
                try
                {
                    byte[] fileData = new byte[length];
                    for (int i = 0; i < length; i++)
                        fileData[i] = Save[i ^ 3];
                    Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
                    using FileStream file = new(SavePath, FileMode.Create, FileAccess.Write, FileShare.None);
                    file.Write(fileData);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Dirty = true;
                    Error = ex.Message;
                    return false;
                }
            }
        }

        // A reset, before the console starts: the save file given meanwhile goes in. The one there
        // is written first; when either file fails, it stays.
        internal bool TakeNextSave()
        {
            if (NextSave is not { } next) return true;
            NextSave = null;
            if (!Flush()) return false;
            byte[] data = [];
            if (next.Path.Length != 0)
            {
                try
                {
                    data = File.ReadAllBytes(next.Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Error = ex.Message;
                    return false;
                }
                if (data.Length != SaveLength(next.Kind))
                {
                    Error = "The save file changed its size: " + next.Path;
                    return false;
                }
                SaveType = next.Kind;
            }
            for (int i = 0; i < Save.Length; i++)
                Save[i ^ 3] = i < data.Length ? data[i] : (byte)0xff;
            SavePath = next.Path;
            SaveReadOnly = next.ReadOnly;
            FlashMode = 0;
            FlashStatusValue = 0;
            FlashOffset = 0;
            Dirty = false;
            return true;
        }
    }
}
