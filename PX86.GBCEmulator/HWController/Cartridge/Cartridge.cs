using System.Text;
using System.Security.Cryptography;
using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Cartridge
    {
        private readonly Bus bus;
        // Fixed cartridge workspace is owned by the console, not the loaded game.
        public readonly byte[] ROM = new byte[0x800000];
        public readonly byte[] Save = new byte[0x20000];
        public int ROMSize;
        public int SaveSize;
        public string Title = string.Empty;
        public string Error = string.Empty;
        public string SavePath = string.Empty;
        public bool ColorSupported, ColorOnly, Dirty;
        private bool mbc1Multicart;
        private int mapper, romLow, romHigh, ramBank, mode;
        private bool ramEnabled, battery, rtcPresent, rumble;
        // A file given in place of the game's own, for this session: taken at the next launch.
        private (string Path, bool ReadOnly)? nextSave;
        public bool SaveReadOnly { get; private set; }
        // The clock's registers and the time they were kept at follow the save memory.
        private const int RTCBytes = 13;
        public int SaveFileSize => battery ? SaveSize + (rtcPresent ? RTCBytes : 0) : 0;

        public Cartridge(Bus memory) { bus = memory; }

        public int Load(string path)
        {
            try
            {
                // Preserve battery-backed data if the host changes cartridges without exiting.
                Flush();
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 0x8000 || stream.Length > ROM.Length || stream.Length % 0x4000 != 0)
                {
                    Error = "Invalid Game Boy cartridge size.";
                    return -2;
                }

                // Loading into the existing ROM workspace avoids a cartridge-sized allocation.
                int length = (int)stream.Length;
                stream.ReadExactly(ROM.AsSpan(0, length));
                int result = Load(ROM.AsSpan(0, length));
                if (result < 0) return result;
                Title = Path.GetFileNameWithoutExtension(path);
                string name = Path.GetFileName(path);
                string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)));
                SavePath = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameBoy Color", "RomData", hash + ".bin");
                if (battery && File.Exists(SavePath)) ReadSave(SavePath);
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return -2;
            }
        }

        public int Load(ReadOnlySpan<byte> bytes)
        {
            Error = string.Empty;
            SavePath = string.Empty;
            SaveReadOnly = false;
            nextSave = null;
            if (bytes.Length < 0x8000 || bytes.Length > ROM.Length || bytes.Length % 0x4000 != 0)
            {
                Error = "Invalid Game Boy cartridge size.";
                return -2;
            }
            int type = bytes[0x147];
            mapper = type switch
            {
                0 or 8 or 9 => 0,
                1 or 2 or 3 => 1,
                5 or 6 => 2,
                >= 0x0F and <= 0x13 => 3,
                >= 0x19 and <= 0x1E => 5,
                _ => -1
            };
            if (mapper < 0)
            {
                Error = $"Cartridge controller 0x{type:X2} is not supported.";
                return -2;
            }
            if (!bytes.Overlaps(ROM.AsSpan(), out int sourceOffset) || sourceOffset != 0) bytes.CopyTo(ROM);
            ROMSize = bytes.Length;
            mbc1Multicart = false;
            if (mapper == 1 && ROMSize == 0x100000 &&
                bytes.Slice(0x104, 48).IndexOfAnyExcept((byte)0) >= 0 &&
                bytes.Slice(0x104, 48).SequenceEqual(bytes.Slice(0x40104, 48)))
            {
                byte checksum = 0;
                for (int i = 0x40134; i <= 0x4014C; i++)
                    checksum = (byte)(checksum - bytes[i] - 1);
                mbc1Multicart = checksum == bytes[0x4014D];
            }
            ColorSupported = (bytes[0x143] & 0x80) != 0;
            ColorOnly = bytes[0x143] == 0xC0;
            Title = Encoding.ASCII.GetString(bytes.Slice(0x134, ColorSupported ? 15 : 16)).TrimEnd('\0', ' ');
            battery = type is 3 or 6 or 9 or 0x0F or 0x10 or 0x13 or 0x1B or 0x1E;
            rtcPresent = type is 0x0F or 0x10;
            rumble = type is >= 0x1C and <= 0x1E;
            SaveSize = mapper == 2 ? 512 : bytes[0x149] switch
            {
                1 => 0x800, 2 => 0x2000, 3 => 0x8000, 4 => 0x20000, 5 => 0x10000, _ => 0
            };
            ClearSave();
            ResetBanks();
            return 0;
        }

        public void ResetBanks()
        {
            romLow = 1;
            romHigh = ramBank = mode = 0;
            ramEnabled = mapper == 0;
            latchValue = 0xFF;
        }

        public byte ReadROM(ushort address)
        {
            if (ROMSize == 0) return 0xFF;
            int bankShift = mbc1Multicart ? 4 : 5;
            int bank = address < 0x4000 ? (mapper == 1 && mode == 1 ? romHigh << bankShift : 0)
                : mapper == 1 ? (romHigh << bankShift) | (romLow & (mbc1Multicart ? 15 : 31))
                : mapper == 5 ? (romHigh << 8) | romLow : romLow;
            int physical = bank * 0x4000 + (address & 0x3FFF);
            return ROM[physical % ROMSize];
        }

        // The ROM byte a CPU address $0000-$7FFF reads under the current banking.
        public int RomOffset(ushort address)
        {
            int bankShift = mbc1Multicart ? 4 : 5;
            int bank = address < 0x4000 ? (mapper == 1 && mode == 1 ? romHigh << bankShift : 0)
                : mapper == 1 ? (romHigh << bankShift) | (romLow & (mbc1Multicart ? 15 : 31))
                : mapper == 5 ? (romHigh << 8) | romLow : romLow;
            return (bank * 0x4000 + (address & 0x3FFF)) % ROMSize;
        }

        // The save RAM byte a CPU address $A000-$BFFF reads now; -1 for none (disabled, RTC).
        public int SaveOffset(ushort address)
        {
            if (!ramEnabled || SaveSize == 0 || mapper == 3 && ramBank > 3) return -1;
            int bank = mapper == 1 ? (mode == 1 ? romHigh : 0) : ramBank;
            return mapper == 2 ? address & 511 : (bank * 0x2000 + (address & 0x1FFF)) % SaveSize;
        }

        public void WriteControl(ushort address, byte value)
        {
            switch (mapper)
            {
                case 1:
                    if (address < 0x2000) ramEnabled = (value & 15) == 10;
                    else if (address < 0x4000) romLow = Math.Max(1, value & 31);
                    else if (address < 0x6000) romHigh = value & 3;
                    else mode = value & 1;
                    break;
                case 2:
                    if (address >= 0x4000) break;
                    if ((address & 0x100) == 0) ramEnabled = (value & 15) == 10;
                    else romLow = Math.Max(1, value & 15);
                    break;
                case 3:
                    if (address < 0x2000) ramEnabled = (value & 15) == 10;
                    else if (address < 0x4000) romLow = Math.Max(1, value & 127);
                    else if (address < 0x6000) ramBank = value;
                    else
                    {
                        if (latchValue == 0 && value == 1)
                            Array.Copy(rtc, latchedRTC, 5);
                        latchValue = value;
                    }
                    break;
                case 5:
                    if (address < 0x2000) ramEnabled = (value & 15) == 10;
                    else if (address < 0x3000) romLow = value;
                    else if (address < 0x4000) romHigh = value & 1;
                    else if (address < 0x6000) ramBank = value & (rumble ? 7 : 15);
                    break;
            }
        }

        public byte ReadRAM(ushort address)
        {
            if (!ramEnabled) return 0xFF;
            if (mapper == 3 && ramBank >= 8 && ramBank <= 12)
                return rtcPresent ? latchedRTC[ramBank - 8] : (byte)0xFF;
            if (SaveSize == 0 || mapper == 3 && ramBank > 3) return 0xFF;
            int bank = mapper == 1 ? (mode == 1 ? romHigh : 0) : ramBank;
            int offset = mapper == 2 ? address & 511 : (bank * 0x2000 + (address & 0x1FFF)) % SaveSize;
            return mapper == 2 ? (byte)(Save[offset] | 0xF0) : Save[offset];
        }

        public void WriteRAM(ushort address, byte value)
        {
            if (!ramEnabled) return;
            if (mapper == 3 && ramBank >= 8 && ramBank <= 12)
            {
                if (!rtcPresent) return;
                rtc[ramBank - 8] = (byte)(value & (ramBank == 12 ? 0xC1 : ramBank == 10 ? 31 : ramBank == 11 ? 255 : 63));
                if (ramBank == 8) rtcCycles = 0;
                Dirty = true;
                return;
            }
            if (SaveSize == 0 || mapper == 3 && ramBank > 3) return;
            int bank = mapper == 1 ? (mode == 1 ? romHigh : 0) : ramBank;
            int offset = mapper == 2 ? address & 511 : (bank * 0x2000 + (address & 0x1FFF)) % SaveSize;
            Save[offset] = mapper == 2 ? (byte)(value & 15) : value;
            Dirty = true;
        }

        private void ClearSave()
        {
            Save.AsSpan(0, SaveSize).Fill(0xFF);
            Array.Clear(rtc);
            Array.Clear(latchedRTC);
            rtcCycles = 0;
            Dirty = false;
        }

        private void ReadSave(string path)
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            int savedBytes = (int)Math.Min(file.Length, SaveSize);
            file.ReadExactly(Save.AsSpan(0, savedBytes));
            if (rtcPresent && file.Length >= SaveSize + RTCBytes)
            {
                file.Position = SaveSize;
                Span<byte> rtcData = stackalloc byte[RTCBytes];
                file.ReadExactly(rtcData);
                LoadRTC(rtcData);
            }
        }

        // A save no game wrote: the memory as a new cartridge has it, its clock starting now.
        public void WriteBlankSave(FileStream file)
        {
            byte[] blank = new byte[SaveFileSize];
            blank.AsSpan(0, SaveSize).Fill(0xFF);
            if (rtcPresent) BitConverter.TryWriteBytes(blank.AsSpan(SaveSize + 5), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            file.Write(blank);
        }

        public void InsertSave(string path, bool readOnly) => nextSave = (path, readOnly);

        // At a launch, with the console off: the save a debugger gave goes in, the old one to its
        // own file first (it stays when it cannot be written).
        public void ChangeSave()
        {
            if (nextSave is not { } next) return;
            nextSave = null;
            try
            {
                WriteSave(false);
                ClearSave();
                SavePath = next.Path;
                SaveReadOnly = next.ReadOnly;
                ReadSave(SavePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "GBC cartridge save not changed: " + ex.Message);
            }
        }

        public void Flush() => WriteSave(false);

        // The save into its file when it changed (create: or when it has no file yet).
        public void WriteSave(bool create)
        {
            if (!battery || string.IsNullOrEmpty(SavePath) || SaveReadOnly) return;
            if (!Dirty && !rtcPresent && !(create && !File.Exists(SavePath))) return;
            Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
            using FileStream file = new(SavePath, FileMode.Create, FileAccess.Write, FileShare.None);
            file.Write(Save.AsSpan(0, SaveSize));
            if (rtcPresent)
            {
                Span<byte> rtcData = stackalloc byte[RTCBytes];
                SaveRTC(rtcData);
                file.Write(rtcData);
            }
            Dirty = false;
        }
    }
}
