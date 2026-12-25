using PX86;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace PX86.PS2Emulator.HWController
{
    // ATA remains sector-addressed. APA owns the root catalog, PFS owns each file
    // catalog; only file payload extents are redirected to ordinary host files.
    internal sealed partial class DirectoryHardDrive : IDisposable
    {
        private readonly string root;
        private readonly HddShadow table;
        private readonly List<Partition> partitions = new();
        private bool tableDirty = true;
        private readonly Dictionary<string, FileStream> readers = new(StringComparer.Ordinal);
        public bool Valid { get; private set; }
        public uint TotalSectors => table.TotalSectors;

        // Startup report. A record is a guest-written sector the drive holds, wherever it
        // lives (drive table, a partition's shadow, or an exported file); the emulator's own
        // catalog/slack bookkeeping is not. New = guest records added since the last start.
        public int GuestRecords { get; private set; }
        public int NewGuestRecords { get; private set; }

        // For the read/write trace: the partition a sector belongs to, and the file that
        // owns it when it is file payload.
        public string DescribeSector(uint sector)
        {
            Partition? part = FindPartition(sector);
            if (part == null)
                return "(no partition)";
            string name = System.IO.Path.GetFileName(part.Path);
            if (IsHeader(part, sector))
                return $"part=\"{name}\" (APA header)";
            Extent? extent = FindExtent(part.Extents, sector);
            return extent != null
                ? $"part=\"{name}\" file=\"{extent.Name.Replace('\\', '/')}\""
                : $"part=\"{name}\"";
        }

        private int CountGuestRecords()
        {
            int total = table.CountGuestSectors(TotalSectors, _ => false);
            foreach (Partition part in partitions)
            {
                List<Extent> extents = part.Extents;
                total += part.Shadow.CountGuestSectors(TotalSectors, key => FindExtent(extents, key) != null);
                foreach (Extent extent in extents)
                    total += (int)extent.Count;
            }
            return total;
        }

        private sealed class Partition : IDisposable
        {
            public uint Start;
            public ushort Type;
            public string Path = "";
            public HddShadow Shadow = null!;
            public List<(uint Start, uint Length)> Parts = new();
            public List<FileEntry> Files = new();
            public List<Extent> Extents = new();
            public bool LayoutDirty = true;
            public bool Dirty = true;
            public void Dispose() => Shadow.Dispose();
        }

        internal sealed class FileEntry
        {
            public string Name { get; set; } = "";
            public uint Inode { get; set; }
            public long Size { get; set; }
            public bool Directory { get; set; }
            public List<Extent> Extents { get; set; } = new();
        }

        internal sealed class Extent
        {
            public uint Sector { get; set; }
            public uint Count { get; set; }
            public long Offset { get; set; }
            public string Name { get; set; } = "";
            public long Size { get; set; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string HostPath { get; set; } = "";
        }

        // totalSectors: the size the drive is to report; 0 keeps the one it has.
        public DirectoryHardDrive(string path, uint totalSectors)
        {
            root = System.IO.Path.GetFullPath(path);
            Directory.CreateDirectory(root);
            bool existed = File.Exists(System.IO.Path.Combine(root, ".part"));
            table = new HddShadow(System.IO.Path.Combine(root, ".part"), totalSectors == 0 ? Dev9.HardDrive.DefaultTotalSectors : totalSectors);
            if (!table.Valid || table.TotalSectors < 2 || table.TotalSectors > 0x10000000 ||
                (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return;
            if (totalSectors != 0 && totalSectors != table.TotalSectors)
            {
                if (EndsWithin(totalSectors)) table.Resize(totalSectors);
                else ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[HDD] The drive stays at {table.TotalSectors >> 21} GB: its partitions do not fit on {totalSectors >> 21} GB.");
            }
            if (!existed) ImportLegacySectors();
            Valid = RefreshPartitions();
            if (!Valid) { ReleaseHostFiles(); return; }
            // Like the memory card's directory mode: the host folder is the source of
            // truth at boot. Host-side additions, edits and deletions are brought into
            // each PFS partition before the guest ever mounts it.
            foreach (Partition part in partitions)
                if (part.Type == 0x100)
                {
                    ImportHostChanges(part);
                    IndexDirectories(part);
                }
            GuestRecords = CountGuestRecords();
            // A drive without a stored count (first start with this counter) sets the
            // baseline instead of calling everything already on it new.
            NewGuestRecords = table.HasStoredGuestRecords
                ? Math.Max(0, GuestRecords - (int)table.StoredGuestRecords)
                : 0;
            table.StoreGuestRecords((uint)GuestRecords);
            ReleaseHostFiles();
        }

        // Whether everything on the drive lies below this size.
        private bool EndsWithin(uint size)
        {
            if (size >= TotalSectors) return true;
            foreach (uint key in table.Keys)
                if (key >= size && key < TotalSectors) return false;
            byte[] header = new byte[1024];
            HashSet<uint> visited = [];
            uint sector = 0;
            do
            {
                if (!visited.Add(sector) || sector >= size - 1) return false;
                header.AsSpan().Clear();
                table.Read(sector, header.AsSpan(0, 512));
                table.Read(sector + 1, header.AsSpan(512, 512));
                // A blank drive, or no partition table at all.
                if (U32(header, 4) != 0x00415041 || !Checksum(header)) return sector == 0;
                if ((ulong)sector + U32(header, 68) > size) return false;
                sector = U32(header, 8);
            } while (sector != 0);
            return true;
        }

        public void Read(uint sector, Span<byte> data)
        {
            ResyncOnDirectoryRead(sector);
            data.Clear();
            Partition? part = FindPartition(sector);
            if (part == null || IsHeader(part, sector))
            {
                table.Read(sector, data);
                return;
            }
            if (part.Shadow.Read(sector, data) || table.Read(sector, data)) return;
            part.Shadow.Read(sector | 0x40000000u, data); // retained slack in a partial file sector
            Extent? extent = FindExtent(part.Extents, sector);
            if (extent != null) ReadFile(part, extent, sector, data);
        }

        public void Write(uint sector, ReadOnlySpan<byte> data)
        {
            Partition? part = FindPartition(sector);
            if (part == null || IsHeader(part, sector))
            {
                table.Write(sector, data);
                tableDirty = true;
                return;
            }
            // New data may arrive before its inode/bitmap. Keep it until a coherent
            // PFS catalog exists, rather than guessing ownership from sector bytes.
            part.Shadow.Write(sector, data);
            part.Dirty = true;
            if (FindExtent(part.Extents, sector) == null) part.LayoutDirty = true;
        }

        public bool Flush()
        {
            if (!Valid) return false;
            if (tableDirty && !RefreshPartitions()) { ReleaseHostFiles(); return false; }
            foreach (Partition part in partitions)
            {
                if (part.Dirty && part.Type == 0x100 && !ExportFiles(part))
                {
                    // An unformatted or partially updated PFS is still valid raw
                    // media. Preserve it verbatim for the guest to finish/recover.
                    part.Shadow.Flush();
                    continue;
                }
                part.Shadow.Flush();
            }
            table.Flush();
            ReleaseHostFiles();
            return true;
        }

        private void ImportLegacySectors()
        {
            string oldPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(root)!, "fs",
                System.IO.Path.GetFileName(root) + "_sectors");
            if (!Directory.Exists(oldPath)) return;
            byte[] data = new byte[512];
            foreach (string file in Directory.EnumerateFiles(oldPath, "*.bin"))
            {
                if (!uint.TryParse(System.IO.Path.GetFileNameWithoutExtension(file),
                    System.Globalization.NumberStyles.HexNumber, null, out uint chunk) || (ulong)chunk * 2048 >= TotalSectors)
                    continue;
                using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                for (uint i = 0; i < 2048 && source.Position < source.Length && (ulong)chunk * 2048 + i < TotalSectors; i++)
                {
                    data.AsSpan().Clear();
                    int read = 0;
                    while (read < 512)
                    {
                        int got = source.Read(data, read, 512 - read);
                        if (got == 0) break;
                        read += got;
                    }
                    if (data.AsSpan().IndexOfAnyExcept((byte)0) >= 0) table.Write(chunk * 2048 + i, data);
                }
            }
            table.Flush();
        }

        private Partition? FindPartition(uint sector)
        {
            foreach (Partition part in partitions)
                foreach (var region in part.Parts)
                    if (sector >= region.Start && (ulong)sector < (ulong)region.Start + region.Length)
                        return part;
            return null;
        }

        private static bool IsHeader(Partition part, uint sector)
        {
            foreach (var region in part.Parts)
                if (sector >= region.Start && sector - region.Start < 2) return true;
            return false;
        }

        private bool RefreshPartitions()
        {
            byte[] header = new byte[1024];
            var headers = new List<byte[]>();
            var visited = new HashSet<uint>();
            uint sector = 0;
            do
            {
                if (!visited.Add(sector) || sector >= TotalSectors - 1) return false;
                header.AsSpan().Clear();
                table.Read(sector, header.AsSpan(0, 512));
                table.Read(sector + 1, header.AsSpan(512, 512));
                if (U32(header, 4) != 0x00415041 || !Checksum(header))
                {
                    // Blank drives and in-progress APA header writes aren't an
                    // excuse to discard the last complete partition catalog.
                    return true;
                }
                if (U32(header, 64) != sector || U32(header, 68) < 2 ||
                    (ulong)sector + U32(header, 68) > TotalSectors) return false;
                headers.Add(header);
                sector = U32(header, 8);
                header = new byte[1024];
            } while (sector != 0);

            // APA's swap-temp operation can exchange two names in one commit.
            // Move the affected folders aside first so neither overwrites the other.
            var renames = new List<(Partition Part, string Target)>();
            foreach (byte[] h in headers)
            {
                if (U16(h, 72) == 0 || (U16(h, 74) & 1) != 0) continue;
                Partition? existing = partitions.Find(p => p.Start == U32(h, 64));
                if (existing == null) continue;
                string target = System.IO.Path.Combine(root, HostName(Encoding.UTF8.GetString(h, 16, 32).TrimEnd('\0')));
                if (existing.Path != target) renames.Add((existing, target));
            }
            if (renames.Select(r => r.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != renames.Count) return false;
            foreach (var rename in renames)
                if (!SafePath(root, rename.Target) || (Directory.Exists(rename.Target) &&
                    !renames.Exists(other => other.Part.Path.Equals(rename.Target, StringComparison.OrdinalIgnoreCase)))) return false;
            foreach (var rename in renames)
                MovePartition(rename.Part, System.IO.Path.Combine(root, ".part-" + Guid.NewGuid().ToString("N")));
            foreach (var rename in renames) MovePartition(rename.Part, rename.Target);

            var next = new List<Partition>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (byte[] h in headers)
            {
                ushort type = U16(h, 72);
                if (type == 0 || (U16(h, 74) & 1) != 0) continue;
                string name = Encoding.UTF8.GetString(h, 16, 32).TrimEnd('\0');
                string path = System.IO.Path.Combine(root, HostName(name));
                if (!paths.Add(path) || !SafePath(root, path)) return false;
                uint start = U32(h, 64);
                Partition? part = partitions.Find(p => p.Start == start);
                if (part == null)
                {
                    Directory.CreateDirectory(path);
                    part = new Partition { Start = start, Type = type, Path = path,
                        Shadow = new HddShadow(System.IO.Path.Combine(path, ".fs"), TotalSectors) };
                    if (!part.Shadow.Valid) { part.Dispose(); return false; }
                    if (!LoadCatalog(part)) { part.Dispose(); return false; }
                    Reindex(part);
                    partitions.Add(part);
                }
                part.Type = type;
                var regions = new List<(uint Start, uint Length)> { (start, U32(h, 68)) };
                uint subs = U32(h, 76);
                if (subs > 64) return false;
                for (int i = 0; i < subs; i++)
                {
                    uint subStart = U32(h, 512 + i * 8), length = U32(h, 516 + i * 8);
                    if (length < 2 || (ulong)subStart + length > TotalSectors) return false;
                    regions.Add((subStart, length));
                }
                if (!part.Parts.SequenceEqual(regions)) part.LayoutDirty = part.Dirty = true;
                part.Parts = regions;
                next.Add(part);
            }
            var allRegions = next.SelectMany(p => p.Parts).OrderBy(r => r.Start).ToArray();
            for (int i = 1; i < allRegions.Length; i++)
                if ((ulong)allRegions[i - 1].Start + allRegions[i - 1].Length > allRegions[i].Start)
                    return false;
            foreach (Partition old in partitions)
                if (!next.Contains(old))
                {
                    PreserveRemovedPartition(old);
                    old.Dispose();
                }
            partitions.Clear();
            partitions.AddRange(next);

            // Sectors written before APA committed its headers now have an owner.
            byte[] buffer = new byte[512];
            var moved = new List<uint>();
            foreach (uint key in table.Keys.ToArray())
            {
                Partition? owner = FindPartition(key);
                if (owner == null || IsHeader(owner, key)) continue;
                table.Read(key, buffer);
                owner.Shadow.Write(key, buffer);
                moved.Add(key);
                owner.Dirty = owner.LayoutDirty = true;
            }
            foreach (Partition part in partitions) part.Shadow.Flush();
            foreach (uint key in moved) table.Remove(key);
            tableDirty = false;
            return true;
        }

        private void MovePartition(Partition part, string destination)
        {
            part.Shadow.Dispose();
            try
            {
                Directory.Move(part.Path, destination);
                part.Path = destination;
            }
            finally
            {
                part.Shadow = new HddShadow(System.IO.Path.Combine(part.Path, ".fs"), TotalSectors);
                Reindex(part);
            }
        }

        private void PreserveRemovedPartition(Partition part)
        {
            // Removing an APA entry does not erase the underlying sectors. Keep
            // the former allocation readable until it is reused by a new owner.
            byte[] data = new byte[512];
            foreach (uint key in part.Shadow.Keys)
            {
                if (key >= TotalSectors || table.Read(key, data)) continue;
                part.Shadow.Read(key, data);
                table.Write(key, data);
            }
            foreach (Extent extent in part.Extents)
                for (uint i = 0; i < extent.Count && extent.Offset + (long)i * 512 < extent.Size; i++)
                {
                    uint key = extent.Sector + i;
                    if (table.Read(key, data)) continue;
                    data.AsSpan().Clear();
                    part.Shadow.Read(key | 0x40000000u, data);
                    ReadFile(part, extent, key, data);
                    table.Write(key, data);
                }
            CloseReaders();
            table.Flush();
        }

        private bool BuildCatalog(Partition part, out List<FileEntry> files)
        {
            files = new();
            byte[] super = new byte[512];
            Read(part.Start + 8192, super);
            uint zoneSize = U32(super, 16);
            if (U32(super, 0) != 0x50465300 || U32(super, 4) > 3 || zoneSize < 2048 ||
                zoneSize > 131072 || (zoneSize & (zoneSize - 1)) != 0 || U32(super, 20) >= part.Parts.Count)
                return false;
            uint sectorsPerZone = zoneSize / 512;
            var pending = new Stack<(uint Zone, ushort Sub, string Name, int Depth)>();
            pending.Push((U32(super, 32), U16(super, 36), "", 0));
            var seen = new HashSet<uint>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var metadata = new List<(uint Sector, uint Count)> { (part.Start, 8194) };
            while (pending.Count != 0)
            {
                var item = pending.Pop();
                if (item.Depth > 128 || !BlockAddress(part, item.Zone, item.Sub, 1, sectorsPerZone, out uint inode) ||
                    !seen.Add(inode)) return false;
                metadata.Add((inode, sectorsPerZone));
                byte[] node = new byte[1024];
                Read(inode, node.AsSpan(0, 512));
                Read(inode + 1, node.AsSpan(512));
                if (U32(node, 4) != 0x53454744 || !Checksum(node)) return false;
                ulong size = BinaryPrimitives.ReadUInt64LittleEndian(node.AsSpan(984));
                if (size > (ulong)TotalSectors * 512) return false;
                var file = new FileEntry { Name = item.Name, Inode = inode, Size = (long)size,
                    Directory = (U16(node, 952) & 0xF000) == 0x1000 };
                if (item.Name.Length == 0 && !file.Directory) return false;
                uint left = U32(node, 996);
                if (left == 0 || left > TotalSectors / sectorsPerZone) return false;
                long offset = 0;
                var segments = new HashSet<uint> { inode };
                while (left != 0)
                {
                    int used = (int)Math.Min(left, 114u);
                    for (int i = 1; i < used; i++)
                    {
                        int at = 40 + i * 8;
                        uint count = U16(node, at + 6);
                        if (count == 0 || !BlockAddress(part, U32(node, at), U16(node, at + 4), count,
                            sectorsPerZone, out uint dataSector)) return false;
                        file.Extents.Add(new Extent { Sector = dataSector, Count = count * sectorsPerZone,
                            Offset = offset, Name = file.Name, Size = file.Size });
                        offset += (long)count * zoneSize;
                    }
                    left -= (uint)used;
                    if (left == 0) break;
                    if (!BlockAddress(part, U32(node, 16), U16(node, 20), 1, sectorsPerZone, out uint next) ||
                        !segments.Add(next)) return false;
                    metadata.Add((next, sectorsPerZone));
                    Read(next, node.AsSpan(0, 512));
                    Read(next + 1, node.AsSpan(512));
                    if (U32(node, 4) != 0x53454749 || !Checksum(node)) return false;
                }
                if (offset < file.Size) return false;
                if (item.Name.Length != 0)
                {
                    if (!names.Add(item.Name)) return false;
                    files.Add(file);
                }
                if (!file.Directory) continue;
                foreach (Extent extent in file.Extents) metadata.Add((extent.Sector, extent.Count));
                byte[] directory = new byte[512];
                foreach (Extent extent in file.Extents)
                    for (uint s = 0; s < extent.Count && extent.Offset + (long)s * 512 < file.Size; s++)
                    {
                        Read(extent.Sector + s, directory);
                        for (int at = 0; at < 512;)
                        {
                            uint child = U32(directory, at);
                            int len = directory[at + 5], allocated = U16(directory, at + 6) & 0xFFF;
                            if (allocated < 8 || (allocated & 3) != 0 || at + allocated > 512 || len + 8 > allocated)
                                return false;
                            if (child != 0 && len != 0)
                            {
                                string name = Encoding.UTF8.GetString(directory, at + 8, len);
                                if (name != "." && name != "..")
                                    pending.Push((child, directory[at + 4], System.IO.Path.Combine(item.Name, HostName(name)), item.Depth + 1));
                            }
                            at += allocated;
                        }
                    }
            }
            var extents = files.Where(f => !f.Directory).SelectMany(f => f.Extents).OrderBy(e => e.Sector).ToArray();
            for (int i = 1; i < extents.Length; i++)
                if ((ulong)extents[i - 1].Sector + extents[i - 1].Count > extents[i].Sector) return false;
            foreach (Extent extent in extents)
                foreach (var block in metadata)
                    if ((ulong)extent.Sector < (ulong)block.Sector + block.Count &&
                        (ulong)block.Sector < (ulong)extent.Sector + extent.Count) return false;
            return true;
        }

        private bool ExportFiles(Partition part)
        {
            List<FileEntry> next = part.Files;
            if (part.LayoutDirty && !BuildCatalog(part, out next)) return false;
            foreach (FileEntry entry in next)
                if (!SafePath(part.Path, System.IO.Path.Combine(part.Path, entry.Name))) return false;

            // Preserve data of renamed/reallocated files before changing host names.
            // Only previously mapped sectors need staging; ordinary payload writes
            // already live in the shadow until this commit finishes.
            byte[] sector = new byte[512];
            foreach (FileEntry old in part.Files.Where(f => !f.Directory))
            {
                FileEntry? replacement = next.Find(f => f.Inode == old.Inode && f.Name == old.Name);
                if (replacement != null && old.Size == replacement.Size && SameExtents(old, replacement)) continue;
                foreach (Extent extent in old.Extents)
                    for (uint i = 0; i < extent.Count && extent.Offset + (long)i * 512 < old.Size; i++)
                    {
                        if (part.Shadow.Read(extent.Sector + i, sector)) continue;
                        Read(extent.Sector + i, sector);
                        part.Shadow.Write(extent.Sector + i, sector);
                    }
            }
            CloseReaders();
            part.Shadow.Flush();
            foreach (FileEntry old in part.Files)
            {
                FileEntry? changed = next.Find(f => f.Name == old.Name && f.Directory != old.Directory);
                if (changed == null) continue;
                string path = System.IO.Path.Combine(part.Path, old.Name);
                if (!SafePath(part.Path, path)) return false;
                if (!old.Directory) File.Delete(path);
                else if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
                else return false;
            }
            var payloads = next.Where(f => !f.Directory).SelectMany(f => f.Extents).OrderBy(e => e.Sector).ToList();
            var writes = new Dictionary<string, List<(uint Sector, Extent Extent)>>(StringComparer.Ordinal);
            foreach (uint key in part.Shadow.Keys)
            {
                if (key >= TotalSectors) continue;
                Extent? extent = FindExtent(payloads, key);
                if (extent == null || extent.Offset + (long)(key - extent.Sector) * 512 >= extent.Size) continue;
                if (!writes.TryGetValue(extent.Name, out var list)) writes[extent.Name] = list = new();
                list.Add((key, extent));
            }
            foreach (FileEntry directory in next.Where(f => f.Directory).OrderBy(f => f.Name.Length))
                Directory.CreateDirectory(System.IO.Path.Combine(part.Path, directory.Name));
            foreach (FileEntry file in next.Where(f => !f.Directory))
            {
                string path = System.IO.Path.Combine(part.Path, file.Name);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                bool hasWrites = writes.TryGetValue(file.Name, out var list);
                if (!hasWrites && File.Exists(path) && new FileInfo(path).Length == file.Size) continue;
                using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                if (hasWrites)
                    foreach (var write in list!.OrderBy(w => w.Sector))
                    {
                        part.Shadow.Read(write.Sector, sector);
                        long offset = write.Extent.Offset + (long)(write.Sector - write.Extent.Sector) * 512;
                        stream.Position = offset;
                        stream.Write(sector, 0, (int)Math.Min(512, file.Size - offset));
                    }
                stream.SetLength(file.Size);
                stream.Flush(true);
            }
            // The persistent map is in .fs, alongside raw PFS metadata. Commit it
            // before releasing staged sectors so reopen never depends on RAM state.
            SaveCatalog(part, next);
            part.Shadow.Flush();
            foreach (var list in writes.Values)
                foreach (var write in list)
                {
                    if (write.Extent.Offset + (long)(write.Sector - write.Extent.Sector + 1) * 512 > write.Extent.Size)
                    {
                        part.Shadow.Read(write.Sector, sector);
                        part.Shadow.Write(write.Sector | 0x40000000u, sector);
                    }
                    else part.Shadow.Remove(write.Sector | 0x40000000u);
                    part.Shadow.Remove(write.Sector);
                }
            foreach (FileEntry old in part.Files.OrderByDescending(f => f.Name.Length))
            {
                if (next.Exists(f => f.Name.Equals(old.Name, StringComparison.OrdinalIgnoreCase))) continue;
                string path = System.IO.Path.Combine(part.Path, old.Name);
                if (!SafePath(part.Path, path)) continue;
                if (!old.Directory) File.Delete(path);
                else if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
            }
            part.Files = next;
            Reindex(part);
            part.Dirty = part.LayoutDirty = false;
            // Folders the guest created (and the export just wrote) are watched from now on.
            IndexDirectories(part);
            return true;
        }

        private static bool SameExtents(FileEntry a, FileEntry b) => a.Extents.Count == b.Extents.Count &&
            a.Extents.Zip(b.Extents).All(pair => pair.First.Sector == pair.Second.Sector &&
                pair.First.Count == pair.Second.Count && pair.First.Offset == pair.Second.Offset);

        private static void Reindex(Partition part)
        {
            part.Extents = part.Files.Where(f => !f.Directory).SelectMany(f => f.Extents).OrderBy(e => e.Sector).ToList();
            foreach (Extent extent in part.Extents) extent.HostPath = System.IO.Path.Combine(part.Path, extent.Name);
        }

        private static Extent? FindExtent(List<Extent> extents, uint sector)
        {
            int lo = 0, hi = extents.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                Extent e = extents[mid];
                if (sector < e.Sector) hi = mid - 1;
                else if ((ulong)sector >= (ulong)e.Sector + e.Count) lo = mid + 1;
                else return e;
            }
            return null;
        }

        private void ReadFile(Partition part, Extent extent, uint sector, Span<byte> data)
        {
            long offset = extent.Offset + (long)(sector - extent.Sector) * 512;
            if (offset >= extent.Size) return;
            string path = extent.HostPath;
            if (!readers.TryGetValue(path, out FileStream? stream))
            {
                if (!SafePath(part.Path, path) || !File.Exists(path)) return;
                if (readers.Count >= 32) CloseReaders();
                // Delete sharing: the user can replace or remove the host file at any time.
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                readers.Add(path, stream);
            }
            stream.Position = offset;
            int limit = (int)Math.Min(data.Length, extent.Size - offset), read = 0;
            while (read < limit)
            {
                int count = stream.Read(data.Slice(read, limit - read));
                if (count == 0) break;
                read += count;
            }
        }

        private static bool BlockAddress(Partition part, uint zone, ushort sub, uint count, uint scale, out uint sector)
        {
            sector = 0;
            if (sub >= part.Parts.Count || (ulong)(zone + (ulong)count) * scale > part.Parts[sub].Length) return false;
            sector = part.Parts[sub].Start + zone * scale;
            return zone != 0;
        }

        private const uint CatalogLengthKey = 0xFFFFFFFE;
        private const uint CatalogStartKey = 0x80000000;
        private static bool LoadCatalog(Partition part)
        {
            byte[] buffer = new byte[512];
            if (!part.Shadow.Read(CatalogLengthKey, buffer)) return true;
            uint length = U32(buffer, 0);
            if (length > 64 * 1024 * 1024) return false;
            byte[] json = new byte[length];
            for (int offset = 0; offset < json.Length; offset += 512)
            {
                if (!part.Shadow.Read(CatalogStartKey + (uint)(offset / 512), buffer)) return false;
                buffer.AsSpan(0, Math.Min(512, json.Length - offset)).CopyTo(json.AsSpan(offset));
            }
            try { part.Files = JsonSerializer.Deserialize<List<FileEntry>>(json) ?? new(); }
            catch (JsonException) { return false; }
            return part.Files.All(f => SafePath(part.Path, System.IO.Path.Combine(part.Path, f.Name)) &&
                f.Extents.All(e => e.Name == f.Name && e.Offset >= 0 && e.Size == f.Size));
        }

        private static void SaveCatalog(Partition part, List<FileEntry> files)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(files);
            Span<byte> buffer = stackalloc byte[512];
            for (int offset = 0; offset < json.Length; offset += 512)
            {
                buffer.Clear();
                json.AsSpan(offset, Math.Min(512, json.Length - offset)).CopyTo(buffer);
                part.Shadow.Write(CatalogStartKey + (uint)(offset / 512), buffer);
            }
            buffer.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)json.Length);
            part.Shadow.Write(CatalogLengthKey, buffer);
        }

        private static bool SafePath(string root, string path)
        {
            string full = System.IO.Path.GetFullPath(path);
            string prefix = root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            for (string? current = full; current != null && current.Length >= root.Length; current = System.IO.Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        private static string HostName(string name)
        {
            string stem = name.Split('.')[0];
            bool reserved = name.Length == 0 || name == "." || name == ".." || name.Equals(".fs", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".part", StringComparison.OrdinalIgnoreCase) || name.EndsWith('.') || name.EndsWith(' ') ||
                stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] >= '0' && stem[3] <= '9');
            if (reserved) return "%" + Convert.ToHexString(Encoding.UTF8.GetBytes(name));
            var result = new StringBuilder();
            foreach (char c in name)
            {
                if (c < 32 || "<>:\"/\\|?*%".Contains(c)) result.Append('%').Append(((int)c).ToString("X4"));
                else result.Append(c);
            }
            return result.ToString();
        }

        private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
        private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
        private static bool Checksum(byte[] bytes)
        {
            uint sum = 0;
            for (int i = 4; i < bytes.Length; i += 4) sum = unchecked(sum + U32(bytes, i));
            return sum == U32(bytes, 0);
        }

        public void Dispose()
        {
            CloseReaders();
            foreach (Partition part in partitions) part.Dispose();
            table.Dispose();
        }

        // Open-handle-close: every host file this drive touched during one operation (an
        // ATA command, attach, flush, export) is closed when that operation ends -- the
        // payload files it read and its own .part/.fs tables alike.
        public void ReleaseHostFiles()
        {
            if (readers.Count != 0)
                CloseReaders();
            table.Release();
            foreach (Partition part in partitions)
                part.Shadow.Release();
        }

        private void CloseReaders()
        {
            foreach (FileStream stream in readers.Values) stream.Dispose();
            readers.Clear();
        }
    }
}
