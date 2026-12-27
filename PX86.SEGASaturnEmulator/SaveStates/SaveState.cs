using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PX86.SEGASaturnEmulator.GPU;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.SaveStates
{
    public static unsafe class SaveState
    {
        // Version 6: SCSP slot engine state (earlier SCSP state is not convertible).
        // Version 7: CD block play start and repeat state.
        // Version 9: the BIOS itself. Version 8 has only its hash.
        // Version 10: the cache line an SH-2 loops in. Version 11: all the lines of the loop.
        private const int FormatVersion = 11;

        // What a state holds of the memories, before the devices.
        private const int MemorySize = 2 * 0x5C + 0x50 + 2 * RAM.SIZE_SH2_DATA_RAM + RAM.SIZE_LOW_RAM + RAM.SIZE_HIGH_RAM +
            RAM.SIZE_BACKUP_RAM + RAM.SIZE_VDP1_VRAM + RAM.SIZE_VDP2_VRAM + RAM.SIZE_VDP2_CRAM + RAM.SIZE_SCSP_RAM +
            RAM.SIZE_CD_BUFFER + RAM.SIZE_SCU_DSP_PROGRAM_RAM + RAM.SIZE_SCU_DSP_DATA_RAM;

        public static bool Save(string path, Program console, string gameFile)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(gameFile)) return false;
            uint[] video = new uint[SaturnVulkan.StateWords];
            if (console.renderer!.DumpState(video, out int width, out int height) < 0)
            {
                console.ErrorMessageString = console.renderer.ErrorContext;
                return false;
            }
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using MemoryStream payload = new();
                using (BinaryWriter writer = new(payload, System.Text.Encoding.UTF8, true))
                {
                    writer.Write(FormatVersion);
                    writer.Write(Path.GetFileName(gameFile));
                    writer.Write(new FileInfo(gameFile).Length);
                    writer.Write(console.ReplacementBios);
                    writer.Write(new ReadOnlySpan<byte>(RAM.BIOS, RAM.SIZE_BIOS));
                    writer.Write(Path.GetFileName(console.MountedDiscPath ?? string.Empty));
                    writer.Write(console.hw.backupRAM.PerGame);
                    writer.Write(width);
                    writer.Write(height);
                    writer.Write(MemoryMarshal.AsBytes(video.AsSpan()));
                    writer.Write(RAM.SH2_MASTER_REGISTERS);
                    writer.Write(RAM.SH2_SLAVE_REGISTERS);
                    writer.Write(RAM.M68000_REGISTERS);
                    writer.Write(new ReadOnlySpan<byte>(RAM.SH2_MASTER_DATA_RAM, RAM.SIZE_SH2_DATA_RAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.SH2_SLAVE_DATA_RAM, RAM.SIZE_SH2_DATA_RAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.LOW_RAM, RAM.SIZE_LOW_RAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.HIGH_RAM, RAM.SIZE_HIGH_RAM));
                    writer.Write(RAM.BACKUP_RAM);
                    writer.Write(new ReadOnlySpan<byte>(RAM.VDP1_VRAM, RAM.SIZE_VDP1_VRAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.VDP2_VRAM, RAM.SIZE_VDP2_VRAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.VDP2_CRAM, RAM.SIZE_VDP2_CRAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.SCSP_RAM, RAM.SIZE_SCSP_RAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.CD_BUFFER, RAM.SIZE_CD_BUFFER));
                    writer.Write(new ReadOnlySpan<byte>(RAM.SCU_DSP_PROGRAM_RAM, RAM.SIZE_SCU_DSP_PROGRAM_RAM));
                    writer.Write(new ReadOnlySpan<byte>(RAM.SCU_DSP_DATA_RAM, RAM.SIZE_SCU_DSP_DATA_RAM));
                    console.hw.DumpState(writer);
                }
                byte[] bytes = payload.ToArray();
                using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (ZipArchive archive = new(file, ZipArchiveMode.Create))
                {
                    using (Stream entry = archive.CreateEntry("saturn.sbin", CompressionLevel.Optimal).Open())
                    {
                        entry.Write(SHA256.HashData(bytes));
                        entry.Write(bytes);
                    }
                }
                File.Move(temporary, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                console.ErrorMessageString = ex.Message;
                return false;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // The BIOS of a version 8 state: the one in use, the replacement, or the settings' file.
        private static byte[]? FindBios(ReadOnlySpan<byte> hash, Program console, out bool replacement)
        {
            replacement = false;
            foreach (byte[]? image in new[] { new ReadOnlySpan<byte>(RAM.BIOS, RAM.SIZE_BIOS).ToArray(), HLE.NoBios.BIOS.Image, Program.SettingsBios(out _) })
                if (image != null && hash.SequenceEqual(SHA256.HashData(image)))
                {
                    replacement = image.AsSpan().SequenceEqual(HLE.NoBios.BIOS.Image);
                    return image;
                }
            return null;
        }

        public static bool Load(string path, Program console, string gameFile)
        {
            console.ErrorMessageString = "Invalid or incompatible Saturn save state.";
            try
            {
                byte[] bytes;
                using (ZipArchive archive = ZipFile.OpenRead(path))
                {
                    ZipArchiveEntry? state = archive.GetEntry("saturn.sbin");
                    if (state == null || state.Length < 64 || state.Length > 128 * 1024 * 1024) return false;
                    using Stream entry = state.Open();
                    byte[] hash = new byte[32];
                    entry.ReadExactly(hash);
                    bytes = new byte[(int)state.Length - hash.Length];
                    entry.ReadExactly(bytes);
                    if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(hash)) return false;
                }
                using MemoryStream payload = new(bytes, false);
                using BinaryReader reader = new(payload);
                int version = reader.ReadInt32();
                if (version is not (8 or 9 or 10 or FormatVersion) ||
                    !reader.ReadString().Equals(Path.GetFileName(gameFile), StringComparison.OrdinalIgnoreCase) ||
                    reader.ReadInt64() != new FileInfo(gameFile).Length) return false;
                bool replacementBios;
                byte[]? bios;
                if (version == 8)
                {
                    bios = FindBios(reader.ReadBytes(32), console, out replacementBios);
                    if (bios == null)
                    {
                        console.ErrorMessageString = "This older save state does not hold its BIOS, and the file it was made with is not the one in the SEGA Saturn settings.";
                        return false;
                    }
                }
                else
                {
                    replacementBios = reader.ReadBoolean();
                    bios = reader.ReadBytes(RAM.SIZE_BIOS);
                    if (bios.Length != RAM.SIZE_BIOS) return false;
                }
                if (!reader.ReadString().Equals(Path.GetFileName(console.MountedDiscPath ?? string.Empty), StringComparison.OrdinalIgnoreCase))
                {
                    console.ErrorMessageString = "Insert the disc used by this save state before loading.";
                    return false;
                }
                // The saved mode describes the original backing file, not a hardware compatibility requirement.
                // Restore backup RAM into the device selected by the current settings.
                reader.ReadBoolean();
                int width = reader.ReadInt32(), height = reader.ReadInt32();
                if (width < 1 || width > 704 || height < 1 || height > 512) return false;
                uint[] video = new uint[SaturnVulkan.StateWords];
                payload.ReadExactly(MemoryMarshal.AsBytes(video.AsSpan()));
                // The machine changes from here on.
                if (payload.Length - payload.Position < MemorySize) return false;
                console.SetBios(bios, replacementBios);
                payload.ReadExactly(RAM.SH2_MASTER_REGISTERS);
                payload.ReadExactly(RAM.SH2_SLAVE_REGISTERS);
                payload.ReadExactly(RAM.M68000_REGISTERS);
                payload.ReadExactly(new Span<byte>(RAM.SH2_MASTER_DATA_RAM, RAM.SIZE_SH2_DATA_RAM));
                payload.ReadExactly(new Span<byte>(RAM.SH2_SLAVE_DATA_RAM, RAM.SIZE_SH2_DATA_RAM));
                payload.ReadExactly(new Span<byte>(RAM.LOW_RAM, RAM.SIZE_LOW_RAM));
                payload.ReadExactly(new Span<byte>(RAM.HIGH_RAM, RAM.SIZE_HIGH_RAM));
                payload.ReadExactly(RAM.BACKUP_RAM);
                payload.ReadExactly(new Span<byte>(RAM.VDP1_VRAM, RAM.SIZE_VDP1_VRAM));
                payload.ReadExactly(new Span<byte>(RAM.VDP2_VRAM, RAM.SIZE_VDP2_VRAM));
                payload.ReadExactly(new Span<byte>(RAM.VDP2_CRAM, RAM.SIZE_VDP2_CRAM));
                payload.ReadExactly(new Span<byte>(RAM.SCSP_RAM, RAM.SIZE_SCSP_RAM));
                payload.ReadExactly(new Span<byte>(RAM.CD_BUFFER, RAM.SIZE_CD_BUFFER));
                payload.ReadExactly(new Span<byte>(RAM.SCU_DSP_PROGRAM_RAM, RAM.SIZE_SCU_DSP_PROGRAM_RAM));
                payload.ReadExactly(new Span<byte>(RAM.SCU_DSP_DATA_RAM, RAM.SIZE_SCU_DSP_DATA_RAM));
                console.hw.LoadState(reader, version);
                if (payload.Position != payload.Length) return false;
                if (console.renderer!.LoadState(video, width, height) < 0)
                {
                    console.ErrorMessageString = console.renderer.ErrorContext;
                    return false;
                }
                console.ErrorMessageString = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                console.ErrorMessageString = ex.Message;
                return false;
            }
        }
    }
}
