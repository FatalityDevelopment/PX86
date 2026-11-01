using PX86;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal delegate void HddSectorSink(uint sector, ReadOnlySpan<byte> data);

    // Directory mode, host -> guest. At attach every formatted PFS partition is brought up
    // to date with its host folder, the way the memory card's directory mode builds the
    // card from its folder: files and folders added on the host get real PFS inodes and
    // directory entries, files deleted on the host lose theirs, and a file whose size
    // changed on the host is re-allocated. File payload is never copied: the new data
    // zones are mapped onto the host files through the catalog, exactly like files the
    // guest wrote and the drive exported.
    //
    // On-disk format per PS2SDK libpfs (super.c, bitmap.c, dir.c, inode.c, journal.c):
    //  - superblock at sector 8192 of the main partition (magic "PFS\0", zone_size @16,
    //    num_subs @20, log blockinfo @24, root blockinfo @32);
    //  - zone allocation bitmap, 1 bit per zone (1 = allocated), in 1 KB chunks of 8192
    //    zones, at block (zone/1024 blocks) + chunk of each sub, +4096 blocks in the main;
    //  - inode = first 1 KB of its zone, "SEGD", checksum = sum of words 1..255,
    //    data[0] = the inode's own zone, data[1..] = payload segments;
    //  - directory = 512-byte sectors of dentries {inode zone u32, sub u8, nameLen u8,
    //    allocLen u16 | type, name}, allocLen covering each sector exactly.
    internal sealed partial class DirectoryHardDrive
    {
        private const uint PfsSuperSector = 8192;
        private const uint PfsSuperMagic = 0x50465300;
        private const uint PfsSegdMagic = 0x53454744;
        private const uint PfsJournalMagic = 0x5046534C;
        private const ushort PfsModeDir = 0x11FF;
        private const ushort PfsModeFile = 0x21FF;
        private const ushort PfsAttrDir = 0x00A0;
        private const ushort PfsAttrFile = 0x0080;
        private const ushort PfsTypeDir = 0x1000;
        private const ushort PfsTypeFile = 0x2000;
        private const ushort PfsOwner = 0xFFFF;
        private const int PfsMaxData = 114;
        private const uint PfsBitsPerChunk = 8192;

        // On request: every sector of every PFS directory (its inode and its entries)
        // maps to the host folder it mirrors. When the guest reads one of them -- an ls,
        // a cd, a path lookup -- and that folder changed on the host since the last sync,
        // the partition is re-synced first and the updated sector is what gets served.
        private readonly Dictionary<uint, (Partition Part, string Folder)> directorySectors = new();
        private readonly Dictionary<string, long> folderStamps = new(StringComparer.OrdinalIgnoreCase);
        private bool resyncing;

        // Every sector this drive holds, as the guest would read it: the drive table, each
        // partition's shadow, and file payload served from the host files. Used to save the
        // drive as an image or as another folder drive. Reads here never trigger a resync.
        public void ExportSectors(HddSectorSink sink)
        {
            bool wasResyncing = resyncing;
            resyncing = true;
            byte[] buffer = new byte[512];
            foreach (uint key in table.Keys.Where(k => k < TotalSectors).OrderBy(k => k).ToArray())
            {
                Read(key, buffer);
                sink(key, buffer);
            }
            foreach (Partition part in partitions)
            {
                foreach (Extent extent in part.Extents)
                    for (uint i = 0; i < extent.Count && extent.Offset + (long)i * 512 < extent.Size; i++)
                    {
                        Read(extent.Sector + i, buffer);
                        sink(extent.Sector + i, buffer);
                    }
                foreach (uint key in part.Shadow.Keys.Where(k => k < TotalSectors).OrderBy(k => k).ToArray())
                {
                    Read(key, buffer);
                    sink(key, buffer);
                }
            }
            ReleaseHostFiles();
            resyncing = wasResyncing;
        }

        private void ResyncOnDirectoryRead(uint sector)
        {
            if (resyncing || !directorySectors.TryGetValue(sector, out var dir))
                return;
            long stamp = Directory.Exists(dir.Folder) ? Directory.GetLastWriteTimeUtc(dir.Folder).Ticks : 0;
            if (folderStamps.TryGetValue(dir.Folder, out long seen) && seen == stamp)
                return;
            resyncing = true;
            ImportHostChanges(dir.Part);
            IndexDirectories(dir.Part);
            resyncing = false;
        }

        // Rebuilds the directory-sector map of one partition and stamps its folders.
        private void IndexDirectories(Partition part)
        {
            bool wasResyncing = resyncing;
            resyncing = true;
            foreach (uint key in directorySectors.Where(d => d.Value.Part == part).Select(d => d.Key).ToList())
                directorySectors.Remove(key);

            if (part.Type == 0x100 && OpenPfsVolume(part, out PfsVolume vol))
            {
                byte[] super = new byte[512];
                Read(part.Start + PfsSuperSector, super);
                uint rootZone = U32(super, 32);
                int rootSub = U16(super, 36);
                if (rootZone != 0 && rootSub < vol.Zones.Length)
                    IndexDirectory(vol, PfsZoneSector(vol, rootSub, rootZone), part.Path);
                foreach (FileEntry entry in part.Files.Where(f => f.Directory))
                    IndexDirectory(vol, entry.Inode, System.IO.Path.Combine(part.Path, entry.Name));
            }
            resyncing = wasResyncing;
        }

        private void IndexDirectory(PfsVolume vol, uint inodeSector, string folder)
        {
            if (!PfsLocate(vol, inodeSector, out int sub, out uint zone))
                return;
            byte[] inode = PfsReadInode(vol, sub, zone);
            if (BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(4)) != PfsSegdMagic)
                return;
            directorySectors[inodeSector] = (vol.Part, folder);
            directorySectors[inodeSector + 1] = (vol.Part, folder);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(inode.AsSpan(984));
            for (uint offset = 0; offset < size; offset += 512)
                if (PfsDirSector(vol, inode, offset, out uint sector))
                    directorySectors[sector] = (vol.Part, folder);
            folderStamps[folder] = Directory.Exists(folder) ? Directory.GetLastWriteTimeUtc(folder).Ticks : 0;
        }

        private sealed class PfsVolume
        {
            public Partition Part = null!;
            public uint ZoneSize;
            public uint SectorsPerZone;
            public uint BlocksPerZone;
            public uint[] Zones = null!;
            public byte[][] Bitmap = null!;
            public bool[][] ChunkDirty = null!;
        }

        private void ImportHostChanges(Partition part)
        {
            if (!BuildCatalog(part, out List<FileEntry> guest))
                return; // not a formatted PFS (yet): nothing for the guest to see
            if (!OpenPfsVolume(part, out PfsVolume vol))
                return;

            var guestByName = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (FileEntry entry in guest)
                guestByName[entry.Name] = entry;
            var savedByName = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (FileEntry entry in part.Files)
                savedByName[entry.Name] = entry;

            // Host view of the partition (its own .fs table excluded).
            var hostDirs = new List<string>();
            var hostFiles = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in Directory.EnumerateDirectories(part.Path, "*", SearchOption.AllDirectories))
                hostDirs.Add(System.IO.Path.GetRelativePath(part.Path, dir));
            foreach (string file in Directory.EnumerateFiles(part.Path, "*", SearchOption.AllDirectories))
            {
                string rel = System.IO.Path.GetRelativePath(part.Path, file);
                if (rel.Equals(".fs", StringComparison.OrdinalIgnoreCase))
                    continue;
                hostFiles[rel] = new FileInfo(file);
            }
            var hostDirSet = new HashSet<string>(hostDirs, StringComparer.OrdinalIgnoreCase);

            int added = 0, addedDirs = 0, removed = 0, changed = 0, skipped = 0;
            var dropFromSaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Deleted on the host: only entries the drive exported before (in the saved
            // catalog) and that are now gone. Guest data that never reached the folder is
            // never treated as a deletion.
            foreach (FileEntry entry in guest.Where(e => !e.Directory).OrderByDescending(e => e.Name.Length))
            {
                if (hostFiles.ContainsKey(entry.Name) || !savedByName.ContainsKey(entry.Name))
                    continue;
                if (PfsRemoveEntry(vol, entry, guestByName)) { removed++; dropFromSaved.Add(entry.Name); }
                else skipped++;
            }
            foreach (FileEntry entry in guest.Where(e => e.Directory).OrderByDescending(e => e.Name.Length))
            {
                if (hostDirSet.Contains(entry.Name) || !savedByName.ContainsKey(entry.Name))
                    continue;
                if (PfsRemoveEntry(vol, entry, guestByName)) { removed++; dropFromSaved.Add(entry.Name); }
                else skipped++;
            }

            // Changed on the host: an exported file whose host size no longer matches,
            // while the guest copy is still the exported one. Re-allocated at its new size.
            foreach (var host in hostFiles)
            {
                if (!guestByName.TryGetValue(host.Key, out FileEntry? entry) || entry.Directory ||
                    !savedByName.TryGetValue(host.Key, out FileEntry? saved) || saved.Size != entry.Size ||
                    host.Value.Length == entry.Size)
                    continue;
                if (!PfsRemoveEntry(vol, entry, guestByName)) { skipped++; continue; }
                dropFromSaved.Add(entry.Name);
                guestByName.Remove(entry.Name);
                if (PfsAddFile(vol, host.Key, host.Value, guestByName)) changed++;
                else skipped++;
            }

            // Added on the host: folders first (parents before children), then files.
            foreach (string dir in hostDirs.OrderBy(d => d.Length))
            {
                if (guestByName.ContainsKey(dir))
                    continue;
                if (PfsAddDirectory(vol, dir, guestByName)) addedDirs++;
                else skipped++;
            }
            foreach (var host in hostFiles)
            {
                if (guestByName.ContainsKey(host.Key))
                    continue;
                if (PfsAddFile(vol, host.Key, host.Value, guestByName)) added++;
                else skipped++;
            }

            if (added + addedDirs + removed + changed == 0)
            {
                if (skipped != 0)
                    Console.Error.WriteLine($"[HDD] {System.IO.Path.GetFileName(part.Path)}: {skipped} host change(s) could not be applied.");
                return;
            }

            PfsWriteBitmap(vol);
            PfsResetJournal(vol);

            // Rebuild the catalog from the updated PFS. Removed/changed entries leave the
            // saved catalog first so their old zones are not staged from the host files.
            part.Files = part.Files.Where(f => !dropFromSaved.Contains(f.Name)).ToList();
            Reindex(part);
            part.Dirty = part.LayoutDirty = true;
            if (!ExportFiles(part))
                Console.Error.WriteLine($"[HDD] {System.IO.Path.GetFileName(part.Path)}: catalog rebuild after the host import failed.");
            part.Shadow.Flush();

            ConsoleOutput.PrintLine(ConsoleColor.White,
                $"HDD partition \"{System.IO.Path.GetFileName(part.Path)}\" updated from host: " +
                $"{added} file(s) and {addedDirs} folder(s) added, {changed} changed, {removed} removed" +
                (skipped != 0 ? $", {skipped} could not be applied" : "") + ".");
        }

        private bool OpenPfsVolume(Partition part, out PfsVolume vol)
        {
            vol = new PfsVolume { Part = part };
            byte[] super = new byte[512];
            Read(part.Start + PfsSuperSector, super);
            uint zoneSize = U32(super, 16);
            if (U32(super, 0) != PfsSuperMagic || zoneSize < 2048 || zoneSize > 131072 ||
                (zoneSize & (zoneSize - 1)) != 0 || U32(super, 20) >= part.Parts.Count)
                return false;
            vol.ZoneSize = zoneSize;
            vol.SectorsPerZone = zoneSize / 512;
            vol.BlocksPerZone = zoneSize / 1024;

            int subs = (int)U32(super, 20) + 1;
            vol.Zones = new uint[subs];
            vol.Bitmap = new byte[subs][];
            vol.ChunkDirty = new bool[subs][];
            byte[] chunk = new byte[1024];
            for (int sub = 0; sub < subs; sub++)
            {
                uint zones = part.Parts[sub].Length / vol.SectorsPerZone;
                uint chunks = (zones + PfsBitsPerChunk - 1) / PfsBitsPerChunk;
                vol.Zones[sub] = zones;
                vol.Bitmap[sub] = new byte[chunks * 1024];
                vol.ChunkDirty[sub] = new bool[chunks];
                for (uint c = 0; c < chunks; c++)
                {
                    uint sector = PfsBitmapSector(vol, sub, c);
                    Read(sector, chunk.AsSpan(0, 512));
                    Read(sector + 1, chunk.AsSpan(512));
                    chunk.CopyTo(vol.Bitmap[sub], (int)(c * 1024));
                }
            }
            return true;
        }

        private static uint PfsBitmapSector(PfsVolume vol, int sub, uint chunk)
        {
            // libpfs bitmap.c: block (1 << inode_scale) + chunk, +0x2000 >> 1 in the main.
            uint block = vol.BlocksPerZone + chunk + (sub == 0 ? 4096u : 0u);
            return vol.Part.Parts[sub].Start + block * 2;
        }

        private static uint PfsZoneSector(PfsVolume vol, int sub, uint zone) =>
            vol.Part.Parts[sub].Start + zone * vol.SectorsPerZone;

        private static bool PfsZoneUsed(PfsVolume vol, int sub, uint zone) =>
            zone == 0 || zone >= vol.Zones[sub] || (vol.Bitmap[sub][zone >> 3] & (1 << (int)(zone & 7))) != 0;

        private static void PfsMarkZones(PfsVolume vol, int sub, uint zone, uint count, bool used)
        {
            for (uint z = zone; z < zone + count; z++)
            {
                if (used) vol.Bitmap[sub][z >> 3] |= (byte)(1 << (int)(z & 7));
                else vol.Bitmap[sub][z >> 3] &= (byte)~(1 << (int)(z & 7));
                vol.ChunkDirty[sub][z / PfsBitsPerChunk] = true;
            }
        }

        // First run of exactly `count` free zones (main partition first); with
        // allowShorter, the longest run found when no full run exists.
        private static bool PfsAllocRun(PfsVolume vol, uint count, bool allowShorter, out int runSub, out uint runZone, out uint runCount)
        {
            runSub = 0; runZone = 0; runCount = 0;
            for (int sub = 0; sub < vol.Zones.Length; sub++)
            {
                uint start = 0, length = 0;
                for (uint z = 1; z < vol.Zones[sub]; z++)
                {
                    if (PfsZoneUsed(vol, sub, z)) { length = 0; continue; }
                    if (length == 0) start = z;
                    length++;
                    if (length > runCount) { runSub = sub; runZone = start; runCount = length; }
                    if (length == count)
                    {
                        PfsMarkZones(vol, sub, start, count, true);
                        runSub = sub; runZone = start; runCount = count;
                        return true;
                    }
                }
            }
            if (!allowShorter || runCount == 0)
                return false;
            PfsMarkZones(vol, runSub, runZone, runCount, true);
            return true;
        }

        private void PfsWriteBitmap(PfsVolume vol)
        {
            for (int sub = 0; sub < vol.Bitmap.Length; sub++)
                for (uint c = 0; c < vol.ChunkDirty[sub].Length; c++)
                {
                    if (!vol.ChunkDirty[sub][c]) continue;
                    uint sector = PfsBitmapSector(vol, sub, c);
                    Write(sector, vol.Bitmap[sub].AsSpan((int)(c * 1024), 512));
                    Write(sector + 1, vol.Bitmap[sub].AsSpan((int)(c * 1024) + 512, 512));
                }
        }

        // An empty journal (magic, no entries) so mount never replays old logged copies
        // over the metadata written here (libpfs journal.c restore/reset).
        private void PfsResetJournal(PfsVolume vol)
        {
            byte[] super = new byte[512];
            Read(vol.Part.Start + PfsSuperSector, super);
            uint logZone = U32(super, 24);
            ushort logSub = U16(super, 28);
            if (logZone == 0 || logSub >= vol.Zones.Length)
                return;
            byte[] journal = new byte[512];
            BinaryPrimitives.WriteUInt32LittleEndian(journal, PfsJournalMagic);
            uint sector = PfsZoneSector(vol, logSub, logZone);
            Write(sector, journal);
            Write(sector + 1, new byte[512]);
        }

        private byte[] PfsReadInode(PfsVolume vol, int sub, uint zone)
        {
            byte[] inode = new byte[1024];
            uint sector = PfsZoneSector(vol, sub, zone);
            Read(sector, inode.AsSpan(0, 512));
            Read(sector + 1, inode.AsSpan(512));
            return inode;
        }

        private void PfsWriteInode(PfsVolume vol, int sub, uint zone, byte[] inode)
        {
            uint sum = 0;
            for (int i = 4; i < 1024; i += 4)
                sum += BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(i));
            BinaryPrimitives.WriteUInt32LittleEndian(inode, sum);
            uint sector = PfsZoneSector(vol, sub, zone);
            Write(sector, inode.AsSpan(0, 512));
            Write(sector + 1, inode.AsSpan(512));
        }

        private static void PfsSetTimes(byte[] inode, DateTime time)
        {
            for (int at = 960; at <= 976; at += 8)
            {
                inode[at] = 0;
                inode[at + 1] = (byte)time.Second;
                inode[at + 2] = (byte)time.Minute;
                inode[at + 3] = (byte)time.Hour;
                inode[at + 4] = (byte)time.Day;
                inode[at + 5] = (byte)time.Month;
                BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(at + 6), (ushort)time.Year);
            }
        }

        private static void PfsSetBlockInfo(byte[] inode, int at, uint zone, int sub, uint count)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(at), zone);
            BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(at + 4), (ushort)sub);
            BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(at + 6), (ushort)count);
        }

        // libpfs pfsInodeFill: SEGD, its own zone as inode_block/last_segment/data[0].
        private static byte[] PfsNewInode(uint zone, int sub, ushort mode, ushort attr, DateTime time)
        {
            byte[] inode = new byte[1024];
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(4), PfsSegdMagic);
            PfsSetBlockInfo(inode, 8, zone, sub, 1);   // inode_block
            PfsSetBlockInfo(inode, 24, zone, sub, 1);  // last_segment
            PfsSetBlockInfo(inode, 40, zone, sub, 1);  // data[0]
            BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(952), mode);
            BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(954), attr);
            BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(956), PfsOwner);
            BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(958), PfsOwner);
            PfsSetTimes(inode, time);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(996), 1);          // number_data
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(992), 1);           // number_blocks
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(1000), 1);          // number_segdesg
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(1004), (uint)sub); // subpart
            return inode;
        }

        private bool PfsLocate(PfsVolume vol, uint sector, out int sub, out uint zone)
        {
            for (sub = 0; sub < vol.Zones.Length; sub++)
            {
                var region = vol.Part.Parts[sub];
                if (sector >= region.Start && sector < region.Start + region.Length)
                {
                    zone = (sector - region.Start) / vol.SectorsPerZone;
                    return true;
                }
            }
            sub = 0; zone = 0;
            return false;
        }

        // Inode of the directory holding `name` (the root for a top-level name).
        private bool PfsParent(PfsVolume vol, string name, Dictionary<string, FileEntry> guest, out int sub, out uint zone)
        {
            string? parent = System.IO.Path.GetDirectoryName(name);
            if (string.IsNullOrEmpty(parent))
            {
                byte[] super = new byte[512];
                Read(vol.Part.Start + PfsSuperSector, super);
                zone = U32(super, 32);
                sub = U16(super, 36);
                return zone != 0 && sub < vol.Zones.Length;
            }
            if (guest.TryGetValue(parent, out FileEntry? dir) && dir.Directory)
                return PfsLocate(vol, dir.Inode, out sub, out zone);
            sub = 0; zone = 0;
            return false;
        }

        // Byte offset in a directory -> the sector holding it.
        private static bool PfsDirSector(PfsVolume vol, byte[] dirInode, uint offset, out uint sector)
        {
            uint dataCount = BinaryPrimitives.ReadUInt32LittleEndian(dirInode.AsSpan(996));
            long at = offset;
            for (int i = 1; i < dataCount && i < PfsMaxData; i++)
            {
                int bi = 40 + i * 8;
                uint zone = BinaryPrimitives.ReadUInt32LittleEndian(dirInode.AsSpan(bi));
                int sub = BinaryPrimitives.ReadUInt16LittleEndian(dirInode.AsSpan(bi + 4));
                uint count = BinaryPrimitives.ReadUInt16LittleEndian(dirInode.AsSpan(bi + 6));
                long bytes = (long)count * vol.ZoneSize;
                if (at < bytes)
                {
                    sector = PfsZoneSector(vol, sub, zone) + (uint)(at / 512);
                    return sub < vol.Zones.Length;
                }
                at -= bytes;
            }
            sector = 0;
            return false;
        }

        // libpfs pfsDirAddEntry: reuse an empty dentry or split the slack of a used one;
        // otherwise append a whole 512-byte sector, growing the directory by a zone.
        private bool PfsDirAdd(PfsVolume vol, int dirSub, uint dirZone, string name, int childSub, uint childZone, ushort type)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            if (nameBytes.Length == 0 || nameBytes.Length > 255)
                return false;
            int need = (nameBytes.Length + 8 + 3) & ~3;
            byte[] dir = PfsReadInode(vol, dirSub, dirZone);
            if (BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(4)) != PfsSegdMagic ||
                BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(1000)) != 1)
                return false; // indirect segment descriptors: not handled here
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(dir.AsSpan(984));

            byte[] sectorData = new byte[512];
            for (uint offset = 0; offset < size; offset += 512)
            {
                if (!PfsDirSector(vol, dir, offset, out uint sector))
                    return false;
                Read(sector, sectorData);
                for (int at = 0; at < 512;)
                {
                    int aLen = BinaryPrimitives.ReadUInt16LittleEndian(sectorData.AsSpan(at + 6)) & 0xFFF;
                    if (aLen < 8 || (aLen & 3) != 0 || at + aLen > 512)
                        return false;
                    uint inodeNum = BinaryPrimitives.ReadUInt32LittleEndian(sectorData.AsSpan(at));
                    int pLen = sectorData[at + 5];
                    int used = pLen == 0 ? 0 : (pLen + 8 + 3) & 0x1FC;
                    int target = -1, targetLen = 0;
                    if (inodeNum == 0 && pLen == 0 && aLen >= need)
                    {
                        target = at; targetLen = aLen;
                    }
                    else if (pLen != 0 && aLen - used >= need)
                    {
                        ushort typeBits = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(sectorData.AsSpan(at + 6)) & 0xF000);
                        BinaryPrimitives.WriteUInt16LittleEndian(sectorData.AsSpan(at + 6), (ushort)(typeBits | used));
                        target = at + used; targetLen = aLen - used;
                    }
                    if (target >= 0)
                    {
                        PfsFillDentry(sectorData, target, nameBytes, childSub, childZone, targetLen, type);
                        Write(sector, sectorData);
                        PfsSetTimes(dir, DateTime.Now);
                        PfsWriteInode(vol, dirSub, dirZone, dir);
                        return true;
                    }
                    at += aLen;
                }
            }

            // Append a sector; grow the directory by one zone when its zones are full.
            uint dataCount = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(996));
            uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(992));
            ulong capacity = (ulong)(blocks - 1) * vol.ZoneSize;
            if (size + 512 > capacity)
            {
                int last = 40 + (int)(dataCount - 1) * 8;
                uint lastZone = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(last));
                int lastSub = BinaryPrimitives.ReadUInt16LittleEndian(dir.AsSpan(last + 4));
                uint lastCount = BinaryPrimitives.ReadUInt16LittleEndian(dir.AsSpan(last + 6));
                if (dataCount > 1 && lastCount < 0xFFFF && lastSub < vol.Zones.Length &&
                    !PfsZoneUsed(vol, lastSub, lastZone + lastCount))
                {
                    PfsMarkZones(vol, lastSub, lastZone + lastCount, 1, true);
                    BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(last + 6), (ushort)(lastCount + 1));
                }
                else
                {
                    if (dataCount >= PfsMaxData || !PfsAllocRun(vol, 1, false, out int newSub, out uint newZone, out _))
                        return false;
                    PfsSetBlockInfo(dir, 40 + (int)dataCount * 8, newZone, newSub, 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(dir.AsSpan(996), dataCount + 1);
                }
                BinaryPrimitives.WriteUInt32LittleEndian(dir.AsSpan(992), blocks + 1);
            }
            if (!PfsDirSector(vol, dir, (uint)size, out uint newSector))
                return false;
            Array.Clear(sectorData);
            PfsFillDentry(sectorData, 0, nameBytes, childSub, childZone, 512, type);
            Write(newSector, sectorData);
            BinaryPrimitives.WriteUInt64LittleEndian(dir.AsSpan(984), size + 512);
            PfsSetTimes(dir, DateTime.Now);
            PfsWriteInode(vol, dirSub, dirZone, dir);
            return true;
        }

        private static void PfsFillDentry(byte[] sector, int at, byte[] name, int sub, uint zone, int aLen, ushort type)
        {
            sector.AsSpan(at, aLen).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(at), zone);
            sector[at + 4] = (byte)sub;
            sector[at + 5] = (byte)name.Length;
            BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(at + 6), (ushort)(aLen | type));
            name.CopyTo(sector, at + 8);
        }

        // libpfs pfsDirRemoveEntry: fold into the previous dentry of the sector, or clear
        // the first one (shrinking the directory when it was the last sector).
        private bool PfsDirRemove(PfsVolume vol, int dirSub, uint dirZone, string name)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            byte[] dir = PfsReadInode(vol, dirSub, dirZone);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(dir.AsSpan(984));
            byte[] sectorData = new byte[512];
            for (uint offset = 0; offset < size; offset += 512)
            {
                if (!PfsDirSector(vol, dir, offset, out uint sector))
                    return false;
                Read(sector, sectorData);
                int previous = -1;
                for (int at = 0; at < 512;)
                {
                    ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(sectorData.AsSpan(at + 6));
                    int aLen = raw & 0xFFF;
                    if (aLen < 8 || at + aLen > 512)
                        return false;
                    int pLen = sectorData[at + 5];
                    if (pLen == nameBytes.Length && sectorData.AsSpan(at + 8, pLen).SequenceEqual(nameBytes))
                    {
                        if (previous >= 0)
                        {
                            ushort prevRaw = BinaryPrimitives.ReadUInt16LittleEndian(sectorData.AsSpan(previous + 6));
                            BinaryPrimitives.WriteUInt16LittleEndian(sectorData.AsSpan(previous + 6),
                                (ushort)((prevRaw & 0xF000) | ((prevRaw & 0xFFF) + aLen)));
                        }
                        else
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(sectorData.AsSpan(at), 0);
                            sectorData[at + 5] = 0;
                            if (offset + (uint)at + (uint)aLen >= size)
                                BinaryPrimitives.WriteUInt64LittleEndian(dir.AsSpan(984), size - (uint)aLen);
                        }
                        Write(sector, sectorData);
                        PfsSetTimes(dir, DateTime.Now);
                        PfsWriteInode(vol, dirSub, dirZone, dir);
                        return true;
                    }
                    previous = at;
                    at += aLen;
                }
            }
            return false;
        }

        private bool PfsRemoveEntry(PfsVolume vol, FileEntry entry, Dictionary<string, FileEntry> guest)
        {
            if (!PfsLocate(vol, entry.Inode, out int sub, out uint zone))
                return false;
            byte[] inode = PfsReadInode(vol, sub, zone);
            if (BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(4)) != PfsSegdMagic ||
                BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(1000)) != 1)
                return false; // indirect segment descriptors: not handled here
            if (!PfsParent(vol, entry.Name, guest, out int parentSub, out uint parentZone) ||
                !PfsDirRemove(vol, parentSub, parentZone, System.IO.Path.GetFileName(entry.Name)))
                return false;
            uint dataCount = BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(996));
            for (int i = 0; i < dataCount && i < PfsMaxData; i++)
            {
                int bi = 40 + i * 8;
                uint z = BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(bi));
                int s = BinaryPrimitives.ReadUInt16LittleEndian(inode.AsSpan(bi + 4));
                uint count = BinaryPrimitives.ReadUInt16LittleEndian(inode.AsSpan(bi + 6));
                if (s < vol.Zones.Length && z + count <= vol.Zones[s])
                    PfsMarkZones(vol, s, z, count, false);
            }
            guest.Remove(entry.Name);
            return true;
        }

        private bool PfsAddDirectory(PfsVolume vol, string name, Dictionary<string, FileEntry> guest)
        {
            string leaf = System.IO.Path.GetFileName(name);
            if (HostName(leaf) != leaf || !PfsParent(vol, name, guest, out int parentSub, out uint parentZone))
                return false;
            // Inode zone + one directory data zone (libpfs pfsInodeCreate for a directory).
            if (!PfsAllocRun(vol, 2, false, out int sub, out uint zone, out _))
            {
                if (!PfsAllocRun(vol, 1, false, out sub, out zone, out _))
                    return false;
                if (!PfsAllocRun(vol, 1, false, out int dataSub, out uint dataZone, out _))
                {
                    PfsMarkZones(vol, sub, zone, 1, false);
                    return false;
                }
                return PfsFinishDirectory(vol, name, leaf, sub, zone, dataSub, dataZone, parentSub, parentZone, guest);
            }
            return PfsFinishDirectory(vol, name, leaf, sub, zone, sub, zone + 1, parentSub, parentZone, guest);
        }

        private bool PfsFinishDirectory(PfsVolume vol, string name, string leaf, int sub, uint zone, int dataSub, uint dataZone,
            int parentSub, uint parentZone, Dictionary<string, FileEntry> guest)
        {
            DateTime time = Directory.GetLastWriteTime(System.IO.Path.Combine(vol.Part.Path, name));
            byte[] inode = PfsNewInode(zone, sub, PfsModeDir, PfsAttrDir, time);
            PfsSetBlockInfo(inode, 48, dataZone, dataSub, 1);                               // data[1]
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(996), 2);                // number_data
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(992), 2);                 // number_blocks
            BinaryPrimitives.WriteUInt64LittleEndian(inode.AsSpan(984), 512);               // size

            // libpfs pfsFillSelfAndParentDentries: "." (12 bytes) and ".." (rest of sector).
            byte[] first = new byte[512];
            PfsFillDentry(first, 0, Encoding.ASCII.GetBytes("."), sub, zone, 12, PfsTypeDir);
            PfsFillDentry(first, 12, Encoding.ASCII.GetBytes(".."), parentSub, parentZone, 500, PfsTypeDir);
            uint dataSector = PfsZoneSector(vol, dataSub, dataZone);
            Write(dataSector, first);
            Write(dataSector + 1, new byte[512]);
            PfsWriteInode(vol, sub, zone, inode);

            if (!PfsDirAdd(vol, parentSub, parentZone, leaf, sub, zone, PfsTypeDir))
            {
                PfsMarkZones(vol, sub, zone, 1, false);
                PfsMarkZones(vol, dataSub, dataZone, 1, false);
                return false;
            }
            guest[name] = new FileEntry { Name = name, Directory = true, Inode = PfsZoneSector(vol, sub, zone) };
            return true;
        }

        private bool PfsAddFile(PfsVolume vol, string name, FileInfo host, Dictionary<string, FileEntry> guest)
        {
            string leaf = System.IO.Path.GetFileName(name);
            if (HostName(leaf) != leaf || !PfsParent(vol, name, guest, out int parentSub, out uint parentZone))
                return false;
            long size = host.Length;
            uint dataZones = (uint)((size + vol.ZoneSize - 1) / vol.ZoneSize);

            // Inode and data together when one run fits, as separate data[] entries.
            var segments = new List<(int Sub, uint Zone, uint Count)>();
            int sub; uint zone;
            if (dataZones < 0xFFFF && PfsAllocRun(vol, dataZones + 1, false, out sub, out zone, out _))
            {
                if (dataZones != 0)
                    segments.Add((sub, zone + 1, dataZones));
            }
            else
            {
                if (!PfsAllocRun(vol, 1, false, out sub, out zone, out _))
                    return false;
                uint left = dataZones;
                while (left != 0)
                {
                    if (segments.Count == PfsMaxData - 1 ||
                        !PfsAllocRun(vol, Math.Min(left, 0xFFFFu), true, out int s, out uint z, out uint n))
                    {
                        PfsMarkZones(vol, sub, zone, 1, false);
                        foreach (var seg in segments) PfsMarkZones(vol, seg.Sub, seg.Zone, seg.Count, false);
                        return false;
                    }
                    n = Math.Min(n, Math.Min(left, 0xFFFFu));
                    segments.Add((s, z, n));
                    left -= n;
                }
            }

            byte[] inode = PfsNewInode(zone, sub, PfsModeFile, PfsAttrFile, host.LastWriteTime);
            for (int i = 0; i < segments.Count; i++)
                PfsSetBlockInfo(inode, 48 + i * 8, segments[i].Zone, segments[i].Sub, segments[i].Count);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(996), (uint)(1 + segments.Count)); // number_data
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(992), 1 + dataZones);              // number_blocks
            BinaryPrimitives.WriteUInt64LittleEndian(inode.AsSpan(984), (ulong)size);

            // The payload comes from the host file through the catalog extents; drop any
            // stale guest sectors the shadow still holds for these zones.
            foreach (var seg in segments)
            {
                uint first = PfsZoneSector(vol, seg.Sub, seg.Zone);
                for (uint s = 0; s < seg.Count * vol.SectorsPerZone; s++)
                {
                    vol.Part.Shadow.Remove(first + s);
                    vol.Part.Shadow.Remove((first + s) | 0x40000000u);
                }
            }
            PfsWriteInode(vol, sub, zone, inode);

            if (!PfsDirAdd(vol, parentSub, parentZone, leaf, sub, zone, PfsTypeFile))
            {
                PfsMarkZones(vol, sub, zone, 1, false);
                foreach (var seg in segments) PfsMarkZones(vol, seg.Sub, seg.Zone, seg.Count, false);
                return false;
            }
            guest[name] = new FileEntry { Name = name, Size = size, Inode = PfsZoneSector(vol, sub, zone) };
            return true;
        }
    }
}
