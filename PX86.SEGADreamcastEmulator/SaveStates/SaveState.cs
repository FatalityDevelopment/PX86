using System.IO.Compression;
using System.Security.Cryptography;
using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.SaveStates
{
    // Save state file = a .zip. One entry per state owner, named "<module>.sbin", holding
    // exactly that owner's state: each module owns its layout through DumpState()/LoadState(),
    // and a processor or device dumps the memory that belongs to it.
    //
    // format.sbin holds the archive version, media.sbin what the state was saved with, bios.sbin
    // the BIOS it runs on, so that it loads whatever BIOS is in use (a byte: the replacement); each
    // entry is SHA256(state) + state. Recompiled code is never saved.
    public static class SaveState
    {
        private const int FormatVersion = 3; // 2: only a hash of the BIOS

        // Every state owner, in restore order: processors first, then the SH4's modules, then the bus.
        private static (string Name, Func<byte[]> Dump, Action<byte[]> Load)[] Modules(HWController.HWController hw) =>
        [
            ("sh4", hw.sh4.DumpState, hw.sh4.LoadState),
            ("arm7", hw.arm7.DumpState, hw.arm7.LoadState),
            ("ccn", hw.ccn.DumpState, hw.ccn.LoadState),
            ("ubc", hw.ubc.DumpState, hw.ubc.LoadState),
            ("bsc", hw.bsc.DumpState, hw.bsc.LoadState),
            ("cpg", hw.cpg.DumpState, hw.cpg.LoadState),
            ("dmac", hw.dmac.DumpState, hw.dmac.LoadState),
            ("intc", hw.intc.DumpState, hw.intc.LoadState),
            ("rtc", hw.rtc.DumpState, hw.rtc.LoadState),
            ("serial", hw.serial.DumpState, hw.serial.LoadState),
            ("timers", hw.timers.DumpState, hw.timers.LoadState),
            ("holly", hw.holly.DumpState, hw.holly.LoadState),
            ("pvr", hw.pvr.DumpState, hw.pvr.LoadState),
            ("maple", hw.maple.DumpState, hw.maple.LoadState),
            ("gdrom", hw.gdrom.DumpState, hw.gdrom.LoadState),
            ("aica", hw.aica.DumpState, hw.aica.LoadState),
            ("flash", hw.flash.DumpState, hw.flash.LoadState)
        ];

        public static (string Name, byte[] Data)[] Capture(HWController.HWController hw) =>
            Array.ConvertAll(Modules(hw), module => (module.Name, module.Dump()));

        public static void Restore(HWController.HWController hw, Func<string, byte[]> data)
        {
            foreach (var module in Modules(hw)) module.Load(data(module.Name));
            hw.StateLoaded();
        }

        public static bool Save(string path, Program console, string gameFile)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(gameFile)) return false;
            string tmpPath = path + ".tmp";
            try
            {
                // The complete machine first; the archive is written from the copies.
                (string Name, byte[] Data)[] modules = Capture(console.hw);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

                // Written beside the target and moved over it only once the archive has closed,
                // so the previous save survives a failed write.
                using (FileStream fs = new(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (ZipArchive zip = new(fs, ZipArchiveMode.Create))
                {
                    using (BinaryWriter version = new(zip.CreateEntry("format.sbin").Open()))
                        version.Write(FormatVersion);
                    using (MemoryStream media = new())
                    {
                        using BinaryWriter writer = new(media);
                        writer.Write(Path.GetFileName(gameFile));
                        writer.Write(new FileInfo(gameFile).Length);
                        writer.Write(BiosIdentity(console));
                        writer.Write(Path.GetFileName(console.MountedDiscPath ?? string.Empty));
                        writer.Flush();
                        WriteEntry(zip, "media", media.ToArray());
                    }
                    WriteEntry(zip, "bios", [console.ReplacementBios ? (byte)1 : (byte)0, .. RAM.Bytes(RAM.BIOS)]);
                    foreach ((string name, byte[] data) in modules)
                        WriteEntry(zip, name, data);
                }
                File.Move(tmpPath, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                console.ErrorMessageString = ex.Message;
                return false;
            }
        }

        private static byte[] BiosIdentity(Program console) =>
            console.ReplacementBios ? ReplacementIdentity : SHA256.HashData(RAM.Bytes(RAM.BIOS));

        private static readonly byte[] ReplacementIdentity = SHA256.HashData("PX86 replacement BIOS"u8);

        // The BIOS of a state that holds only its hash: the replacement, the one in use, or the settings' file.
        private static byte[]? FindBios(ReadOnlySpan<byte> hash)
        {
            if (hash.SequenceEqual(ReplacementIdentity)) return HLE.NoBios.BIOS.Image;
            byte[] current = RAM.Bytes(RAM.BIOS).ToArray();
            if (hash.SequenceEqual(SHA256.HashData(current))) return current;
            byte[]? file = Program.SettingsBios();
            return file != null && hash.SequenceEqual(SHA256.HashData(file)) ? file : null;
        }

        public static bool Load(string path, Program console, string gameFile)
        {
            console.ErrorMessageString = "Invalid or incompatible Dreamcast save state.";
            try
            {
                // The entire archive is read and checked before any emulator state changes: a
                // damaged late entry must not leave a half-loaded machine.
                Dictionary<string, byte[]> modules = [];
                byte[]? format1 = null, bios = null;
                bool replacementBios;
                using (FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (ZipArchive zip = new(fs, ZipArchiveMode.Read))
                {
                    byte[]? media;
                    byte[]? savedBios = null;
                    ZipArchiveEntry? format = zip.GetEntry("format.sbin");
                    if (format == null)
                    {
                        // Format 1: one stream.
                        format1 = ReadEntry(zip, "dreamcast");
                        media = format1 == null ? null : Format1.Media(format1);
                    }
                    else
                    {
                        using BinaryReader version = new(format.Open());
                        if (format.Length != sizeof(int)) return false;
                        int number = version.ReadInt32();
                        if (number is not (2 or FormatVersion)) return false;
                        if (number == FormatVersion)
                        {
                            savedBios = ReadEntry(zip, "bios");
                            if (savedBios == null || savedBios.Length != RAM.SIZE_BIOS + 1) return false;
                        }
                        media = ReadEntry(zip, "media");
                        foreach (var module in Modules(console.hw))
                        {
                            byte[]? data = ReadEntry(zip, module.Name);
                            if (data == null) return false;
                            modules[module.Name] = data;
                        }
                    }
                    if (media == null) return false;
                    using BinaryReader reader = new(new MemoryStream(media, false));
                    if (!reader.ReadString().Equals(Path.GetFileName(gameFile), StringComparison.OrdinalIgnoreCase) ||
                        reader.ReadInt64() != new FileInfo(gameFile).Length) return false;
                    byte[] biosHash = reader.ReadBytes(32);
                    replacementBios = savedBios != null ? savedBios[0] != 0 : biosHash.AsSpan().SequenceEqual(ReplacementIdentity);
                    bios = savedBios != null ? savedBios[1..] : FindBios(biosHash);
                    if (bios == null)
                    {
                        console.ErrorMessageString = "This older save state does not hold its BIOS, and the file it was made with is not the one in the SEGA Dreamcast settings.";
                        return false;
                    }
                    if (!reader.ReadString().Equals(Path.GetFileName(console.MountedDiscPath ?? string.Empty), StringComparison.OrdinalIgnoreCase))
                    {
                        console.ErrorMessageString = "Insert the disc used by this save state before loading.";
                        return false;
                    }
                }
                // Before the processors: their load drops everything decoded or compiled.
                console.RestoreBios(bios, replacementBios);
                if (format1 != null) Format1.Restore(console.hw, format1);
                else Restore(console.hw, name => modules[name]);
                // The GPU drops its upscaled targets; the next frame re-uploads all of texture memory.
                console.renderer?.Reset();
                console.ErrorMessageString = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                console.ErrorMessageString = ex.Message;
                return false;
            }
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] data)
        {
            using Stream entry = zip.CreateEntry(name + ".sbin", CompressionLevel.Fastest).Open();
            entry.Write(SHA256.HashData(data));
            entry.Write(data, 0, data.Length);
        }

        // Returns null for a missing, truncated or hash-mismatched entry.
        private static byte[]? ReadEntry(ZipArchive zip, string name)
        {
            ZipArchiveEntry? entry = zip.GetEntry(name + ".sbin");
            if (entry == null || entry.Length < 32 || entry.Length > 256 * 1024 * 1024) return null;
            using Stream stream = entry.Open();
            byte[] hash = new byte[32], data = new byte[(int)entry.Length - 32];
            stream.ReadExactly(hash);
            stream.ReadExactly(data);
            return SHA256.HashData(data).AsSpan().SequenceEqual(hash) ? data : null;
        }
    }
}
