using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using PX86.NDSEmulator.Memory;
using Hardware = PX86.NDSEmulator.HWController.HWController;

namespace PX86.NDSEmulator.SaveStates
{
    // Same archive convention as the PS2 emulator: one verified binary entry per hardware owner.
    // Only emulator state is stored; native Vulkan and WASAPI resources remain owned by the host.
    public static unsafe class SaveState
    {

        private const int FormatVersion = 3; // Before: only hashes of the BIOSes (bios9, bios7)
        private static readonly string[] Sections = ["bios", "memory", "arm9", "arm7", "arm9-cpuio", "arm7-cpuio", "arm9-timers", "arm7-timers", "arm9-dma", "arm7-dma", "division", "sqrt", "rtc", "wifi", "spu", "ipc", "spi", "power", "touch", "firmware", "cartridge", "backup", "controller", "ppu", "geometry"];

        private static void WriteSection(BinaryWriter w, string section, Hardware hw)
        {
            switch (section)
            {
                // A state continues on the BIOS it was made with, whichever is in use.
                case "bios":
                    StateData.Write(w, RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS);
                    StateData.Write(w, RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS);
                    break;
                case "memory":
                    StateData.Write(w, RAM.MainRAM, RAM.SIZE_MAIN_RAM);
                    StateData.Write(w, RAM.SharedWRAM, RAM.SIZE_SHARED_WRAM);
                    StateData.Write(w, RAM.ARM7_WRAM, RAM.SIZE_ARM7_WRAM);
                    StateData.Write(w, RAM.WifiRAM, RAM.SIZE_WIFI_RAM);
                    StateData.Write(w, RAM.VRAM, RAM.SIZE_VRAM);
                    StateData.Write(w, RAM.Palette, RAM.SIZE_PALETTE);
                    StateData.Write(w, RAM.OAM, RAM.SIZE_OAM);
                    StateData.Write(w, RAM.ITCM, RAM.SIZE_ITCM);
                    StateData.Write(w, RAM.DTCM, RAM.SIZE_DTCM);
                    StateData.Write(w, RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS);
                    StateData.Write(w, RAM.ARM7_HW_REGS, RAM.SIZE_ARM7_HW_REGS);
                    StateData.Write(w, RAM.ARM9_REGISTERS);
                    StateData.Write(w, RAM.ARM7_REGISTERS);
                    break;
                case "arm9": hw.arm9.WriteState(w); break;
                case "arm7": hw.arm7.WriteState(w); break;
                case "arm9-cpuio": hw.arm9.cpuio.WriteState(w); break;
                case "arm7-cpuio": hw.arm7.cpuio.WriteState(w); break;
                case "arm9-timers": hw.arm9.timers.WriteState(w); break;
                case "arm7-timers": hw.arm7.timers.WriteState(w); break;
                case "arm9-dma": hw.arm9.dmac.WriteState(w); break;
                case "arm7-dma": hw.arm7.dmac.WriteState(w); break;
                case "division": hw.arm9.division.WriteState(w); break;
                case "sqrt": hw.arm9.squareRoot.WriteState(w); break;
                case "rtc": hw.arm7.rtc.WriteState(w); break;
                case "wifi": hw.arm7.wifi.WriteState(w); break;
                case "spu": hw.arm7.spu.WriteState(w); break;
                case "ipc": hw.ipc.WriteState(w); break;
                case "spi": hw.spi.WriteState(w); break;
                case "power": hw.spi.powerManagement.WriteState(w); break;
                case "touch": hw.spi.touchscreen.WriteState(w); break;
                case "firmware": hw.firmware.WriteState(w); break;
                case "cartridge": hw.cartridge.WriteState(w, hw.arm9.cpuio, hw.arm7.cpuio); break;
                case "backup": hw.cartridge.backup.WriteState(w); break;
                case "controller": hw.controller.WriteState(w); break;
                case "ppu": hw.ppu.WriteState(w); break;
                case "geometry": hw.ppu.geometry.WriteState(w); break;
            }
        }

        // State IO is a cold path. Count without copying, then serialize once
        // into a pooled backing array. No MemoryStream growth or ToArray copy.
        private static StateBuffer Dump(string section, Hardware hw)
        {
            using var counter = new SectionSizeStream();
            using (var writer = new BinaryWriter(counter, System.Text.Encoding.UTF8, true))
                WriteSection(writer, section, hw);
            StateBuffer buffer = new(checked((int)counter.Length));
            try
            {
                using var stream = new MemoryStream(buffer.Data!, 0, buffer.Length, true);
                using var writer = new BinaryWriter(stream);
                WriteSection(writer, section, hw);
                if (stream.Position != buffer.Length) throw new InvalidDataException("Unexpected serialized state length: " + section);
                StateBuffer result = buffer;
                buffer = default;
                return result;
            }
            finally { buffer.Release(); }
        }

