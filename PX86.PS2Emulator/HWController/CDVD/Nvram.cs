using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        public bool InitializeNvram(string? mechaconPath = null)
        {
            // RAM.NVM is populated by the BIOS loader.  Do not load the original
            // .NVM dump here or modify its data as part of initialization.
            SelectNvmLayout();
            CloseConfig();

            // The persistent settings file is optional and is the ONLY host file
            // allowed to override the preloaded RAM.NVM contents.
            nvmOverridePath = string.IsNullOrEmpty(mechaconPath)
                ? null : Path.ChangeExtension(mechaconPath, ".NVM2");

            // Apply the optional persisted-settings override, if present.
            // No override is a normal first-boot condition.
            if (nvmOverridePath != null)
                TryReadNvramFile(nvmOverridePath);

            nvmDirty = false;
            mechaconVersion = 0x00020603;
            // The source path may be the original NVM path, supplied only to
            // locate its sibling .NVM2.  Read mechacon version only from .MEC.
            if (!string.IsNullOrEmpty(mechaconPath) &&
                string.Equals(Path.GetExtension(mechaconPath), ".MEC", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using FileStream stream = File.OpenRead(mechaconPath);
                    Span<byte> version = stackalloc byte[4];
                    if (stream.Length == version.Length && stream.ReadAtLeast(version, version.Length, false) == version.Length)
                        mechaconVersion = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(version);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A missing MEC uses the default version without modifying the dump.
                }
            }

            if (hw?.FILEIO != null && hw.FILEIO.TryOpen("rom0:ROMVER", out ReadOnlySpan<byte> romver) && romver.Length >= 5)
            {
                int zone = romver[4] switch
                {
                    (byte)'J' => 0, // Japan
                    (byte)'A' => 1, // USA
                    (byte)'E' => 2, // Europe
                    (byte)'H' => 4, // Asia
                    (byte)'C' => 6, // China
                    _ => -1
                };
                if (zone >= 0)
                    mechaconVersion = (mechaconVersion & ~0xFFu) | (uint)zone;
            }

            // Report whether the authoritative NVM backing is populated, not
            // whether an optional .NVM2 override happened to exist.
            return NvmBytes.IndexOfAnyExcept((byte)0) >= 0;
        }

        internal uint MechaconVersion => mechaconVersion;

        // Another console's NVRAM follows (a save state): it must not reach this BIOS's file.
        internal void ReleaseNvramFile()
        {
            SaveNvramOverride();
            nvmOverridePath = null;
        }

        internal void SelectBios(uint version)
        {
            mechaconVersion = version;
            SelectNvmLayout();
        }

        private bool TryReadNvramFile(string path)
        {
            if (!File.Exists(path))
                return false;

            try
            {
                using FileStream stream = File.OpenRead(path);
                if (stream.Length != NvmBytes.Length)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[CDVD] Ignoring invalid NVM2 size: {path}");
                    return false;
                }

                // Never let a truncated/unreadable override corrupt the preloaded NVM.
                // Commit to RAM.NVM only after the entire file has been read.
                byte[] data = new byte[NvmBytes.Length];
                stream.ReadExactly(data);
                if (data.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[CDVD] Ignoring empty NVM2: {path}");
                    return false;
                }
                data.AsSpan().CopyTo(NvmBytes);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[CDVD] Cannot read {path}: {ex.Message}");
                return false;
            }
        }

        internal void SaveNvramOverride()
        {
            if (!nvmDirty || nvmOverridePath == null)
                return;
            try
            {
                string temporaryPath = nvmOverridePath + ".tmp";
                using (FileStream stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(NvmBytes);
                    stream.Flush(true);
                }
                File.Move(temporaryPath, nvmOverridePath, true);
                nvmDirty = false;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[CDVD] Cannot save {nvmOverridePath}: {ex.Message}");
            }
        }

        public string GetConsoleID()
        {
            return BitConverter.ToString(NvmBytes.Slice(nvmLayout.ConsoleIdOffset, 8).ToArray());
        }

        public string GetILinkID()
        {
            return BitConverter.ToString(NvmBytes.Slice(nvmLayout.IlinkIdOffset, 8).ToArray());
        }
        public void ShowConsoleIDs()
        {
            byte[] consoleId = new byte[8];
            byte[] ilinkId = new byte[8];

            NvmBytes.Slice(nvmLayout.ConsoleIdOffset, 8).CopyTo(consoleId);
            NvmBytes.Slice(nvmLayout.IlinkIdOffset, 8).CopyTo(ilinkId);

            string consoleIdStr =
                $"{consoleId[0]:X2}-{consoleId[1]:X2}-{consoleId[2]:X2}-{consoleId[3]:X2}-" +
                $"{consoleId[4]:X2}-{consoleId[5]:X2}-{consoleId[6]:X2}-{consoleId[7]:X2}";

            string ilinkIdStr =
                $"{ilinkId[0]:X2}-{ilinkId[1]:X2}-{ilinkId[2]:X2}-{ilinkId[3]:X2}-" +
                $"{ilinkId[4]:X2}-{ilinkId[5]:X2}-{ilinkId[6]:X2}-{ilinkId[7]:X2}";

            ConsoleOutput.PrintLine(
                ConsoleColor.Cyan,
                $"CDVD_INIT_NVM: Console ID {consoleIdStr}    iLink ID {ilinkIdStr}");
        }

        public void ChangeConsoleID(byte[] newId)
        {
            if (newId == null || newId.Length != 8)
                throw new ArgumentException("Console ID must be 8 bytes.");

            StoreNvramBytes(nvmLayout.ConsoleIdOffset, newId, 0, 8);

            ConsoleOutput.PrintLine(
                ConsoleColor.Cyan,
                $"CDVD_CHANGE_CONSOLE_ID: {BitConverter.ToString(newId)}");
        }

        public void ChangeILinkID(byte[] newId)
        {
            if (newId == null || newId.Length != 8)
                throw new ArgumentException("iLink ID must be 8 bytes.");

            StoreNvramBytes(nvmLayout.IlinkIdOffset, newId, 0, 8);

            ConsoleOutput.PrintLine(
                ConsoleColor.Cyan,
                $"CDVD_CHANGE_ILINK_ID: {BitConverter.ToString(newId)}");
        }

        private void SelectNvmLayout()
        {
            int version = DetectBiosVersion();
            nvmLayout = (version >= LayoutV170Plus.BiosVersion) ? LayoutV170Plus : LayoutPreV170;

        }

        public int DetectBiosVersion()
        {
            try
            {
                if (hw?.FILEIO != null &&
                    hw.FILEIO.TryOpen("rom0:ROMVER", out ReadOnlySpan<byte> data) &&
                    data.Length >= 4 &&
                    IsDigit(data[0]) && IsDigit(data[1]) && IsDigit(data[2]) && IsDigit(data[3]))
                {
                    int major = (data[0] - '0') * 10 + (data[1] - '0');
                    int minor = (data[2] - '0') * 10 + (data[3] - '0');
                    return (major << 8) | minor;
                }
            }
            catch { /* fall through to default */ }

            return 0x13C; // v1.60
        }

        private static bool IsDigit(byte b) => b >= (byte)'0' && b <= (byte)'9';

        // Public wrappers so the SIF RPC layer can name CDVDFSV N/S commands.
    }
}
