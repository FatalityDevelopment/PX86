using System;
using System.IO;
using PX86.NESEmulator.Memory;
using System.Security.Cryptography;
using System.Text;

namespace PX86.NESEmulator.HWController
{
    public sealed partial class Cartridge
    {
        private readonly Bus bus;
        // The single fixed ROM workspace contains PRG followed by CHR ROM.
        public readonly byte[] PRG = new byte[0x100000];
        // CHR here is the fixed writable CHR RAM workspace; CHR ROM is stored after PRG.
        public readonly byte[] CHR = new byte[0x2000];
        public readonly byte[] SaveRAM = new byte[0x20000];
        public int PRGSize;
        public int CHRSize;
        public int SaveRAMSize;
        public int Mapper;
        public int Submapper;
        public bool CHRRAM;
        public bool Battery;
        public bool FourScreen;
        public bool VerticalMirroring;
        public bool IRQ;
        public string Title = string.Empty;
        public string Error = string.Empty;
        private string savePath = string.Empty;
        private bool saveDirty, saveReadOnly;
        // A file given in place of the game's own, for this session: taken at the next launch.
        private (string Path, bool ReadOnly)? nextSave;
        public string SavePath => savePath;
        public bool SaveReadOnly => saveReadOnly;
        private int prgBank;
        private int chrBank;
        private byte mmc1Shift;
        private byte mmc1Control;
        private byte mmc1Prg;
        private byte mmc1Chr0;
        private byte mmc1Chr1;
        private byte mmc3Select;
        private byte mmc3RAMControl = 0x80;
        private readonly byte[] mmc3Banks = new byte[8];
        private int mmc3Counter, mmc3Reload;
        private bool mmc3ReloadPending, mmc3IRQEnabled;
        private long lastMMC1Write;
        private int axromPage;

        public Cartridge(Bus memory) { bus = memory; }