        private static void Restore(string section, StateBuffer bytes, Hardware hw)
        {
            using var stream = new MemoryStream(bytes.Data!, 0, bytes.Length, false);
            using var r = new BinaryReader(stream);
            switch (section)
            {
                case "bios":
                    StateData.Read(r, RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS);
                    StateData.Read(r, RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS);
                    break;
                case "memory":
                    StateData.Read(r, RAM.MainRAM, RAM.SIZE_MAIN_RAM);
                    StateData.Read(r, RAM.SharedWRAM, RAM.SIZE_SHARED_WRAM);
                    StateData.Read(r, RAM.ARM7_WRAM, RAM.SIZE_ARM7_WRAM);
                    StateData.Read(r, RAM.WifiRAM, RAM.SIZE_WIFI_RAM);
                    StateData.Read(r, RAM.VRAM, RAM.SIZE_VRAM);
                    StateData.Read(r, RAM.Palette, RAM.SIZE_PALETTE);
                    StateData.Read(r, RAM.OAM, RAM.SIZE_OAM);
                    StateData.Read(r, RAM.ITCM, RAM.SIZE_ITCM);
                    StateData.Read(r, RAM.DTCM, RAM.SIZE_DTCM);
                    StateData.Read(r, RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS);
                    StateData.Read(r, RAM.ARM7_HW_REGS, RAM.SIZE_ARM7_HW_REGS);
                    StateData.Read(r, RAM.ARM9_REGISTERS);
                    StateData.Read(r, RAM.ARM7_REGISTERS);
                    break;
                case "arm9": hw.arm9.ReadState(r); break;
                case "arm7": hw.arm7.ReadState(r); break;
                case "arm9-cpuio": hw.arm9.cpuio.ReadState(r); break;
                case "arm7-cpuio": hw.arm7.cpuio.ReadState(r); break;
                case "arm9-timers": hw.arm9.timers.ReadState(r); break;
                case "arm7-timers": hw.arm7.timers.ReadState(r); break;
                case "arm9-dma": hw.arm9.dmac.ReadState(r); break;
                case "arm7-dma": hw.arm7.dmac.ReadState(r); break;
                case "division": hw.arm9.division.ReadState(r); break;
                case "sqrt": hw.arm9.squareRoot.ReadState(r); break;
                case "rtc": hw.arm7.rtc.ReadState(r); break;
                case "wifi": hw.arm7.wifi.ReadState(r); break;
                case "spu": hw.arm7.spu.ReadState(r); break;
                case "ipc": hw.ipc.ReadState(r); break;
                case "spi": hw.spi.ReadState(r); break;
                case "power": hw.spi.powerManagement.ReadState(r); break;
                case "touch": hw.spi.touchscreen.ReadState(r); break;
                case "firmware": hw.firmware.ReadState(r); break;
                case "cartridge": hw.cartridge.ReadState(r, hw.arm9.cpuio, hw.arm7.cpuio); break;
                case "backup": hw.cartridge.backup.ReadState(r); break;
                case "controller": hw.controller.ReadState(r); break;
                case "ppu": hw.ppu.ReadState(r); break;
                case "geometry": hw.ppu.geometry.ReadState(r); break;
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected state section length: " + section);
        }

        public static bool Save(string path, Hardware hw)
        {
            string temporary = path + ".tmp";
            // Queued display-capture lines belong in the saved VRAM.
            if (hw.ppu.FlushCapture() < 0) return false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    using (var version = new BinaryWriter(zip.CreateEntry("format.sbin").Open())) version.Write(FormatVersion);
                    Span<byte> identity = stackalloc byte[32];
                    SHA256.HashData(hw.cartridge.ROM.AsSpan(0, hw.cartridge.ROMSize), identity);
                    WriteEntry(zip, "rom", identity);
                    foreach (string section in Sections)
                    {
                        StateBuffer buffer = Dump(section, hw);
                        try { WriteEntry(zip, section, buffer.Span); }
                        finally { buffer.Release(); }
                    }
                }
                File.Move(temporary, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static bool Load(string path, Hardware hw)
        {
            StateBuffer[] incoming = new StateBuffer[Sections.Length];
            StateBuffer[] original = new StateBuffer[Sections.Length];
            try
            {
                try
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                    var format = zip.GetEntry("format.sbin");
                    if (format == null || format.Length != 4) return false;
                    int version;
                    using (var reader = new BinaryReader(format.Open())) version = reader.ReadInt32();
                    if (version is < 1 or > FormatVersion) return false;
                    if (!MatchesIdentity(zip, "rom", hw.cartridge.ROM.AsSpan(0, hw.cartridge.ROMSize))) return false;
                    for (int i = 0; i < Sections.Length; i++)
                    {
                        original[i] = Dump(Sections[i], hw);
                        int expectedLength = original[i].Length;
                        if (version == 1 && Sections[i] == "ppu") expectedLength -= 64;
                        if (version < 3 && Sections[i] == "bios")
                        {
                            if (FindBios(zip, out incoming[i])) continue;
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "This older save state does not hold its BIOS, and the files it was made with are not those in the Nintendo DS settings.");
                            return false;
                        }
                        if (!ReadEntry(zip, Sections[i], out incoming[i]) ||
                            (Sections[i] is not ("cartridge" or "backup" or "firmware") && incoming[i].Length != expectedLength)) return false;
                    }
                }
                catch (IOException) { return false; }
                catch (InvalidDataException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
                // Preserve pending writes to the previously selected hardware before
                // restoring another device. The incoming state is never written to disk
                // until every section has restored successfully.
                if (hw.cartridge.backup.Flush() < 0) return false;
                // No live state is touched until all entries and their hashes are verified.
                try
                {
                    for (int i = 0; i < Sections.Length; i++) Restore(Sections[i], incoming[i], hw);
                    if (!hw.cartridge.backup.MatchesCartridgeNAND(hw.cartridge.NANDBase))
                        throw new InvalidDataException("Backup state does not match the cartridge NAND hardware");
                    hw.cartridge.backup.MarkRestored();
                    return true;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or OverflowException)
                {
                    for (int i = 0; i < Sections.Length; i++) Restore(Sections[i], original[i], hw);
                    return false;
                }
            }
            finally
            {
                // Both successful loads and every early-rejection/rollback path
                // return all rentals. Nothing retains a reference to a state copy.
                for (int i = 0; i < Sections.Length; i++)
                {
                    incoming[i].Release();
                    original[i].Release();
                }
            }
        }

        // The BIOSes of a state that holds only their hashes: those in use, the replacements, or the settings' files.
        private static bool FindBios(ZipArchive zip, out StateBuffer buffer)
        {
            buffer = default;
            byte[]? arm9 = Find("bios9", new ReadOnlySpan<byte>(RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS).ToArray(), HLE.NoBios.BIOS.ARM9Image.ToArray(), Program.BIOSFile("bios9"));
            byte[]? arm7 = Find("bios7", new ReadOnlySpan<byte>(RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS).ToArray(), HLE.NoBios.BIOS.ARM7Image.ToArray(), Program.BIOSFile("bios7"));
            if (arm9?.Length != RAM.SIZE_ARM9_BIOS || arm7?.Length != RAM.SIZE_ARM7_BIOS) return false;
            buffer = new(arm9.Length + arm7.Length);
            arm9.CopyTo(buffer.Data!, 0);
            arm7.CopyTo(buffer.Data!, arm9.Length);
            return true;

            byte[]? Find(string name, byte[] current, byte[] replacement, string file)
            {
                if (MatchesIdentity(zip, name, current)) return current;
                if (MatchesIdentity(zip, name, replacement)) return replacement;
                byte[] selected = File.Exists(file) ? File.ReadAllBytes(file) : [];
                return MatchesIdentity(zip, name, selected) ? selected : null;
            }
        }

        private static bool MatchesIdentity(ZipArchive zip, string name, ReadOnlySpan<byte> data)
        {
            if (!ReadEntry(zip, name, out StateBuffer saved)) return false;
            try
            {
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(data, hash);
                return hash.SequenceEqual(saved.Span);
            }
            finally { saved.Release(); }
        }

        private static void WriteEntry(ZipArchive zip, string name, ReadOnlySpan<byte> data)
        {
            using Stream stream = zip.CreateEntry(name + ".sbin", CompressionLevel.Optimal).Open();
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(data, hash);
            stream.Write(hash);
            stream.Write(data);
        }

        private static bool ReadEntry(ZipArchive zip, string name, out StateBuffer buffer)
        {
            buffer = default;
            var entry = zip.GetEntry(name + ".sbin");
            long maximum = 16 * 1024 * 1024 + (name == "backup" ? 4096 : 0);
            if (entry == null || entry.Length < 32 || entry.Length > maximum) return false;
            using Stream stream = entry.Open();
            Span<byte> expected = stackalloc byte[32];
            stream.ReadExactly(expected);
            StateBuffer candidate = new((int)entry.Length - 32);
            try
            {
                stream.ReadExactly(candidate.Data!.AsSpan(0, candidate.Length));
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(candidate.Span, hash);
                if (!hash.SequenceEqual(expected)) return false;
                buffer = candidate;
                candidate = default;
                return true;
            }
            finally { candidate.Release(); }
        }

        private struct StateBuffer
        {
            public byte[]? Data;
            public int Length;
            public readonly ReadOnlySpan<byte> Span => Data.AsSpan(0, Length);

            public StateBuffer(int length)
            {
                Data = ArrayPool<byte>.Shared.Rent(length);
                Length = length;
            }

            public void Release()
            {
                if (Data == null) return;
                ArrayPool<byte>.Shared.Return(Data);
                Data = null;
                Length = 0;
            }
        }

        // BinaryWriter uses this only to count the hardware section's encoded
        // length. No state data is stored and no backing buffer is allocated.
        private sealed class SectionSizeStream : Stream
        {
            private long length;
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => length;
            public override long Position { get => length; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override void Write(byte[] buffer, int offset, int count) => length += count;
            public override void Write(ReadOnlySpan<byte> buffer) => length += buffer.Length;
            public override void WriteByte(byte value) => length++;
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
