using System;
using System.Security.Cryptography;
using System.IO;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class Cartridge
    {
        private readonly Bus bus;

        public readonly byte[] ROM = new byte[0x600000];
        public readonly byte[] SRAM = new byte[0x80000];
        public int ROMSize;
        public int SRAMSize;
        public bool HiROM;
        public bool ExtendedROM;
        public bool PAL;
        public long MasterClock => PAL ? 21_281_370 : 21_477_272;
        public int Scanlines => PAL ? 312 : 262;
        public bool FastROM;
        public byte MapMode;
        public byte Chipset;
        public bool SuperFX;
        public string Title = string.Empty;
        public string? SaveFile;
        public bool Dirty;
        // A file given in place of the game's own, for this session: taken at the next launch.
        private (string Path, bool ReadOnly)? nextSave;
        public bool SaveReadOnly { get; private set; }
        // The header's chip set says whether a battery keeps the RAM.
        public bool Battery => SRAMSize != 0 && (Chipset & 15) is 2 or 5 or 6 or 9 or 10;

        public Cartridge(Bus memory)
        {
            bus = memory;
        }

        public int Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return -2;

            // Preserve the previous cartridge before replacing its mapped RAM.
            if (Save() < 0)
                return -2;

            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 0x8000 || stream.Length > ROM.Length + 512)
                    return -2;
                int headerSize = (stream.Length & 0x7FFF) == 512 ? 512 : 0;
                int size = (int)stream.Length - headerSize;
                if (size < 0x8000 || size > ROM.Length)
                    return -2;
                stream.Position = headerSize;
                stream.ReadExactly(ROM.AsSpan(0, size));
                int result = Load(ROM.AsSpan(0, size));
                if (result != 0)
                    return result;
            }
            catch (IOException) { return -2; }
            catch (UnauthorizedAccessException) { return -2; }
            catch (ArgumentException) { return -2; }

            string hash = Convert.ToHexString(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(path))));
            SaveFile = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Super Nintendo", "RomData", hash + ".bin");
            SaveReadOnly = false;
            nextSave = null;
            Dirty = false;
            if (SRAMSize == 0 || !File.Exists(SaveFile))
                return 0;

            try
            {
                ReadSave(SaveFile);
            }
            catch (IOException)
            {
                return -2;
            }
            catch (UnauthorizedAccessException)
            {
                return -2;
            }
            catch (ArgumentException)
            {
                return -2;
            }

            return 0;
        }

        public int Load(byte[] image)
        {
            if (image == null) return -2;
            int headerSize = (image.Length & 0x7FFF) == 512 ? 512 : 0;
            return Load(image.AsSpan(headerSize));
        }

        private int Load(ReadOnlySpan<byte> rom)
        {
            if (rom.Length < 0x8000 || rom.Length > ROM.Length)
                return -2;

            int loScore = ScoreHeader(rom, 0x7FC0, false);
            int hiScore = ScoreHeader(rom, 0xFFC0, true);
            bool hiROM = rom.Length >= 0x10000 && hiScore > loScore;
            int header = hiROM ? 0xFFC0 : 0x7FC0;
            int bestScore = hiROM ? hiScore : loScore;
            ReadOnlySpan<int> extendedHeaders = stackalloc int[] { 0x407FC0, 0x40FFC0 };
            foreach (int extended in extendedHeaders)
            {
                if (extended + 0x40 > rom.Length) continue;
                bool candidateHi = (extended & 0x8000) != 0;
                int score = ScoreHeader(rom, extended, candidateHi);
                if (score <= bestScore) continue;
                bestScore = score;
                header = extended;
                hiROM = candidateHi;
            }
            byte mode = rom[header + 0x15];
            byte chipset = rom[header + 0x16];
            int sizeCode = rom[header + 0x18];
            int sramSize = sizeCode > 0 && sizeCode <= 13 ? 1024 << sizeCode : 0;
            bool hasSuperFX = chipset == 0x13 || chipset == 0x14 || chipset == 0x15 || chipset == 0x1A;
            if (hasSuperFX && sramSize < 0x20000) sramSize = 0x20000;
            if (sramSize > SRAM.Length) return -2;

            int result = Load(rom, hiROM, sramSize);
            if (result != 0) return result;

            MapMode = mode;
            ExtendedROM = header >= 0x400000;
            byte region = rom[header + 0x19];
            PAL = region is not (0 or 1 or 0x0B or 0x0D or 0x0F or 0x10);
            Chipset = chipset;
            SuperFX = hasSuperFX;
            FastROM = (mode & 0x10) != 0;
            Title = System.Text.Encoding.ASCII.GetString(rom.Slice(header, 21)).TrimEnd('\0', ' ');
            SaveFile = null;
            Dirty = false;
            bus.InitializeMap();
            return 0;
        }

        public int Load(byte[] rom, bool hiROM, int sramSize)
        {
            if (rom == null) return -2;
            return Load(rom.AsSpan(), hiROM, sramSize);
        }

        private int Load(ReadOnlySpan<byte> rom, bool hiROM, int sramSize)
        {
            if (rom.Length == 0 || rom.Length > ROM.Length || sramSize < 0 || sramSize > SRAM.Length)
                return -2;

            if (!rom.Overlaps(ROM.AsSpan(), out int sourceOffset) || sourceOffset != 0)
                rom.CopyTo(ROM);
            ROMSize = rom.Length;
            SRAMSize = sramSize;
            SRAM.AsSpan(0, SRAMSize).Clear();
            HiROM = hiROM;
            ExtendedROM = false;
            PAL = false;
            FastROM = false;
            MapMode = (byte)(hiROM ? 0x21 : 0x20);
            Chipset = 0;
            SuperFX = false;
            SaveFile = null;
            Dirty = false;
            bus.InitializeMap();
            return 0;
        }

        // The host loads the next cartridge through LoadGame(). A stopped
        // backend must not retain a previous game's ROM, SRAM or mapper state.
        public void Unload()
        {
            ROMSize = 0;
            SRAMSize = 0;
            bus.InitializeMap();
            HiROM = false;
            ExtendedROM = false;
            PAL = false;
            FastROM = false;
            MapMode = 0;
            Chipset = 0;
            SuperFX = false;
            Title = string.Empty;
            SaveFile = null;
            Dirty = false;
        }

        private void ReadSave(string path)
        {
            using FileStream save = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            save.ReadExactly(SRAM.AsSpan(0, (int)Math.Min(save.Length, SRAMSize)));
        }

        // The save into its file when it changed (create: or when it has no file yet).
        public void WriteSave(bool create)
        {
            if (SRAMSize == 0 || SaveFile == null || SaveReadOnly) return;
            if (!Dirty && !(create && !File.Exists(SaveFile))) return;
            Directory.CreateDirectory(Path.GetDirectoryName(SaveFile)!);
            using (FileStream file = new(SaveFile, FileMode.Create, FileAccess.Write, FileShare.None))
                file.Write(SRAM.AsSpan(0, SRAMSize));
            Dirty = false;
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
                SRAM.AsSpan(0, SRAMSize).Clear();
                SaveFile = next.Path;
                SaveReadOnly = next.ReadOnly;
                Dirty = false;
                ReadSave(SaveFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "SNES cartridge save not changed: " + ex.Message);
            }
        }

        public int Save()
        {
            try
            {
                WriteSave(false);
            }
            catch (IOException)
            {
                return -2;
            }
            catch (UnauthorizedAccessException)
            {
                return -2;
            }
            catch (ArgumentException)
            {
                return -2;
            }

            return 0;
        }

        private static int ScoreHeader(ReadOnlySpan<byte> rom, int header, bool hiROM)
        {
            if (header + 0x40 > rom.Length)
                return -1;

            int score = 0;
            byte mode = rom[header + 0x15];
            int mapping = mode & 0x0F;

            if (hiROM ? mapping == 1 || (header >= 0x400000 && mapping == 5) : mapping == 0)
                score += 8;
            else if (mapping <= 1)
                score += 2;
            else
                score -= 4; // Keep nonstandard mapper headers eligible for best-effort loading.

            ushort checksum = (ushort)(rom[header + 0x1E] | (rom[header + 0x1F] << 8));
            ushort complement = (ushort)(rom[header + 0x1C] | (rom[header + 0x1D] << 8));

            if ((checksum ^ complement) == 0xFFFF && checksum != 0)
                score += 4;

            ushort reset = (ushort)(rom[header + 0x3C] | (rom[header + 0x3D] << 8));
            if (reset >= 0x8000)
                score += 4;
            else
                score -= 8;

            for (int i = 0; i < 21; i++)
            {
                byte value = rom[header + i];
                if (value is >= 0x20 and <= 0x7E || value == 0)
                    score++;
            }

            return score;
        }
    }
}
