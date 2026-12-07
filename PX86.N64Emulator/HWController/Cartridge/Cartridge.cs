using System.Buffers.Binary;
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
                stream.ReadExactly(ROM.AsSpan(0, size));
                uint signature = BinaryPrimitives.ReadUInt32BigEndian(ROM);
                if (signature == 0x37804012)
                {
                    for (int i = 0; i < size; i += 2)
                        (ROM[i], ROM[i + 1]) = (ROM[i + 1], ROM[i]);
                }
                else if (signature == 0x40123780)
                {
                    for (int i = 0; i < size; i += 4)
                    {
                        (ROM[i], ROM[i + 3]) = (ROM[i + 3], ROM[i]);
                        (ROM[i + 1], ROM[i + 2]) = (ROM[i + 2], ROM[i + 1]);
                    }
                }
                else if (signature != 0x80371240)
                {
                    Error = "Unrecognized Nintendo 64 cartridge byte order.";
                    return -2;
                }

                Title = Encoding.ASCII.GetString(ROM, 0x20, 20).TrimEnd('\0', ' ');
                if (Title.Length == 0)
                    Title = Path.GetFileNameWithoutExtension(path);
                Region = ROM[0x3e];
                string gameId = Encoding.ASCII.GetString(ROM, 0x3b, 3);
                EepromKind = Eeprom16KGames.Contains(gameId) ||
                    (Region == (byte)'J' && gameId is "ND3" or "ND4")
                    ? SaveKind.EEPROM16K : SaveKind.EEPROM4K;
                SaveType = saveType;
                FlashMode = 0;
                FlashStatusValue = 0;
                FlashOffset = 0;
                Array.Fill(Save, (byte)0xff);
                string identity = Convert.ToHexString(SHA256.HashData(ROM.AsSpan(0, size)));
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
                // Host backing is stored as native 32-bit words. Both cartridge
                // and RDRAM instruction words are then read directly by the CPU.
                for (int i = 0; i < size; i += 4)
                {
                    (ROM[i], ROM[i + 3]) = (ROM[i + 3], ROM[i]);
                    (ROM[i + 1], ROM[i + 2]) = (ROM[i + 2], ROM[i + 1]);
                }
                for (int i = 0; i < Save.Length; i += 4)
                {
                    (Save[i], Save[i + 3]) = (Save[i + 3], Save[i]);
                    (Save[i + 1], Save[i + 2]) = (Save[i + 2], Save[i + 1]);
                }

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

        public bool Flush()
        {
            if (!Dirty || SavePath.Length == 0 || SaveType == SaveKind.None)
                return true;

            int length = SaveType switch
            {
                SaveKind.SRAM => 0x8000,
                SaveKind.EEPROM4K => 512,
                SaveKind.EEPROM16K => 2048,
                SaveKind.FlashRAM => 0x20000,
                _ => 0
            };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
                using FileStream file = new(SavePath, FileMode.Create, FileAccess.Write, FileShare.None);
                byte[] fileData = new byte[length];
                for (int i = 0; i < length; i += 4)
                {
                    fileData[i] = Save[i + 3];
                    fileData[i + 1] = Save[i + 2];
                    fileData[i + 2] = Save[i + 1];
                    fileData[i + 3] = Save[i];
                }
                file.Write(fileData);
                Dirty = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return false;
            }
        }
    }
}
