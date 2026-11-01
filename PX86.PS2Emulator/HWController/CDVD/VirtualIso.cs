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
        private void ClearVirtualIso()
        {
            CloseVirtualSectorStream();
            virtualIsoReady = false;
            virtualRoot = null;
            virtualIsoSectors.Clear();
            virtualFileExtents.Clear();
        }

        private void BuildVirtualIsoFromMountedRoot()
        {
            ClearVirtualIso();

            if (string.IsNullOrEmpty(mountedRoot) || !Directory.Exists(mountedRoot))
                return;

            try
            {
                virtualRoot = BuildVirtualDirectory(mountedRoot, string.Empty, null);

                List<VirtualIsoEntry> dirs = new List<VirtualIsoEntry>();
                CollectDirectories(virtualRoot, dirs);

                int pathTableBytes = CalculatePathTableSize(dirs);
                int pathTableSectors = Math.Max(1, AlignSectors(pathTableBytes));

                uint pathTableLba = 18;
                uint pathTableMLba = pathTableLba + (uint)pathTableSectors;
                uint nextLba = pathTableMLba + (uint)pathTableSectors;

                for (int i = 0; i < dirs.Count; i++)
                {
                    VirtualIsoEntry dir = dirs[i];
                    dir.DirectoryNumber = i + 1;
                    dir.Size = CalculateDirectoryByteSize(dir);
                    int dirSectors = Math.Max(1, AlignSectors(dir.Size));
                    dir.Size = dirSectors * SECTOR_SIZE;
                    dir.Lba = nextLba;
                    nextLba += (uint)dirSectors;
                }

                for (int i = 0; i < dirs.Count; i++)
                {
                    VirtualIsoEntry dir = dirs[i];
                    for (int c = 0; c < dir.Children.Count; c++)
                    {
                        VirtualIsoEntry child = dir.Children[c];
                        if (child.IsDirectory)
                            continue;

                        FileInfo fi = new FileInfo(child.HostPath);
                        child.Size = unchecked((int)Math.Min(fi.Length, int.MaxValue));
                        child.Lba = nextLba;
                        int fileSectors = Math.Max(1, AlignSectors(child.Size));
                        virtualFileExtents.Add(new VirtualFileExtent { StartLba = child.Lba, SectorCount = (uint)fileSectors, HostPath = child.HostPath, Size = fi.Length });
                        nextLba += (uint)fileSectors;
                    }
                }

                virtualIsoSectors[16] = BuildPrimaryVolumeDescriptor(nextLba, pathTableBytes, pathTableLba, pathTableMLba, virtualRoot);
                virtualIsoSectors[17] = BuildVolumeDescriptorTerminator();

                byte[] pathL = BuildPathTable(dirs, false, pathTableSectors * SECTOR_SIZE);
                byte[] pathM = BuildPathTable(dirs, true, pathTableSectors * SECTOR_SIZE);
                StoreSectorArray(pathTableLba, pathL);
                StoreSectorArray(pathTableMLba, pathM);

                for (int i = 0; i < dirs.Count; i++)
                    StoreSectorArray(dirs[i].Lba, BuildDirectorySectors(dirs[i]));

                driveLength = (long)nextLba * SECTOR_SIZE;
                virtualIsoReady = true;
            }
            catch (Exception ex)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"[CDVD] Failed to build mounted virtual ISO from '{mountedRoot}': {ex.Message}");
                ClearVirtualIso();
            }
        }

        private static VirtualIsoEntry BuildVirtualDirectory(string hostPath, string name, VirtualIsoEntry parent)
        {
            VirtualIsoEntry dir = new VirtualIsoEntry();
            dir.Name = name;
            dir.HostPath = hostPath;
            dir.Parent = parent;
            dir.IsDirectory = true;

            string[] directories;
            string[] files;

            try { directories = Directory.GetDirectories(hostPath); } catch { directories = new string[0]; }
            try { files = Directory.GetFiles(hostPath); } catch { files = new string[0]; }

            Array.Sort(directories, StringComparer.OrdinalIgnoreCase);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < directories.Length; i++)
            {
                string childName = ToIsoDirectoryName(Path.GetFileName(directories[i]));
                if (string.IsNullOrEmpty(childName))
                    continue;
                dir.Children.Add(BuildVirtualDirectory(directories[i], childName, dir));
            }

            for (int i = 0; i < files.Length; i++)
            {
                string fileName = ToIsoFileName(Path.GetFileName(files[i]));
                if (string.IsNullOrEmpty(fileName))
                    continue;

                FileInfo fi = new FileInfo(files[i]);
                VirtualIsoEntry file = new VirtualIsoEntry();
                file.Name = fileName;
                file.HostPath = files[i];
                file.Parent = dir;
                file.IsDirectory = false;
                file.Size = unchecked((int)Math.Min(fi.Length, int.MaxValue));
                dir.Children.Add(file);
            }

            return dir;
        }

        private static string ToIsoDirectoryName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            name = name.Trim().ToUpperInvariant();
            int semi = name.IndexOf(';');
            if (semi >= 0)
                name = name.Substring(0, semi);

            return SanitizeIsoName(name, false);
        }

        private static string ToIsoFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            name = name.Trim().ToUpperInvariant();
            int semi = name.IndexOf(';');
            if (semi >= 0)
                name = name.Substring(0, semi);

            name = SanitizeIsoName(name, true);
            if (name.Length == 0)
                return string.Empty;

            return name + ";1";
        }

        private static string SanitizeIsoName(string name, bool allowDot)
        {
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool ok = (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                if (allowDot && c == '.')
                    ok = true;
                sb.Append(ok ? c : '_');
            }
            return sb.ToString();
        }

        private static void CollectDirectories(VirtualIsoEntry dir, List<VirtualIsoEntry> dirs)
        {
            dirs.Add(dir);
            for (int i = 0; i < dir.Children.Count; i++)
            {
                if (dir.Children[i].IsDirectory)
                    CollectDirectories(dir.Children[i], dirs);
            }
        }

        private static int CalculatePathTableSize(List<VirtualIsoEntry> dirs)
        {
            int size = 0;
            for (int i = 0; i < dirs.Count; i++)
            {
                int len = dirs[i].Parent == null ? 1 : Encoding.ASCII.GetByteCount(dirs[i].Name);
                size += 8 + len + ((len & 1) == 0 ? 0 : 1);
            }
            return size;
        }

        private static int CalculateDirectoryByteSize(VirtualIsoEntry dir)
        {
            int size = DirectoryRecordLength(1) * 2;

            for (int i = 0; i < dir.Children.Count; i++)
            {
                int recordLength = DirectoryRecordLength(
                    Encoding.ASCII.GetByteCount(dir.Children[i].Name));

                int sectorOffset = size % SECTOR_SIZE;

                if (sectorOffset + recordLength > SECTOR_SIZE)
                    size += SECTOR_SIZE - sectorOffset;

                size += recordLength;
            }

            return Math.Max(SECTOR_SIZE, AlignBytes(size, SECTOR_SIZE));
        }

        private static int DirectoryRecordLength(int nameLength)
        {
            int len = 33 + nameLength;
            if ((len & 1) != 0)
                len++;
            return len;
        }

        private static int AlignBytes(int value, int align)
        {
            return (value + align - 1) & ~(align - 1);
        }

        private static int AlignSectors(int bytes)
        {
            return (bytes + SECTOR_SIZE - 1) / SECTOR_SIZE;
        }

        private void StoreSectorArray(uint startLba, byte[] data)
        {
            int sectors = AlignSectors(data.Length);
            for (int i = 0; i < sectors; i++)
            {
                byte[] sector = new byte[SECTOR_SIZE];
                int src = i * SECTOR_SIZE;
                int count = Math.Min(SECTOR_SIZE, data.Length - src);
                if (count > 0)
                    NativeHelpers.CopyUnmanaged(data, (uint)src, sector, 0u, (uint)count);
                virtualIsoSectors[startLba + (uint)i] = sector;
            }
        }

        private static byte[] BuildPrimaryVolumeDescriptor(uint volumeSectors, int pathTableBytes, uint pathTableLba, uint pathTableMLba, VirtualIsoEntry root)
        {
            byte[] pvd = new byte[SECTOR_SIZE];
            pvd[0] = 0x01;
            WriteAscii(pvd, 1, "CD001", 5);
            pvd[6] = 0x01;
            WriteAscii(pvd, 8, "PLAYSTATION", 32);
            WriteAscii(pvd, 40, "PS2DISC", 32);
            WriteBothEndian32(pvd, 80, volumeSectors);
            WriteBothEndian16(pvd, 120, 1);
            WriteBothEndian16(pvd, 124, 1);
            WriteBothEndian16(pvd, 128, SECTOR_SIZE);
            WriteBothEndian32(pvd, 132, (uint)pathTableBytes);
            WriteLe32(pvd, 140, pathTableLba);
            WriteLe32(pvd, 144, 0);
            WriteBe32(pvd, 148, pathTableMLba);
            WriteBe32(pvd, 152, 0);
            WriteDirectoryRecord(pvd, 156, root, "\u0000", true);
            WriteAscii(pvd, 318, "PS2EMU", 128);
            WriteAscii(pvd, 446, "PS2EMU", 128);
            return pvd;
        }

        private static byte[] BuildVolumeDescriptorTerminator()
        {
            byte[] term = new byte[SECTOR_SIZE];
            term[0] = 0xFF;
            WriteAscii(term, 1, "CD001", 5);
            term[6] = 0x01;
            return term;
        }

        private static byte[] BuildPathTable(List<VirtualIsoEntry> dirs, bool bigEndian, int totalBytes)
        {
            byte[] table = new byte[totalBytes];
            int offset = 0;
            for (int i = 0; i < dirs.Count; i++)
            {
                VirtualIsoEntry dir = dirs[i];
                string id = dir.Parent == null ? "\u0000" : dir.Name;
                byte[] idBytes = Encoding.ASCII.GetBytes(id);
                if (dir.Parent == null)
                    idBytes = new byte[] { 0 };

                table[offset++] = (byte)idBytes.Length;
                table[offset++] = 0;
                if (bigEndian)
                    WriteBe32(table, offset, dir.Lba);
                else
                    WriteLe32(table, offset, dir.Lba);
                offset += 4;

                ushort parentNum = (ushort)(dir.Parent == null ? 1 : dir.Parent.DirectoryNumber);
                if (bigEndian)
                    WriteBe16(table, offset, parentNum);
                else
                    WriteLe16(table, offset, parentNum);
                offset += 2;

                NativeHelpers.CopyUnmanaged(idBytes, 0u, table, (uint)offset, (uint)idBytes.Length);
                offset += idBytes.Length;
                if ((idBytes.Length & 1) != 0)
                    offset++;
            }
            return table;
        }


        private static byte[] BuildDirectorySectors(VirtualIsoEntry dir)
        {
            byte[] data = new byte[
                Math.Max(SECTOR_SIZE, AlignBytes(dir.Size, SECTOR_SIZE))];

            int offset = 0;

            offset += WriteDirectoryRecord(
                data, offset, dir, "\u0000", true);

            offset += WriteDirectoryRecord(
                data, offset, dir.Parent ?? dir, "\u0001", true);

            for (int i = 0; i < dir.Children.Count; i++)
            {
                VirtualIsoEntry entry = dir.Children[i];

                int recordLength = DirectoryRecordLength(
                    Encoding.ASCII.GetByteCount(entry.Name));

                int sectorOffset = offset % SECTOR_SIZE;

                if (sectorOffset + recordLength > SECTOR_SIZE)
                    offset += SECTOR_SIZE - sectorOffset;

                offset += WriteDirectoryRecord(
                    data,
                    offset,
                    entry,
                    entry.Name,
                    entry.IsDirectory);
            }

            return data;
        }


        private static int WriteDirectoryRecord(byte[] data, int offset, VirtualIsoEntry entry, string id, bool isDirectory)
        {
            byte[] idBytes;
            if (id == "\u0000")
                idBytes = new byte[] { 0 };
            else if (id == "\u0001")
                idBytes = new byte[] { 1 };
            else
                idBytes = Encoding.ASCII.GetBytes(id);

            int len = DirectoryRecordLength(idBytes.Length);
            data[offset + 0] = (byte)len;
            data[offset + 1] = 0;
            WriteBothEndian32(data, offset + 2, entry.Lba);
            WriteBothEndian32(data, offset + 10, (uint)Math.Max(0, entry.Size));
            WriteIsoDate(data, offset + 18);
            data[offset + 25] = (byte)(isDirectory ? 0x02 : 0x00);
            data[offset + 26] = 0;
            data[offset + 27] = 0;
            WriteBothEndian16(data, offset + 28, 1);
            data[offset + 32] = (byte)idBytes.Length;
            NativeHelpers.CopyUnmanaged(idBytes, 0u, data, (uint)(offset + 33), (uint)idBytes.Length);
            return len;
        }

        private static void WriteIsoDate(byte[] data, int offset)
        {
            DateTime now = DateTime.Now;
            data[offset + 0] = (byte)(now.Year - 1900);
            data[offset + 1] = (byte)now.Month;
            data[offset + 2] = (byte)now.Day;
            data[offset + 3] = (byte)now.Hour;
            data[offset + 4] = (byte)now.Minute;
            data[offset + 5] = (byte)now.Second;
            data[offset + 6] = 0;
        }

        private bool TryReadVirtualIsoSector(uint lsn, byte[] output)
        {
            if (!virtualIsoReady || output == null || output.Length < SECTOR_SIZE)
                return false;

            Array.Clear(output, 0, SECTOR_SIZE);

            if (virtualIsoSectors.TryGetValue(lsn, out byte[] sector))
            {
                NativeHelpers.CopyUnmanaged(sector, 0u, output, 0u, SECTOR_SIZE);
                return true;
            }

            // Extents are assigned monotonically at mount. Do not scan every
            // preceding file on every 2 KiB sector read.
            int low = 0, high = virtualFileExtents.Count - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                VirtualFileExtent ext = virtualFileExtents[mid];
                if (lsn < ext.StartLba) { high = mid - 1; continue; }
                if ((ulong)lsn >= (ulong)ext.StartLba + ext.SectorCount) { low = mid + 1; continue; }

                long fileOffset = ((long)(lsn - ext.StartLba)) * SECTOR_SIZE;
                if (fileOffset >= ext.Size)
                    return true;

                FileStream fs = GetVirtualSectorStream(ext.HostPath);
                if (fs == null)
                    return false;

                if (fs.Position != fileOffset) fs.Seek(fileOffset, SeekOrigin.Begin);
                int total = 0;
                int limit = (int)Math.Min(SECTOR_SIZE, ext.Size - fileOffset);
                while (total < limit)
                {
                    int read = fs.Read(output, total, limit - total);
                    if (read <= 0)
                        break;
                    total += read;
                }
                return true;
            }

            return true;
        }

        private FileStream GetVirtualSectorStream(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;

            if (virtualSectorStream != null && string.Equals(virtualSectorStreamPath, path, StringComparison.OrdinalIgnoreCase))
                return virtualSectorStream;

            int victim = 0;
            for (int i = 0; i < virtualSectorStreams.Length; i++)
            {
                if (virtualSectorStreams[i] != null && string.Equals(virtualSectorPaths[i], path, StringComparison.OrdinalIgnoreCase))
                {
                    virtualSectorUses[i] = ++virtualSectorUse;
                    virtualSectorStreamPath = path;
                    return virtualSectorStream = virtualSectorStreams[i];
                }
                if (virtualSectorUses[i] < virtualSectorUses[victim]) victim = i;
            }
            FileStream opened;
            try { opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            virtualSectorStreams[victim]?.Dispose();
            virtualSectorStreams[victim] = opened;
            virtualSectorPaths[victim] = path;
            virtualSectorUses[victim] = ++virtualSectorUse;
            virtualSectorStream = opened;
            virtualSectorStreamPath = path;
            return virtualSectorStream;
        }

        private void CloseVirtualSectorStream()
        {
            for (int i = 0; i < virtualSectorStreams.Length; i++)
            {
                virtualSectorStreams[i]?.Dispose();
                virtualSectorStreams[i] = null;
                virtualSectorPaths[i] = null;
                virtualSectorUses[i] = 0;
            }
            virtualSectorUse = 0;
            virtualSectorStream = null;
            virtualSectorStreamPath = null;
        }

        private static void WriteAscii(byte[] data, int offset, string text, int length)
        {
            for (int i = 0; i < length; i++)
                data[offset + i] = (byte)' ';

            if (string.IsNullOrEmpty(text))
                return;

            byte[] bytes = Encoding.ASCII.GetBytes(text);
            int count = Math.Min(length, bytes.Length);
            NativeHelpers.CopyUnmanaged(bytes, 0u, data, (uint)offset, (uint)count);
        }

        private static void WriteLe16(byte[] data, int offset, int value)
        {
            data[offset + 0] = (byte)(value & 0xFF);
            data[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteBe16(byte[] data, int offset, int value)
        {
            data[offset + 0] = (byte)((value >> 8) & 0xFF);
            data[offset + 1] = (byte)(value & 0xFF);
        }

        private static void WriteLe32(byte[] data, int offset, uint value)
        {
            data[offset + 0] = (byte)(value & 0xFF);
            data[offset + 1] = (byte)((value >> 8) & 0xFF);
            data[offset + 2] = (byte)((value >> 16) & 0xFF);
            data[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void WriteBe32(byte[] data, int offset, uint value)
        {
            data[offset + 0] = (byte)((value >> 24) & 0xFF);
            data[offset + 1] = (byte)((value >> 16) & 0xFF);
            data[offset + 2] = (byte)((value >> 8) & 0xFF);
            data[offset + 3] = (byte)(value & 0xFF);
        }

        private static void WriteBothEndian16(byte[] data, int offset, int value)
        {
            WriteLe16(data, offset, value);
            WriteBe16(data, offset + 2, value);
        }

        private static void WriteBothEndian32(byte[] data, int offset, uint value)
        {
            WriteLe32(data, offset, value);
            WriteBe32(data, offset + 4, value);
        }

        private sealed class VirtualIsoEntry
        {
            public string Name;
            public string HostPath;
            public bool IsDirectory;
            public VirtualIsoEntry Parent;
            public readonly List<VirtualIsoEntry> Children = new List<VirtualIsoEntry>();
            public uint Lba;
            public int Size;
            public int DirectoryNumber;
        }

        private sealed class VirtualFileExtent
        {
            public uint StartLba;
            public uint SectorCount;
            public string HostPath;
            public long Size;
        }

        private static IsoDirRecord ReadIsoDirRecord(byte[] data, int offset)
        {
            IsoDirRecord record = new IsoDirRecord();

            if (data == null || offset < 0 || offset >= data.Length)
                return record;

            int len = data[offset];
            if (len < 34 || offset + len > data.Length)
                return record;

            int nameLen = data[offset + 32];
            if (nameLen <= 0)
                return record;

            if (offset + 33 + nameLen > data.Length)
                return record;

            record.Valid = true;
            record.Lba = ReadLe32(data, offset + 2);
            record.Size = unchecked((int)ReadLe32(data, offset + 10));
            record.Flags = data[offset + 25];
            record.IsDirectory = (record.Flags & 0x02) != 0;

            if (nameLen == 1 && data[offset + 33] == 0)
                record.Name = "\u0000";
            else if (nameLen == 1 && data[offset + 33] == 1)
                record.Name = "\u0001";
            else
                record.Name = System.Text.Encoding.ASCII.GetString(data, offset + 33, nameLen).TrimEnd(' ');

            return record;
        }

        private static uint ReadLe32(byte[] data, int offset)
        {
            return
                (uint)data[offset + 0] |
                ((uint)data[offset + 1] << 8) |
                ((uint)data[offset + 2] << 16) |
                ((uint)data[offset + 3] << 24);
        }

        private struct IsoDirRecord
        {
            public bool Valid;
            public uint Lba;
            public int Size;
            public byte Flags;
            public bool IsDirectory;
            public string Name;
        }

    }
}
