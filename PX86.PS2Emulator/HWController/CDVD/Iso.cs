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
        public bool TryReadIsoFile(string path, out byte[] data)
        {
            data = null;

            if (!driveOpen || string.IsNullOrWhiteSpace(path))
                return false;

            if (mountedDriveMode && TryReadMountedFile(path, out data))
                return true;

            if (driveStream == null)
                return false;

            string normalized = NormalizeIsoLookupPath(path);
            if (normalized.Length == 0)
                return false;

            lock (driveStream)
            {
                if (!TryReadSectorBytes(16, sectorBuffer))
                    return false;

                if (sectorBuffer[0] != 0x01 ||
                    sectorBuffer[1] != (byte)'C' ||
                    sectorBuffer[2] != (byte)'D' ||
                    sectorBuffer[3] != (byte)'0' ||
                    sectorBuffer[4] != (byte)'0' ||
                    sectorBuffer[5] != (byte)'1')
                    return false;

                IsoDirRecord root = ReadIsoDirRecord(sectorBuffer, 156);
                if (!root.Valid || !root.IsDirectory)
                    return false;

                string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
                IsoDirRecord current = root;

                for (int i = 0; i < parts.Length; i++)
                {
                    bool last = i == parts.Length - 1;
                    if (!TryFindIsoEntry(current, parts[i], out IsoDirRecord next))
                        return false;

                    if (!last && !next.IsDirectory)
                        return false;

                    current = next;
                }

                if (current.IsDirectory)
                    return false;

                data = ReadIsoFileBytes(current);
                return data != null;
            }
        }

        private bool TryReadMountedFile(string path, out byte[] data)
        {
            data = null;

            string relative = NormalizeMountedLookupPath(path);
            if (string.IsNullOrEmpty(relative) || string.IsNullOrEmpty(mountedRoot))
                return false;

            string hostPath = Path.Combine(mountedRoot, relative);

            if (!File.Exists(hostPath))
            {
                string noVersion = StripIsoVersion(hostPath);
                if (!ReferenceEquals(noVersion, hostPath) && File.Exists(noVersion))
                    hostPath = noVersion;
            }

            if (!File.Exists(hostPath))
                return false;

            try
            {
                long len = new FileInfo(hostPath).Length;
                // Mounted-folder fallback used to ReadAllBytes() every file, including large
                // FMV/data blobs.  That violates the streamed CDVD/DMA model and is a common
                // source of random 1-3 FPS load stalls.  Small module/config reads remain
                // materialized for compatibility; large files must be served by the sector
                // streamer/ISO path.
                if (len > (8L * 1024L * 1024L))
                    return false;

                data = File.ReadAllBytes(hostPath);
                return true;
            }
            catch
            {
                data = null;
                return false;
            }
        }

        private static string NormalizeMountedLookupPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            path = path.Trim();

            int colon = path.IndexOf(':');
            if (colon >= 0)
                path = path.Substring(colon + 1);

            path = path.Replace('/', Path.DirectorySeparatorChar);
            path = path.Replace('\\', Path.DirectorySeparatorChar);

            while (path.StartsWith(Path.DirectorySeparatorChar.ToString()) || path.StartsWith(Path.AltDirectorySeparatorChar.ToString()))
                path = path.Substring(1);

            while (path.EndsWith(Path.DirectorySeparatorChar.ToString()) || path.EndsWith(Path.AltDirectorySeparatorChar.ToString()))
                path = path.Substring(0, path.Length - 1);

            return path;
        }

        private static string NormalizeIsoLookupPath(string path)
        {
            path = path.Trim();

            int colon = path.IndexOf(':');
            if (colon >= 0)
                path = path.Substring(colon + 1);

            path = path.Replace('\\', '/');

            while (path.StartsWith("/"))
                path = path.Substring(1);

            while (path.EndsWith("/"))
                path = path.Substring(0, path.Length - 1);

            return path.ToUpperInvariant();
        }

        private bool TryFindIsoEntry(IsoDirRecord dir, string requested, out IsoDirRecord result)
        {
            result = default;

            requested = requested.TrimEnd(' ');

            byte[] dirData = ReadIsoFileBytes(dir);
            if (dirData == null)
                return false;

            int offset = 0;
            while (offset < dirData.Length)
            {
                int sectorOffset = offset & (SECTOR_SIZE - 1);
                int len = dirData[offset];

                if (len == 0)
                {
                    offset += SECTOR_SIZE - sectorOffset;
                    continue;
                }

                if (offset + len > dirData.Length)
                    break;

                IsoDirRecord entry = ReadIsoDirRecord(dirData, offset);
                if (entry.Valid && IsoNameEquals(requested, entry.Name))
                {
                    result = entry;
                    return true;
                }

                offset += len;
            }

            return false;
        }

        private static bool IsoNameEquals(string requested, string entry)
        {
            if (entry == "\u0000" || entry == "\u0001" || string.IsNullOrEmpty(entry))
                return false;

            string a = requested.ToUpperInvariant();
            string b = entry.ToUpperInvariant();

            if (a == b)
                return true;

            string aNoVersion = StripIsoVersion(a);
            string bNoVersion = StripIsoVersion(b);

            return aNoVersion == bNoVersion;
        }

        private static string StripIsoVersion(string value)
        {
            int semi = value.IndexOf(';');
            return semi >= 0 ? value.Substring(0, semi) : value;
        }

        private byte[] ReadIsoFileBytes(IsoDirRecord record)
        {
            if (!record.Valid || record.Size < 0)
                return null;

            byte[] data = new byte[record.Size];
            byte[] temp = new byte[SECTOR_SIZE];

            int copied = 0;
            uint sector = record.Lba;

            while (copied < data.Length)
            {
                if (!TryReadSectorBytes(sector, temp))
                    return null;

                int count = Math.Min(SECTOR_SIZE, data.Length - copied);
                NativeHelpers.CopyUnmanaged(temp, 0u, data, (uint)copied, (uint)count);
                copied += count;
                sector++;
            }

            return data;
        }

        private bool TryReadSectorBytes(uint lsn, byte[] output)
        {
            if (output == null || output.Length < SECTOR_SIZE)
                return false;

            if (mountedDriveMode)
                return TryReadVirtualIsoSector(lsn, output);

            if (driveStream == null)
                return false;

            long pos = rawImageOffset + ((long)lsn * rawSectorSize) + rawSectorDataOffset;
            if (pos < 0 || (driveLength > 0 && pos >= driveLength))
                return false;

            Array.Clear(output, 0, SECTOR_SIZE);
            if (driveStream.Position != pos) driveStream.Seek(pos, SeekOrigin.Begin);

            int total = 0;
            while (total < SECTOR_SIZE)
            {
                int read = driveStream.Read(output, total, SECTOR_SIZE - total);
                if (read <= 0)
                    break;
                total += read;
            }

            return total == SECTOR_SIZE;
        }




        private void BuildIsoFileExtentMap()
        {
            isoFileExtents.Clear();

            if (mountedDriveMode || driveStream == null)
                return;

            long oldPos = 0;
            try { oldPos = driveStream.Position; } catch { oldPos = 0; }

            try
            {
                byte[] pvd = new byte[SECTOR_SIZE];
                if (!TryReadSectorBytes(16, pvd))
                    return;

                if (pvd[0] != 0x01 ||
                    pvd[1] != (byte)'C' ||
                    pvd[2] != (byte)'D' ||
                    pvd[3] != (byte)'0' ||
                    pvd[4] != (byte)'0' ||
                    pvd[5] != (byte)'1')
                    return;

                IsoDirRecord root = ReadIsoDirRecord(pvd, 156);
                if (!root.Valid || !root.IsDirectory)
                    return;

                AddIsoDirectoryExtents(root, string.Empty, 0);
            }
            catch (Exception ex)
            {
                isoFileExtents.Clear();
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[CDVD] ISO file map failed: {ex.Message}");
            }
            finally
            {
                try { if (driveStream != null) driveStream.Seek(oldPos, SeekOrigin.Begin); } catch { }
            }
        }

        private void AddIsoDirectoryExtents(IsoDirRecord dir, string parentPath, int depth)
        {
            if (!dir.Valid || !dir.IsDirectory || depth > 32)
                return;

            byte[] dirData = ReadIsoFileBytes(dir);
            if (dirData == null)
                return;

            int offset = 0;
            while (offset < dirData.Length)
            {
                int sectorOffset = offset & (SECTOR_SIZE - 1);
                int len = dirData[offset];

                if (len == 0)
                {
                    offset += SECTOR_SIZE - sectorOffset;
                    continue;
                }

                if (offset + len > dirData.Length)
                    break;

                IsoDirRecord entry = ReadIsoDirRecord(dirData, offset);
                if (entry.Valid && entry.Name != "\0" && entry.Name != "\u0001" && !string.IsNullOrEmpty(entry.Name))
                {
                    string fullPath = string.IsNullOrEmpty(parentPath) ? entry.Name : parentPath + "/" + entry.Name;

                    if (entry.IsDirectory)
                    {
                        AddIsoDirectoryExtents(entry, fullPath, depth + 1);
                    }
                    else
                    {
                        uint sectorCount = entry.Size <= 0 ? 0u : (uint)((entry.Size + SECTOR_SIZE - 1) / SECTOR_SIZE);
                        isoFileExtents.Add(new VirtualFileExtent
                        {
                            StartLba = entry.Lba,
                            SectorCount = sectorCount,
                            HostPath = fullPath,
                            Size = entry.Size
                        });
                    }
                }

                offset += len;
            }
        }

        // Public LBN -> in-ISO file path resolver so the SIF RPC layer and read logs can
        // name the file a raw sceCdRead is hitting. Returns "" if the LBN isn't in any file
        // (e.g. directory/system area, or a disc with no ISO map).
        public string ResolveSectorFile(uint lsn)
        {
            if (TryFindSectorExtent(lsn, out VirtualFileExtent ext, out long off))
            {
                string name = ext.HostPath ?? string.Empty;
                return off != 0 ? $"{name}+0x{off:X}" : name;
            }
            return string.Empty;
        }

        private string DescribeSectorRange(uint lsn, uint sectors)
        {
            string label = FindSectorLabel(virtualFileExtents, lsn, sectors, true);
            if (label != null)
                return label;

            label = FindSectorLabel(isoFileExtents, lsn, sectors, false);
            if (label != null)
                return label;

            return string.Empty;
        }

        private static string FindSectorLabel(List<VirtualFileExtent> extents, uint lsn, uint sectors, bool mounted)
        {
            if (extents == null || extents.Count == 0)
                return null;

            ulong start = lsn;
            ulong count = sectors == 0 ? 1UL : sectors;
            ulong end = start + count;

            for (int i = 0; i < extents.Count; i++)
            {
                VirtualFileExtent ext = extents[i];
                ulong extStart = ext.StartLba;
                ulong extEnd = extStart + ext.SectorCount;

                if (end <= extStart || start >= extEnd)
                    continue;

                ulong byteOffset = start > extStart ? (start - extStart) * SECTOR_SIZE : 0;
                string name = ext.HostPath ?? string.Empty;
                return mounted
                    ? $" file=\"{name}\" off=0x{byteOffset:X}"
                    : $" file=\"{name}\" off=0x{byteOffset:X}";
            }

            return null;
        }

        private bool TryFindSectorExtent(uint lsn, out VirtualFileExtent extent, out long fileOffset)
        {
            if (TryFindSectorExtent(virtualFileExtents, lsn, out extent, out fileOffset))
                return true;

            return TryFindSectorExtent(isoFileExtents, lsn, out extent, out fileOffset);
        }

        private static bool TryFindSectorExtent(List<VirtualFileExtent> extents, uint lsn, out VirtualFileExtent extent, out long fileOffset)
        {
            extent = null;
            fileOffset = 0;

            if (extents == null)
                return false;

            for (int i = 0; i < extents.Count; i++)
            {
                VirtualFileExtent ext = extents[i];
                if (lsn < ext.StartLba || lsn >= ext.StartLba + ext.SectorCount)
                    continue;

                extent = ext;
                fileOffset = ((long)(lsn - ext.StartLba)) * SECTOR_SIZE;
                return true;
            }

            return false;
        }
    }
}
