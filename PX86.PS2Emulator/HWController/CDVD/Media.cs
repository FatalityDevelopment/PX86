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
            rawImageOffset = 0;
            cue = null;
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

        private ulong trayCloseCycles;

        // The disc changes while the console runs: through the tray (an empty path only takes
        // the old disc out), or behind the drive's back.
        public bool SwapDisc(string path, bool eject)
        {
            if (path.Length == 0)
            {
                if (!eject) return false;
                CloseDrive();
                ClearVirtualIso();
                drive = string.Empty;
                OpenTray();
                return true;
            }
            if (!eject && driveOpen && string.Equals(drive, path, StringComparison.OrdinalIgnoreCase)) return true;
            FileStream image = null;
            CueSheet sheet = null;
            int size = SECTOR_SIZE, dataOffset = 0;
            long length, start;
            try
            {
                image = OpenImage(path, out sheet, out start, out length);
                byte[] pvd = new byte[6];
                bool valid = false;
                foreach (int offset in new[] { 16 * SECTOR_SIZE, 16 * 2352 + 16, 16 * 2352 + 24 })
                {
                    if (length < start + offset + pvd.Length) continue;
                    image.Position = start + offset;
                    image.ReadExactly(pvd);
                    if (!pvd.AsSpan().SequenceEqual("\u0001CD001"u8)) continue;
                    size = offset == 16 * SECTOR_SIZE ? SECTOR_SIZE : 2352;
                    dataOffset = offset - 16 * size;
                    valid = length % size == 0;
                    if (valid) break;
                }
                if (!valid) { image.Dispose(); return false; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or OverflowException)
            {
                image?.Dispose();
                return false;
            }

            // Prepare the new image before releasing the old stream. The existing
            // mount-time metadata routines use these fields; retain the old media
            // until all of them succeed. No command state changes during preparation.
            FileStream oldStream = driveStream;
            string oldDrive = drive;
            long oldLength = driveLength;
            int oldSize = rawSectorSize, oldOffset = rawSectorDataOffset;
            long oldStart = rawImageOffset;
            CueSheet oldCue = cue;
            bool oldOpen = driveOpen, oldVirtual = mountedDriveMode, oldIdValid = mountedDnasIdValid;
            byte oldType = discType;
            uint oldLayer = dvdLayer1Start;
            VirtualFileExtent[] oldExtents = isoFileExtents.ToArray();
            byte[] oldId = (byte[])mountedDnasId.Clone();
            byte[] oldSector = (byte[])sectorBuffer.Clone();
            drive = path;
            driveStream = image;
            driveLength = length;
            rawSectorSize = size;
            rawSectorDataOffset = dataOffset;
            rawImageOffset = start;
            cue = sheet;
            driveOpen = true;
            mountedDriveMode = false;
            discType = ImageDiscType();
            try
            {
                DetectDvdLayers();
                BuildIsoFileExtentMap();
                InitializeMountedDnasId();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                image.Dispose();
                driveStream = oldStream;
                drive = oldDrive;
                driveLength = oldLength;
                rawSectorSize = oldSize;
                rawSectorDataOffset = oldOffset;
                rawImageOffset = oldStart;
                cue = oldCue;
                driveOpen = oldOpen;
                mountedDriveMode = oldVirtual;
                discType = oldType;
                dvdLayer1Start = oldLayer;
                mountedDnasIdValid = oldIdValid;
                oldId.CopyTo(mountedDnasId, 0);
                isoFileExtents.Clear();
                isoFileExtents.AddRange(oldExtents);
                oldSector.CopyTo(sectorBuffer, 0);
                ConsoleOutput.PrintLine(ConsoleColor.Red, "[CDVD] Swap failed: " + ex.Message);
                return false;
            }
            oldStream?.Dispose();
            ClearVirtualIso();
            mountedRoot = null;
            oldSector.CopyTo(sectorBuffer, 0);
            if (eject) OpenTray();
            return true;
        }

        // The tray opens, and closes by itself half a second later.
        private void OpenTray()
        {
            ResetCommandState();
            headSector = 0;
            spinning = false;
            readAheadPending = readSeekPending = false;
            readAheadSectors = 0;
            SetReady((byte)(READY_READY & ~READY_FLAG_READY));
            SetStatus(CDVD_STATUS_TRAY_OPEN);
            CDVD_REGS8[DISC_TYPE] = CDVD_DISC_NO_DISC;
            trayCloseCycles = EmulatedTiming.EeCyclesPerSecond / 2;
            RaiseInterrupt(0x08);
        }

        // An empty drive takes commands too, as at power on.
        private void CloseTray()
        {
            trayCloseCycles = 0;
            spinning = driveOpen;
            SetReady(READY_READY);
            SetStatus(driveOpen ? CDVD_STATUS_PAUSE : CDVD_STATUS_STOP);
            CDVD_REGS8[DISC_TYPE] = discType;
        }

        internal void AdvanceTray(uint eeCycles)
        {
            if (trayCloseCycles == 0) return;
            if (trayCloseCycles > eeCycles) { trayCloseCycles -= eeCycles; return; }
            CloseTray();
        }

        public void SetIso(string path)
        {
            SetDisc(path);
        }

        // A CUE names the image: its first track is the disc's data.
        private static FileStream OpenImage(string path, out CueSheet sheet, out long start, out long length)
        {
            sheet = null;
            start = 0;
            if (Path.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase))
            {
                sheet = CueSheet.Open(path);
                CueSheet.Track track = sheet.Tracks[0];
                if (track.Audio) throw new InvalidDataException("CUE has no initial data track.");
                start = (long)track.Index0 * 2352;
                length = start + (long)(track.FileEnd - track.FileStart) * 2352;
                return new FileStream(track.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            length = image.Length;
            return image;
        }

        // An ISO made from a CD still has the CD-ROM XA mark in its volume descriptor.
        private byte ImageDiscType()
        {
            if (rawSectorSize == 2352) return CDVD_DISC_PS2_CD;
            byte[] pvd = new byte[SECTOR_SIZE];
            return TryReadSectorBytes(16, pvd) && pvd.AsSpan(1024, 8).SequenceEqual("CD-XA001"u8) ? CDVD_DISC_PS2_CD : CDVD_DISC_PS2_DVD;
        }

        private void OpenRawImage(string path, string kind)
        {
            try
            {
                driveStream = OpenImage(path, out cue, out rawImageOffset, out driveLength);

                DetectRawSectorLayout();
                DetectDvdLayers();
                BuildIsoFileExtentMap();

                driveOpen = true;
                discType = ImageDiscType();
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
            // MODE2 sectors have eight bytes of subheader before it.
            foreach (int offset in new[] { 16, 24 })
            {
                if (!ProbeVolumeDescriptor((16L * 2352L) + offset, probe)) continue;
                rawSectorSize = 2352;
                rawSectorDataOffset = offset;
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

            offset += rawImageOffset;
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
                // The console rebuilds the serial from the key and refuses a disc whose
                // boot file has another one, so this byte always follows the serial.
                if (TryGetSerialNumber(serial, out int number))
                    mountedDnasId[4] = SerialIdByte(number);

                Console.WriteLine($"[CDVD] DNAS_ID=FOUND->GEN={mountedDnasId[0]:X2}-{mountedDnasId[1]:X2}-{mountedDnasId[2]:X2}-{mountedDnasId[3]:X2}-{mountedDnasId[4]:X2} serial={serial} template={template}");
            }

            mountedDnasIdValid = true;
        }

        private void ApplySerialToMountedDnasId(string serial, byte discVariant = 0x00)
        {
            if (!TryGetSerialNumber(serial, out int number))
                return;

            string prefix = serial.Trim().ToUpperInvariant().Substring(0, 4);

            if (prefix is not ("SLUS" or "SCUS" or "SLES" or "SCES")) return;
            byte region = prefix is "SLUS" or "SCUS" ? (byte)0x30 : (byte)0x40;

            // Bytes 0 and 1 remain unchanged (randomized at mount time).
            mountedDnasId[2] = discVariant;
            mountedDnasId[3] = region;
            mountedDnasId[4] = SerialIdByte(number);
        }

        private static bool TryGetSerialNumber(string serial, out int number)
        {
            number = 0;
            if (string.IsNullOrWhiteSpace(serial))
                return false;

            string normalized = serial.Trim().Replace('_', '-').Replace(".", "");
            return normalized.Length == 10 && normalized[4] == '-' &&
                   int.TryParse(normalized.AsSpan(5, 5), NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

        // Bits 5-9 of the serial number; the first five key bytes carry the rest.
        private static byte SerialIdByte(int number) => (byte)(((number & 0x03E0) >> 2) | 0x04);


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
            rawImageOffset = 0;
            cue = null;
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
