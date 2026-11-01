using PX86.GBAEmulator.Memory;
using System.Security.Cryptography;
using System.Text;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Cartridge
    {
        private readonly Bus bus;
        private bool flash;
        private bool flash128;
        private bool flashID;
        private int flashStage;
        private int flashBank;

        // Maximum GBA cartridge space is allocated once with the console.
        // LoadGame fills the backing store; it never allocates a ROM-sized array.
        public readonly byte[] ROM = new byte[0x2000000];
        public int ROMSize;
        public readonly byte[] Save = new byte[0x20000];
        public string Title = string.Empty;
        public string Error = string.Empty;
        public string SavePath = string.Empty;
        public bool Dirty;

        public Cartridge(Bus memory)
        {
            bus = memory;
            Array.Fill(Save, (byte)0xff);
        }

        public int Load(string path)
        {
            Error = string.Empty;
            try
            {
                // Retain the previous game's battery data before reusing the ROM/save workspaces.
                Flush();
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 0xc0 || stream.Length > ROM.Length)
                {
                    Error = "Invalid GBA cartridge size.";
                    return -2;
                }
                int size = (int)stream.Length;
                stream.ReadExactly(ROM.AsSpan(0, size));
                LoadROM(size);
                Title = Path.GetFileNameWithoutExtension(path);
                string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(path))));
                SavePath = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameBoy Advance", "RomData", hash + ".bin");

                if (File.Exists(SavePath))
                {
                    using FileStream file = new(SavePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    int saveBytes = (int)Math.Min(file.Length, Save.Length);
                    file.ReadExactly(Save.AsSpan(0, saveBytes));
                }

                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return -2;
            }
        }

        public void Load(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 0xc0 || bytes.Length > ROM.Length) return;
            bytes.CopyTo(ROM, 0);
            LoadROM(bytes.Length);
        }

        private void LoadROM(int size)
        {
            ROMSize = size;
            ReadOnlySpan<byte> bytes = ROM.AsSpan(0, size);
            Title = System.Text.Encoding.ASCII.GetString(ROM, 0xa0, 12).TrimEnd('\0', ' ');
            flash128 = bytes.IndexOf("FLASH1M_V"u8) >= 0;
            flash = flash128 || bytes.IndexOf("FLASH_V"u8) >= 0 || bytes.IndexOf("FLASH512_V"u8) >= 0;
            flashStage = 0;
            flashBank = 0;
            flashID = false;
            ResetEEPROM(bytes.IndexOf("EEPROM_V"u8) >= 0);
            Dirty = false;
            Array.Fill(Save, (byte)0xff);

            // Cartridge ROM is read through Bus.cartridge.ROM, not an independently pinned memory mapping.
        }

        public byte ReadSave(uint address)
        {
            int offset = (int)(address & 0xffff);
            if (flashID && offset < 2)
                return offset == 0 ? (byte)(flash128 ? 0x62 : 0x32) : (byte)(flash128 ? 0x13 : 0x1b);

            return Save[flash ? offset + flashBank * 0x10000 : offset & 0x7fff];
        }

        public void WriteSave(uint address, byte value)
        {
            int offset = (int)(address & 0xffff);
            if (!flash)
            {
                Save[offset & 0x7fff] = value;
                Dirty = true;
                return;
            }

            if (flashStage == 3)
            {
                Save[offset + flashBank * 0x10000] &= value;
                Dirty = true;
                flashStage = 0;
                return;
            }

            if (flashStage == 4)
            {
                if (offset == 0 && flash128)
                    flashBank = value & 1;
                flashStage = 0;
                return;
            }

            if (value == 0xf0)
            {
                flashID = false;
                flashStage = 0;
                return;
            }

            switch (flashStage)
            {
                case 0:
                    if (offset == 0x5555 && value == 0xaa)
                        flashStage = 1;
                    break;

                case 1:
                    flashStage = offset == 0x2aaa && value == 0x55 ? 2 : 0;
                    break;

                case 2:
                    flashStage = 0;
                    if (offset != 0x5555)
                        break;

                    if (value == 0x90)
                        flashID = true;
                    if (value == 0xa0)
                        flashStage = 3;
                    if (value == 0xb0)
                        flashStage = 4;
                    if (value == 0x80)
                        flashStage = 5;
                    break;

                case 5:
                    flashStage = offset == 0x5555 && value == 0xaa ? 6 : 0;
                    break;

                case 6:
                    flashStage = offset == 0x2aaa && value == 0x55 ? 7 : 0;
                    break;

                case 7:
                    if (value == 0x10 && offset == 0x5555)
                    {
                        Array.Fill(Save, (byte)0xff);
                        Dirty = true;
                    }
                    else if (value == 0x30)
                    {
                        Array.Fill(Save, (byte)0xff, flashBank * 0x10000 + (offset & ~0xfff), 0x1000);
                        Dirty = true;
                    }

                    flashStage = 0;
                    break;
            }
        }

        public void Flush()
        {
            if (!Dirty || SavePath.Length == 0)
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
            int length = eeprom ? (eepromAddressBits == 6 ? 512 : 8192)
                : flash128 ? 0x20000 : flash ? 0x10000 : 0x8000;
            File.WriteAllBytes(SavePath, Save.AsSpan(0, length));
            Dirty = false;
        }
    }
}
