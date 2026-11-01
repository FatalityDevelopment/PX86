using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Collections.Generic;

namespace PX86
{
    public sealed partial class ISO
    {
        private struct Record
        {
            public uint Lba;
            public uint Size;
            public string Name;
            public bool Directory;
            public bool Valid;
        }

        private static Record ParseRecord(byte[] bytes, int offset)
        {
            if (offset < 0 || offset + 34 > bytes.Length)
                return default;
            int size = bytes[offset];
            int nameLength = bytes[offset + 32];
            if (size < 33 || offset + size > bytes.Length || 33 + nameLength > size)
                return default;
            return new Record
            {
                Lba = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 2)),
                Size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 10)),
                Directory = (bytes[offset + 25] & 2) != 0,
                Name = Encoding.ASCII.GetString(bytes, offset + 33, nameLength),
                Valid = true
            };
        }

        private static bool FileNameEquals(string existing, string requested)
        {
            if (existing.Equals(requested, StringComparison.OrdinalIgnoreCase))
                return true;
            // ISO-9660 version numbers are optional in caller paths.
            int a = existing.IndexOf(';');
            int b = requested.IndexOf(';');
            return existing.AsSpan(0, a < 0 ? existing.Length : a).Equals(requested.AsSpan(0, b < 0 ? requested.Length : b), StringComparison.OrdinalIgnoreCase);
        }

        public readonly struct Entry
        {
            public readonly string Path;
            public readonly uint Lba;
            public readonly uint Size;
            public readonly bool IsDirectory;
            internal Entry(string path, uint lba, uint size, bool directory)
            {
                Path = path;
                Lba = lba;
                Size = size;
                IsDirectory = directory;
            }
        }

        public Entry[] GetEntries()
        {
            lock (sync)
            {
                CheckDisposed();
                var entries = new System.Collections.Generic.List<Entry>();
                EnumerateDirectory(root, "", entries, 0);
                return entries.ToArray();
            }
        }

        public static Entry[] GetEntries(string imagePath)
        {
            using var iso = new ISO(imagePath);
            return iso.GetEntries();
        }

        private void EnumerateDirectory(Record folder, string prefix, System.Collections.Generic.List<Entry> entries, int depth)
        {
            if (depth > 32 || folder.Size > int.MaxValue)
                return;
            byte[] bytes = ReadRecord(folder);
            for (int p = 0; p < bytes.Length;)
            {
                int recordSize = bytes[p];
                if (recordSize == 0)
                {
                    p = ((p / SectorBytes) + 1) * SectorBytes;
                    continue;
                }

                Record entry = ParseRecord(bytes, p);
                if (!entry.Valid)
                    return;
                p += recordSize;
                if (entry.Name == "\0" || entry.Name == "\u0001")
                    continue;
                string fullPath = prefix + entry.Name;
                entries.Add(new Entry(fullPath, entry.Lba, entry.Size, entry.Directory));
                if (entry.Directory)
                    EnumerateDirectory(entry, fullPath + "/", entries, depth + 1);
            }
        }

        private bool FindEntry(string path, out Record record)
        {
            record = root;
            foreach (string component in path.Split('/'))
            {
                if (!record.Directory || !TryFindChild(record, component, out record))
                    return false;
            }

            return record.Valid;
        }

        private bool TryFindChild(Record parent, string name, out Record child)
        {
            child = default;
            if (parent.Size > int.MaxValue)
                return false;
            byte[] bytes = ReadRecord(parent);
            for (int p = 0; p < bytes.Length;)
            {
                int recordSize = bytes[p];
                if (recordSize == 0)
                {
                    p = ((p / SectorBytes) + 1) * SectorBytes;
                    continue;
                }

                Record entry = ParseRecord(bytes, p);
                if (!entry.Valid)
                    return false;
                if (entry.Name != "\0" && entry.Name != "\u0001" && FileNameEquals(entry.Name, name))
                {
                    child = entry;
                    return true;
                }

                p += recordSize;
            }

            return false;
        }

        private byte[] ReadRecord(Record record)
        {
            if (record.Size > int.MaxValue)
                throw new InvalidDataException("ISO file exceeds 2 GB byte-array limit.");
            byte[] bytes = new byte[(int)record.Size];
            if (bytes.Length == 0)
                return bytes;
            byte[] sector = new byte[SectorBytes];
            int remaining = bytes.Length;
            int dst = 0;
            uint lba = record.Lba;
            while (remaining != 0)
            {
                if (!TryReadSector(lba++, sector))
                    throw new EndOfStreamException("ISO extent truncated.");
                int count = Math.Min(remaining, SectorBytes);
                Buffer.BlockCopy(sector, 0, bytes, dst, count);
                dst += count;
                remaining -= count;
            }

            return bytes;
        }

        private bool virtualIsoReady;
        private VirtualIsoEntry virtualRoot;
        private readonly Dictionary<uint, byte[]> virtualIsoSectors = new Dictionary<uint, byte[]>();
        private readonly List<VirtualFileExtent> virtualFileExtents = new List<VirtualFileExtent>();
        private FileStream virtualSectorStream;
        private string virtualSectorStreamPath;
        private readonly FileStream[] virtualSectorStreams = new FileStream[8];
        private readonly string[] virtualSectorPaths = new string[8];
        private readonly ulong[] virtualSectorUses = new ulong[8];
        private ulong virtualSectorUse;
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
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return;
            try
            {
                virtualRoot = BuildVirtualDirectory(directory, string.Empty, null);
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
                    dir.Size = dirSectors * SectorBytes;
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
                byte[] pathL = BuildPathTable(dirs, false, pathTableSectors * SectorBytes);
                byte[] pathM = BuildPathTable(dirs, true, pathTableSectors * SectorBytes);
                StoreSectorArray(pathTableLba, pathL);
                StoreSectorArray(pathTableMLba, pathM);
                for (int i = 0; i < dirs.Count; i++)
                    StoreSectorArray(dirs[i].Lba, BuildDirectorySectors(dirs[i]));
                virtualLength = (long)nextLba * SectorBytes;
                virtualIsoReady = true;
            }
            catch (Exception ex)
            {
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
            try
            {
                directories = Directory.GetDirectories(hostPath);
            }
            catch
            {
                directories = new string[0];
            }

            try
            {
                files = Directory.GetFiles(hostPath);
            }
            catch
            {
                files = new string[0];
            }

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
                int recordLength = DirectoryRecordLength(Encoding.ASCII.GetByteCount(dir.Children[i].Name));
                int sectorOffset = size % SectorBytes;
                if (sectorOffset + recordLength > SectorBytes)
                    size += SectorBytes - sectorOffset;
                size += recordLength;
            }

            return Math.Max(SectorBytes, AlignBytes(size, SectorBytes));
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
            return (bytes + SectorBytes - 1) / SectorBytes;
        }

        private void StoreSectorArray(uint startLba, byte[] data)
        {
            int sectors = AlignSectors(data.Length);
            for (int i = 0; i < sectors; i++)
            {
                byte[] sector = new byte[SectorBytes];
                int src = i * SectorBytes;
                int count = Math.Min(SectorBytes, data.Length - src);
                if (count > 0)
                    Buffer.BlockCopy(data, (int)((uint)src), sector, (int)(0u), (int)((uint)count));
                virtualIsoSectors[startLba + (uint)i] = sector;
            }
        }

        private static byte[] BuildPrimaryVolumeDescriptor(uint volumeSectors, int pathTableBytes, uint pathTableLba, uint pathTableMLba, VirtualIsoEntry root)
        {
            byte[] pvd = new byte[SectorBytes];
            pvd[0] = 0x01;
            WriteAscii(pvd, 1, "CD001", 5);
            pvd[6] = 0x01;
            WriteAscii(pvd, 8, "PLAYSTATION", 32);
            WriteAscii(pvd, 40, "PS2DISC", 32);
            WriteBothEndian32(pvd, 80, volumeSectors);
            WriteBothEndian16(pvd, 120, 1);
            WriteBothEndian16(pvd, 124, 1);
            WriteBothEndian16(pvd, 128, SectorBytes);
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
            byte[] term = new byte[SectorBytes];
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
                    idBytes = new byte[]
                    {
                        0
                    };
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
                Buffer.BlockCopy(idBytes, (int)(0u), table, (int)((uint)offset), (int)((uint)idBytes.Length));
                offset += idBytes.Length;
                if ((idBytes.Length & 1) != 0)
                    offset++;
            }

            return table;
        }

        private static byte[] BuildDirectorySectors(VirtualIsoEntry dir)
        {
            byte[] data = new byte[Math.Max(SectorBytes, AlignBytes(dir.Size, SectorBytes))];
            int offset = 0;
            offset += WriteDirectoryRecord(data, offset, dir, "\u0000", true);
            offset += WriteDirectoryRecord(data, offset, dir.Parent ?? dir, "\u0001", true);
            for (int i = 0; i < dir.Children.Count; i++)
            {
                VirtualIsoEntry entry = dir.Children[i];
                int recordLength = DirectoryRecordLength(Encoding.ASCII.GetByteCount(entry.Name));
                int sectorOffset = offset % SectorBytes;
                if (sectorOffset + recordLength > SectorBytes)
                    offset += SectorBytes - sectorOffset;
                offset += WriteDirectoryRecord(data, offset, entry, entry.Name, entry.IsDirectory);
            }

            return data;
        }

        private static int WriteDirectoryRecord(byte[] data, int offset, VirtualIsoEntry entry, string id, bool isDirectory)
        {
            byte[] idBytes;
            if (id == "\u0000")
                idBytes = new byte[]
                {
                    0
                };
            else if (id == "\u0001")
                idBytes = new byte[]
                {
                    1
                };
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
            Buffer.BlockCopy(idBytes, (int)(0u), data, (int)((uint)(offset + 33)), (int)((uint)idBytes.Length));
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
            if (!virtualIsoReady || output == null || output.Length < SectorBytes)
                return false;
            Array.Clear(output, 0, SectorBytes);
            if (virtualIsoSectors.TryGetValue(lsn, out byte[] sector))
            {
                Buffer.BlockCopy(sector, (int)(0u), output, (int)(0u), (int)(SectorBytes));
                return true;
            }

            // Extents are assigned monotonically at mount. Do not scan every
            // preceding file on every 2 KiB sector read.
            int low = 0, high = virtualFileExtents.Count - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                VirtualFileExtent ext = virtualFileExtents[mid];
                if (lsn < ext.StartLba)
                {
                    high = mid - 1;
                    continue;
                }

                if ((ulong)lsn >= (ulong)ext.StartLba + ext.SectorCount)
                {
                    low = mid + 1;
                    continue;
                }

                long fileOffset = ((long)(lsn - ext.StartLba)) * SectorBytes;
                if (fileOffset >= ext.Size)
                    return true;
                FileStream fs = GetVirtualSectorStream(ext.HostPath);
                if (fs == null)
                    return false;
                if (fs.Position != fileOffset)
                    fs.Seek(fileOffset, SeekOrigin.Begin);
                int total = 0;
                int limit = (int)Math.Min(SectorBytes, ext.Size - fileOffset);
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

                if (virtualSectorUses[i] < virtualSectorUses[victim])
                    victim = i;
            }

            FileStream opened;
            try
            {
                opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex)when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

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
            Buffer.BlockCopy(bytes, (int)(0u), data, (int)((uint)offset), (int)((uint)count));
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
            return (uint)data[offset + 0] | ((uint)data[offset + 1] << 8) | ((uint)data[offset + 2] << 16) | ((uint)data[offset + 3] << 24);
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

        private long virtualLength;
    }
}
