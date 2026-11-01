using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Security.Cryptography;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        private void SetDisc(string path)
        {
            string requestedDrive = path ?? string.Empty;

            // Reassigning the same still-mounted media is not an eject/swap and must
            // not manufacture a new Disc ID. Keep the mount-time identity stable.
            if (driveOpen && string.Equals(drive?.Trim(), requestedDrive.Trim(), StringComparison.OrdinalIgnoreCase))
                return;

            CloseDrive();

            drive = requestedDrive;
            mountedRoot = null;
            mountedDriveMode = false;
            rawSectorSize = SECTOR_SIZE;
            rawSectorDataOffset = 0;
            ClearVirtualIso();

            if (string.IsNullOrWhiteSpace(drive))
            {
                driveOpen = false;
                driveLength = 0;
                discType = CDVD_DISC_NO_DISC;
                SoftResetForDiscChange();
                return;
            }

            string trimmed = drive.Trim();

            if (File.Exists(trimmed))
            {
                OpenRawImage(trimmed, "image");
                SoftResetForDiscChange();
                if (driveOpen)
                    InitializeMountedDnasId();
                return;
            }

            // A real/raw device must be tried before any mounted-directory fallback.
            // In particular, never recursively enumerate an optical-drive root just
            // to discover that the raw device itself was available all along.
            string devicePath = NormalizeDrivePath(trimmed);

            if (TryOpenRawDevice(devicePath))
            {
                mountedRoot = null;
                mountedDriveMode = false;
                ClearVirtualIso();

                driveOpen = true;
                discType = CDVD_DISC_PS2_DVD;
                SoftResetForDiscChange();
                InitializeMountedDnasId();
                return;
            }

            // Only after raw-device access fails do we allow a real host directory
            // to be exposed as synthetic sector media.  NormalizeMountedRoot() must
            // preserve subdirectory paths; only exact drive-root forms map to X:\
            mountedRoot = NormalizeMountedRoot(trimmed);
            mountedDriveMode = mountedRoot != null;

            if (mountedDriveMode)
                BuildVirtualIsoFromMountedRoot();

            if (mountedDriveMode && virtualIsoReady)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[CDVD] Raw drive open failed for '{drive}' as '{devicePath}', using mounted filesystem as virtual CDVD media.");
                driveOpen = true;
                discType = CDVD_DISC_PS2_DVD;
                SoftResetForDiscChange();
                InitializeMountedDnasId();
                return;
            }

            ConsoleOutput.PrintLine(ConsoleColor.Red, $"[CDVD] Failed to open media '{drive}' as image, raw drive, or mounted filesystem.");
            driveOpen = false;
            driveLength = 0;
            discType = CDVD_DISC_NO_DISC;
            SoftResetForDiscChange();
        }

        public void SetIso(string path)
        {
            SetDisc(path);
        }

        private void OpenRawImage(string path, string kind)
        {
            try
            {
                driveStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                driveLength = 0;
                try { driveLength = driveStream.Length; } catch { driveLength = 0; }

                DetectRawSectorLayout();
                DetectDvdLayers();
                BuildIsoFileExtentMap();

                driveOpen = true;
                discType = CDVD_DISC_PS2_DVD;
            }
            catch (Exception ex)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"[CDVD] Failed to open CDVD {kind} '{path}': {ex.Message}");
                driveOpen = false;
                driveLength = 0;
                discType = CDVD_DISC_NO_DISC;
            }
        }

        private bool TryOpenRawDevice(string devicePath)
        {
            try
            {
                driveStream = new FileStream(devicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                driveLength = 0;
                try { driveLength = driveStream.Length; } catch { driveLength = 0; }
                DetectRawSectorLayout();
                DetectDvdLayers();
                BuildIsoFileExtentMap();
                return true;
            }
            catch
            {
                CloseRawStreamOnly();
                return false;
            }
        }

        private void DetectRawSectorLayout()
        {
            rawSectorSize = SECTOR_SIZE;
            rawSectorDataOffset = 0;

            if (driveStream == null)
                return;

            byte[] probe = new byte[6];

            if (ProbeVolumeDescriptor(16L * SECTOR_SIZE, probe))
            {
                rawSectorSize = SECTOR_SIZE;
                rawSectorDataOffset = 0;
                return;
            }

            // Raw BIN/CD images commonly store 2352-byte sectors with the ISO-9660 payload
            // beginning after the 16-byte sync/header area.
            if (ProbeVolumeDescriptor((16L * 2352L) + 16L, probe))
            {
                rawSectorSize = 2352;
                rawSectorDataOffset = 16;
                return;
            }
        }

        private void DetectDvdLayers()
        {
            dvdLayer1Start = 0;
            if (driveStream == null || rawSectorSize != SECTOR_SIZE)
                return;

            long position = driveStream.Position;
            try
            {
                if (!TryReadSectorBytes(16, sectorBuffer) ||
                    !sectorBuffer.AsSpan(0, 7).SequenceEqual("\u0001CD001\u0001"u8))
                    return;

                // Flattened DVD images place the second volume's PVD at the
                // first volume's sector count, not at that count plus 16.
                uint candidate = ReadU32LE(sectorBuffer, 80);
                if (candidate > 16 && candidate < driveLength / SECTOR_SIZE &&
                    TryReadSectorBytes(candidate, sectorBuffer) &&
                    sectorBuffer.AsSpan(0, 7).SequenceEqual("\u0001CD001\u0001"u8))
                    dvdLayer1Start = candidate;
            }
            catch (IOException)
            {
                dvdLayer1Start = 0;
            }
            finally
            {
                driveStream.Seek(position, SeekOrigin.Begin);
            }
        }

        private bool ProbeVolumeDescriptor(long offset, byte[] probe)
        {
            if (driveStream == null || probe == null || probe.Length < 6 || offset < 0)
                return false;

            try
            {
                if (driveLength > 0 && offset + 6 > driveLength)
                    return false;

                driveStream.Seek(offset, SeekOrigin.Begin);
                int read = driveStream.Read(probe, 0, 6);

                return read == 6 &&
                       probe[0] == 0x01 &&
                       probe[1] == (byte)'C' &&
                       probe[2] == (byte)'D' &&
                       probe[3] == (byte)'0' &&
                       probe[4] == (byte)'0' &&
                       probe[5] == (byte)'1';
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeDrivePath(string path)
        {
            path = path.Trim();

            if (path.StartsWith(@"\\.\"))
                return path;

            if (path.Length == 1 && char.IsLetter(path[0]))
                return @"\\.\" + char.ToUpperInvariant(path[0]) + ":";

            if (path.Length == 2 && char.IsLetter(path[0]) && path[1] == ':')
                return @"\\.\" + char.ToUpperInvariant(path[0]) + ":";

            if (path.Length == 3 &&
                char.IsLetter(path[0]) &&
                path[1] == ':' &&
                (path[2] == Path.DirectorySeparatorChar || path[2] == Path.AltDirectorySeparatorChar))
            {
                return @"\\.\" + char.ToUpperInvariant(path[0]) + ":";
            }

            // A normal host path is not a raw device path.  Leave it intact so a
            // later mounted-directory fallback sees the exact directory requested.
            return path;
        }

        private static string NormalizeMountedRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            path = path.Trim();

            if (path.StartsWith(@"\\.\"))
                return null;

            string candidate = path;

            // Only exact drive-root spellings collapse to X:\.  A path such as
            // C:\Games\PS2 must remain that exact directory; the old >= 2 test
            // accidentally turned every path on C: into C:\ and recursively walked
            // the entire volume in BuildVirtualDirectory().
            if (candidate.Length == 1 && char.IsLetter(candidate[0]))
            {
                candidate = char.ToUpperInvariant(candidate[0]) + @":\";
            }
            else if (candidate.Length == 2 && char.IsLetter(candidate[0]) && candidate[1] == ':')
            {
                candidate = char.ToUpperInvariant(candidate[0]) + @":\";
            }
            else if (candidate.Length == 3 &&
                     char.IsLetter(candidate[0]) &&
                     candidate[1] == ':' &&
                     (candidate[2] == Path.DirectorySeparatorChar || candidate[2] == Path.AltDirectorySeparatorChar))
            {
                candidate = char.ToUpperInvariant(candidate[0]) + @":\";
            }

            try
            {
                if (!Directory.Exists(candidate))
                    return null;

                string full = Path.GetFullPath(candidate);
                if (!full.EndsWith(Path.DirectorySeparatorChar.ToString()) && !full.EndsWith(Path.AltDirectorySeparatorChar.ToString()))
                    full += Path.DirectorySeparatorChar;

                return full;
            }
            catch
            {
                return null;
            }
        }

        private void InitializeMountedDnasId()
        {
            // Every mounted disc has a stable five-byte ID for its lifetime.
            // Start fully random; a database template overrides only fixed tokens.
            RandomNumberGenerator.Fill(mountedDnasId);

            string serial = GetDiscSerialForKey();
            string template = string.IsNullOrWhiteSpace(serial) ? string.Empty : (ELFSerials.GetDNASIDBySerial(serial) ?? string.Empty);
            bool found = false;

            if (!string.IsNullOrWhiteSpace(template))
            {
                string normalized = template.Replace(':', '-').Replace(' ', '-').Replace('\t', '-');
                string[] parts = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 5)
                {
                    found = true;
                    for (int i = 0; i < 5; i++)
                    {
                        string token = parts[i].Trim();
                        if (token.Equals("XX", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte fixedByte))
                        {
                            found = false;
                            break;
                        }

                        mountedDnasId[i] = fixedByte;
                    }
                }
            }

            if (!found)
            {
                // A missing or malformed database value does not invalidate the media.
                // Manufacture all five bytes once for this mount and retain them.
                RandomNumberGenerator.Fill(mountedDnasId);

                ApplySerialToMountedDnasId(serial);

                Console.WriteLine($"[CDVD] DNAS_ID=Unavailable->GEN={mountedDnasId[0]:X2}-{mountedDnasId[1]:X2}-{mountedDnasId[2]:X2}-{mountedDnasId[3]:X2}-{mountedDnasId[4]:X2} serial={(string.IsNullOrWhiteSpace(serial) ? "UNKNOWN" : serial)}");
            }
            else
            {
                Console.WriteLine($"[CDVD] DNAS_ID=FOUND->GEN={mountedDnasId[0]:X2}-{mountedDnasId[1]:X2}-{mountedDnasId[2]:X2}-{mountedDnasId[3]:X2}-{mountedDnasId[4]:X2} serial={serial} template={template}");
            }

            mountedDnasIdValid = true;
        }

        private void ApplySerialToMountedDnasId(string serial, byte discVariant = 0x00)
        {
            if (string.IsNullOrWhiteSpace(serial))
                return; //throw new ArgumentException("Missing disc serial.", nameof(serial));

            string normalized = serial.Trim().ToUpperInvariant().Replace('_', '-').Replace(".", "");

            if (normalized.Length != 10 || normalized[4] != '-' || !int.TryParse(normalized.AsSpan(5, 5), NumberStyles.None, CultureInfo.InvariantCulture, out int numbers))
                return; //throw new ArgumentException("Invalid PS2 disc serial.", nameof(serial));

            string prefix = normalized.Substring(0, 4);

            byte region = prefix switch { "SLUS" or "SCUS" => 0x30, "SLES" or "SCES" => 0x40, _ => throw new NotSupportedException($"DNAS region encoding not established for {prefix}.") };

            // Bytes 0 and 1 remain unchanged (randomized at mount time).
            mountedDnasId[2] = discVariant;
            mountedDnasId[3] = region;
            mountedDnasId[4] = (byte)(((numbers & 0x03E0) >> 2) | 0x04);
        }


        private void CloseDrive()
        {
            if (driveStream != null)
            {
                driveStream.Dispose();
                driveStream = null;
            }

            CloseVirtualSectorStream();

            mountedRoot = null;
            mountedDriveMode = false;
            rawSectorSize = SECTOR_SIZE;
            rawSectorDataOffset = 0;
            driveOpen = false;
            driveLength = 0;
            discType = CDVD_DISC_NO_DISC;
            isoFileExtents.Clear();
            dvdLayer1Start = 0;
            Array.Clear(mountedDnasId, 0, mountedDnasId.Length);
            mountedDnasIdValid = false;
        }

        private void CloseRawStreamOnly()
        {
            if (driveStream != null)
            {
                driveStream.Dispose();
                driveStream = null;
            }

            driveLength = 0;
            dvdLayer1Start = 0;
        }

    }
}