        public int Load(string path)
        {
            Error = string.Empty;
            Flush();
            PRGSize = CHRSize = SaveRAMSize = 0;
            if (!File.Exists(path))
            {
                Error = "NES cartridge file does not exist: " + path;
                return -2;
            }
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Span<byte> header = stackalloc byte[16];
                if (stream.Length < header.Length) return -2;
                stream.ReadExactly(header);
                if (header[0] != 'N' || header[1] != 'E' || header[2] != 'S' || header[3] != 0x1A)
                {
                    Error = "NES cartridge must have a valid iNES/NES 2.0 header.";
                    return -2;
                }
                bool nes2 = (header[7] & 0x0C) == 0x08;
                Mapper = (header[6] >> 4) | (header[7] & 0xF0);
                if (nes2) Mapper |= (header[8] & 0x0F) << 8;
                Submapper = nes2 ? header[8] >> 4 : 0;
                if (Mapper is not (0 or 1 or 2 or 3 or 4 or 7 or 66))
                {
                    Error = $"NES mapper {Mapper} is not implemented; cartridge was not loaded.";
                    return -2;
                }
                int prgSize = header[4] * 0x4000;
                int chrSize = header[5] * 0x2000;
                if (nes2)
                {
                    if (((header[9] & 15) == 15 && (header[4] >> 2) > 20) ||
                        ((header[9] >> 4) == 15 && (header[5] >> 2) > 20))
                    {
                        Error = "NES cartridge exceeds the fixed ROM workspace.";
                        return -2;
                    }
                    prgSize = (header[9] & 15) == 15
                        ? (1 << (header[4] >> 2)) * ((header[4] & 3) * 2 + 1)
                        : ((header[9] & 15) << 8 | header[4]) * 0x4000;
                    chrSize = (header[9] >> 4) == 15
                        ? (1 << (header[5] >> 2)) * ((header[5] & 3) * 2 + 1)
                        : ((header[9] >> 4) << 8 | header[5]) * 0x2000;
                }
                int offset = 16 + ((header[6] & 4) != 0 ? 512 : 0);
                if (prgSize == 0 || (long)prgSize + chrSize > PRG.Length || (long)offset + prgSize + chrSize > stream.Length)
                {
                    Error = "NES cartridge declares invalid or truncated PRG/CHR ROM sizes.";
                    return -2;
                }
                PRGSize = prgSize;
                CHRRAM = chrSize == 0;
                CHRSize = CHRRAM ? CHR.Length : chrSize;
                stream.Position = offset;
                stream.ReadExactly(PRG.AsSpan(0, PRGSize));
                if (CHRRAM) Array.Clear(CHR);
                else stream.ReadExactly(PRG.AsSpan(PRGSize, CHRSize));
                Battery = (header[6] & 2) != 0;
                FourScreen = (header[6] & 8) != 0;
                VerticalMirroring = (header[6] & 1) != 0;
                int ramSize = nes2 && (header[10] & 0x0F) != 0 ? (64 << (header[10] & 0x0F)) : 0x2000;
                SaveRAMSize = Math.Clamp(ramSize, 0x2000, SaveRAM.Length);
                SaveRAM.AsSpan(0, SaveRAMSize).Clear();
                Title = Path.GetFileNameWithoutExtension(path);
                string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(path))));
                savePath = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Nintendo", "RomData", hash + ".bin");
                saveDirty = saveReadOnly = false;
                nextSave = null;
                if (Battery && File.Exists(savePath)) ReadSave(savePath);
                if ((header[6] & 4) != 0)
                {
                    // iNES trainers initialize CPU $7000-$71FF before reset.
                    stream.Position = 16;
                    stream.ReadExactly(SaveRAM.AsSpan(0x1000, 512));
                }
            }
            catch (IOException ex) { Error = ex.Message; return -2; }
            catch (UnauthorizedAccessException ex) { Error = ex.Message; return -2; }
            Reset();
            return 0;
        }

        public void Reset()
        {
            prgBank = chrBank = axromPage = 0;
            mmc1Shift = 0x10;
            mmc1Control = 0x0C;
            mmc1Prg = mmc1Chr0 = mmc1Chr1 = 0;
            mmc3Select = 0;
            mmc3RAMControl = 0x80;
            Array.Clear(mmc3Banks);
            mmc3Counter = mmc3Reload = 0;
            mmc3ReloadPending = mmc3IRQEnabled = IRQ = false;
            lastMMC1Write = -10;
        }

        private void ReadSave(string path)
        {
            using FileStream save = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            save.ReadExactly(SaveRAM.AsSpan(0, (int)Math.Min(save.Length, SaveRAMSize)));
        }

        public void Flush()
        {
            try { WriteSave(false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // The save into its file when it changed (create: or when it has no file yet).
        public void WriteSave(bool create)
        {
            if (!Battery || SaveRAMSize == 0 || savePath.Length == 0 || saveReadOnly) return;
            if (!saveDirty && !(create && !File.Exists(savePath))) return;
            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
            using (FileStream file = new(savePath, FileMode.Create, FileAccess.Write, FileShare.None))
                file.Write(SaveRAM.AsSpan(0, SaveRAMSize));
            saveDirty = false;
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
                SaveRAM.AsSpan(0, SaveRAMSize).Clear();
                savePath = next.Path;
                saveReadOnly = next.ReadOnly;
                saveDirty = false;
                ReadSave(savePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "NES cartridge save not changed: " + ex.Message);
            }
        }

        public byte ReadCPU(int address)
        {
            if (address is >= 0x6000 and < 0x8000 &&
                (Mapper == 1 && (mmc1Prg & 0x10) != 0 || Mapper == 4 && (mmc3RAMControl & 0x80) == 0))
                return bus.openBus;
            if (address < 0x8000)
                return address >= 0x6000 && SaveRAMSize > 0 ? SaveRAM[(address - 0x6000) % SaveRAMSize] : (byte)0xFF;
            return PRG[PrgOffset(address)];
        }

        // The PRG RAM byte a CPU address $6000-$7FFF reads (or writes) now; -1 for none
        // (disabled or absent).
        public int SaveOffset(int address, bool write)
        {
            if (Mapper == 1 && (mmc1Prg & 0x10) != 0 ||
                Mapper == 4 && (write ? (mmc3RAMControl & 0xC0) != 0x80 : (mmc3RAMControl & 0x80) == 0) || SaveRAMSize == 0)
                return -1;
            return (address - 0x6000) % SaveRAMSize;
        }

        // The PRG-ROM byte a CPU address $8000-$FFFF reads under the current banking.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public int PrgOffset(int address)
        {
            int offset = address - 0x8000;
            if (Mapper == 1)
            {
                int mode = (mmc1Control >> 2) & 3;
                if (mode < 2) return ((mmc1Prg & 0x0E) * 0x4000 + offset) % PRGSize;
                int bank = offset < 0x4000 ? (mode == 2 ? 0 : mmc1Prg & 0x0F) : (mode == 2 ? mmc1Prg & 0x0F : PRGSize / 0x4000 - 1);
                return (bank * 0x4000 + (offset & 0x3FFF)) % PRGSize;
            }
            if (Mapper == 2)
            {
                int bank = offset < 0x4000 ? prgBank : PRGSize / 0x4000 - 1;
                return (bank * 0x4000 + (offset & 0x3FFF)) % PRGSize;
            }
            if (Mapper == 4)
            {
                int count = Math.Max(1, PRGSize / 0x2000);
                int slot = offset >> 13;
                int bank = slot switch
                {
                    0 => (mmc3Select & 0x40) != 0 ? count - 2 : mmc3Banks[6],
                    1 => mmc3Banks[7],
                    2 => (mmc3Select & 0x40) != 0 ? mmc3Banks[6] : count - 2,
                    _ => count - 1
                };
                return ((bank % count) * 0x2000 + (offset & 0x1FFF)) % PRGSize;
            }
            if (Mapper == 7 || Mapper == 66)
            {
                int bank = Mapper == 7 ? prgBank : prgBank & 3;
                return (bank * 0x8000 + offset) % PRGSize;
            }
            return offset % PRGSize;
        }

        public void WriteCPU(int address, byte value)
        {
            if (address >= 0x6000 && address < 0x8000)
            {
                if (Mapper == 1 && (mmc1Prg & 0x10) != 0 || Mapper == 4 && (mmc3RAMControl & 0xC0) != 0x80)
                    return;
                if (SaveRAMSize != 0)
                {
                    int offset = (address - 0x6000) % SaveRAMSize;
                    if (SaveRAM[offset] != value)
                    {
                        SaveRAM[offset] = value;
                        if (Battery) saveDirty = true;
                    }
                }
                return;
            }
            if (address < 0x8000) return;
            bus.ppu.FlushRaster();
            if (Mapper == 1)
            {
                if (bus.Cycles - lastMMC1Write == 1) return;
                lastMMC1Write = bus.Cycles;
                if ((value & 0x80) != 0) { mmc1Shift = 0x10; mmc1Control |= 0x0C; return; }
                bool commit = (mmc1Shift & 1) != 0;
                mmc1Shift = (byte)((mmc1Shift >> 1) | ((value & 1) << 4));
                if (commit)
                {
                    switch ((address >> 13) & 3)
                    {
                        case 0: mmc1Control = mmc1Shift; break;
                        case 1: mmc1Chr0 = mmc1Shift; break;
                        case 2: mmc1Chr1 = mmc1Shift; break;
                        case 3: mmc1Prg = mmc1Shift; break;
                    }
                    mmc1Shift = 0x10;
                    bus.ppu.InvalidateCHR();
                }
            }
            else if (Mapper == 2) prgBank = value & 0x0F;
            else if (Mapper == 3) { chrBank = value & 3; bus.ppu.InvalidateCHR(); }
            else if (Mapper == 7) { prgBank = value & 7; axromPage = (value >> 4) & 1; }
            else if (Mapper == 66) { prgBank = (value >> 4) & 3; chrBank = value & 3; bus.ppu.InvalidateCHR(); }
            else if (Mapper == 4)
            {
                switch (address & 0xE001)
                {
                    case 0x8000: mmc3Select = value; bus.ppu.InvalidateCHR(); break;
                    case 0x8001: mmc3Banks[mmc3Select & 7] = value; bus.ppu.InvalidateCHR(); break;
                    case 0xA000: if (!FourScreen) VerticalMirroring = (value & 1) == 0; break;
                    case 0xA001: mmc3RAMControl = value; break;
                    case 0xC000: mmc3Reload = value; break;
                    case 0xC001: mmc3ReloadPending = true; break;
                    case 0xE000: mmc3IRQEnabled = IRQ = false; break;
                    case 0xE001: mmc3IRQEnabled = true; break;
                }
            }
        }

        public int Nametable(int address)
        {
            int table = ((address - 0x2000) & 0xFFF) >> 10;
            if (FourScreen) return (table << 10) | (address & 0x3FF);
            if (Mapper == 7) return (axromPage << 10) | (address & 0x3FF);
            if (Mapper == 1)
            {
                int mode = mmc1Control & 3;
                if (mode < 2) return (mode << 10) | (address & 0x3FF);
                return ((mode == 2 ? table & 1 : table >> 1) << 10) | (address & 0x3FF);
            }
            return ((VerticalMirroring ? table & 1 : table >> 1) << 10) | (address & 0x3FF);
        }

        private int MapCHR(int address)
        {
            int size = CHRSize;
            if (Mapper == 1)
            {
                int bank = (mmc1Control & 0x10) == 0 ? (mmc1Chr0 & 0x1E) * 0x1000 + address
                    : (address < 0x1000 ? mmc1Chr0 : mmc1Chr1) * 0x1000 + (address & 0xFFF);
                return bank % size;
            }
            if (Mapper == 4)
            {
                int slot = address >> 10;
                int bank;
                if ((mmc3Select & 0x80) == 0)
                    bank = slot < 2 ? (mmc3Banks[0] & 0xFE) + slot : slot < 4 ? (mmc3Banks[1] & 0xFE) + slot - 2 : mmc3Banks[slot - 2];
                else
                    bank = slot >= 4 ? (slot < 6 ? (mmc3Banks[0] & 0xFE) + slot - 4 : (mmc3Banks[1] & 0xFE) + slot - 6) : mmc3Banks[slot + 2];
                return (bank * 0x400 + (address & 0x3FF)) % size;
            }
            return ((Mapper == 3 || Mapper == 66 ? chrBank * 0x2000 : 0) + address) % size;
        }

        public byte ReadCHR(int address) => CHRRAM ? CHR[MapCHR(address & 0x1FFF)] : PRG[PRGSize + MapCHR(address & 0x1FFF)];
        public void WriteCHR(int address, byte value)
        {
            if (!CHRRAM) return;
            CHR[MapCHR(address & 0x1FFF)] = value;
            bus.ppu.InvalidateCHR();
        }

        // MMC3 scanline IRQ is clocked on the PPU A12 rising edge after a low period.
        public void ClockA12()
        {
            if (Mapper != 4) return;
            if (mmc3Counter == 0 || mmc3ReloadPending) mmc3Counter = mmc3Reload;
            else mmc3Counter--;
            mmc3ReloadPending = false;
            if (mmc3Counter == 0 && mmc3IRQEnabled) IRQ = true;
        }
    }
}
