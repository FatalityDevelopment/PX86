using PX86;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    // Folder mode: a folder of the host as a FAT32 stick. The table is made when the stick is
    // plugged in, directories when they are first read, and files are read from the host. What the
    // console writes stays beside them, sector by sector, until the file system makes sense as a
    // whole again; then the folder is brought to the same state (FolderMedium_Store.cs).
    internal sealed partial class FolderMedium : StorageMedium
    {
        private uint PerCluster => volume.SectorsPerCluster; // up to 64: one mask of 64 bits
        private int ClusterSize => (int)PerCluster * SectorSize;

        private readonly record struct Run(uint Start, uint Count);

        // A file or folder as the console sees it, and the host's file behind it.
        private sealed class Node
        {
            internal Node? Parent;
            internal string Name = "", HostName = "";
            internal byte[] ShortName = [];
            internal bool Directory;
            internal byte Attributes;
            internal DateTime? Time;
            internal uint First, Size;
            internal List<Run> Runs = [];
            internal List<Node> Children = [];
            internal bool OnHost;
            internal long HostSize;
            internal DateTime HostTime;
            // While the folder is brought up to date.
            internal Node? Source;
            internal string? Staged;
            internal bool Claimed, Changed, Gone;
            internal List<uint>? Written;
        }

        // Consecutive clusters of one file, the first of them the Index-th of the file.
        private readonly record struct Extent(uint Start, uint Count, uint Index, Node Node);

        private readonly FatVolume volume;
        private readonly byte[] head;
        private readonly uint[] table;
        // Sectors of the second table that differ from the first.
        private readonly Dictionary<uint, byte[]> secondTable = [];
        private Node root;
        private Extent[] extents = [];
        // Directories that were read or written, cluster by cluster.
        private readonly Dictionary<uint, byte[]> directoryData = [];
        private uint nextCluster = FatVolume.RootCluster;
        private long used; // clusters
        private int leftOut;

        // size: what the stick says it holds, in bytes. More files than that make it larger.
        internal FolderMedium(string path, bool readOnly, long size) : base(path)
        {
            if (!Directory.Exists(Path)) throw new DirectoryNotFoundException("Folder not found: " + Path);
            ReadOnly = readOnly || !Writable();
            if (!ReadOnly) KeepRemains();
            long sectors = Math.Min(size / SectorSize, uint.MaxValue);
            List<Node> all = [];
            while (true)
            {
                volume = FatVolume.Fit(sectors);
                root = new Node { Directory = true, HostName = Path, OnHost = true, Name = "" };
                Scan(root, all);
                if (used <= volume.Clusters) break;
                // Larger, with a quarter free. Larger clusters may take more, so the files are laid out anew.
                if (sectors == uint.MaxValue) throw new IOException("More than a FAT32 stick holds: " + Path);
                long needed = used * PerCluster;
                do sectors = Math.Min(sectors * 2, uint.MaxValue); while (sectors < uint.MaxValue && sectors / 4 * 3 < needed);
                all.Clear();
                (nextCluster, used, leftOut) = (FatVolume.RootCluster, 0, 0);
            }
            if (sectors != size / SectorSize && size / SectorSize <= uint.MaxValue)
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[USB] The files need more room than the selected {size >> 20} MB: the stick is {sectors >> 11} MB.");
            table = new uint[volume.FatSectors * (SectorSize / 4)];
            table[0] = 0x0FFFFFF8;
            table[1] = FatVolume.EndOfChain;
            foreach (Node node in all)
                foreach (Run run in node.Runs)
                    for (uint i = 0; i < run.Count; i++)
                        table[run.Start + i] = i + 1 < run.Count ? run.Start + i + 1 : FatVolume.EndOfChain;
            head = volume.Head(volume.Clusters - (uint)used, nextCluster);
            Sectors = sectors;
            known = all;
            extents = Extents(all);
            UnwrittenStamp = Describe(all) + " " + Sectors;
            if (leftOut != 0)
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[USB] Not on the stick, as FAT32 has no room for them: {leftOut} (a file ends at 4 GB)");
        }

        // The same for the same folder, in a later session too.
        private static string Describe(List<Node> nodes)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (Node node in nodes)
                hash.AppendData(Encoding.UTF8.GetBytes($"{node.Parent?.First}/{node.Name}/{node.First}/{node.Size}/{node.Attributes}/{node.HostTime.Ticks}\n"));
            return "folder " + Convert.ToHexString(hash.GetHashAndReset());
        }

        // ---- Layout ------------------------------------------------------------------------------
        private static readonly EnumerationOptions everything = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

        private void Scan(Node directory, List<Node> all)
        {
            all.Add(directory);
            List<FileSystemInfo> found = [.. new DirectoryInfo(HostPath(directory)).EnumerateFileSystemInfos("*", everything)];
            found.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            List<string> names = [];
            int entries = 2;
            foreach (FileSystemInfo info in found)
            {
                if (directory.Parent == null && info.Name is StagingName or "System Volume Information" or "$RECYCLE.BIN") continue;
                int more = FatVolume.EntriesOf(info.Name);
                // A FAT file ends at 4 GB, a directory at 65536 entries.
                if (info is FileInfo { Length: > uint.MaxValue } || entries + more >= 65536) { leftOut++; continue; }
                entries += more;
                names.Add(info.Name);
                Node node = new()
                {
                    Parent = directory, Name = info.Name, HostName = info.Name, OnHost = true, Directory = info is DirectoryInfo,
                    Attributes = AttributesOf(info.Attributes), Time = info.LastWriteTime, HostTime = info.LastWriteTimeUtc
                };
                if (info is FileInfo file) { node.HostSize = file.Length; node.Size = (uint)file.Length; }
                directory.Children.Add(node);
            }
            byte[][] shortNames = FatVolume.ShortNames(names);
            for (int i = 0; i < names.Count; i++) directory.Children[i].ShortName = shortNames[i];
            Allocate(directory, (uint)((entries * FatVolume.EntrySize + ClusterSize - 1) / ClusterSize));
            foreach (Node node in directory.Children)
            {
                if (node.Directory) { Scan(node, all); continue; }
                all.Add(node);
                Allocate(node, (uint)(((long)node.Size + ClusterSize - 1) / ClusterSize));
            }
        }

        private void Allocate(Node node, uint count)
        {
            used += count;
            // Without room the volume grows, and all is laid out again.
            if (count == 0 || used > volume.Clusters) return;
            node.First = nextCluster;
            node.Runs.Add(new Run(nextCluster, count));
            nextCluster += count;
        }

        private static byte AttributesOf(FileAttributes attributes) => (byte)
            (((attributes & FileAttributes.Directory) != 0 ? FatVolume.DirectoryAttribute : 0x20) | (int)(attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)));

        private static Extent[] Extents(IEnumerable<Node> nodes)
        {
            List<Extent> list = [];
            foreach (Node node in nodes)
            {
                uint index = 0;
                foreach (Run run in node.Runs) { list.Add(new Extent(run.Start, run.Count, index, node)); index += run.Count; }
            }
            list.Sort((a, b) => a.Start.CompareTo(b.Start));
            return list.ToArray();
        }

        private static bool Owner(Extent[] extents, uint cluster, out Extent owner)
        {
            int low = 0, high = extents.Length - 1;
            while (low <= high)
            {
                int middle = (low + high) >> 1;
                owner = extents[middle];
                if (cluster < owner.Start) high = middle - 1;
                else if (cluster - owner.Start >= owner.Count) low = middle + 1;
                else return true;
            }
            owner = default;
            return false;
        }

        private static string HostPath(Node node) => node.Parent == null ? node.HostName : System.IO.Path.Combine(HostPath(node.Parent), node.HostName);

        // A directory that nobody wrote yet, as sectors.
        private void Materialize(Node directory)
        {
            int count = 0;
            foreach (Run run in directory.Runs) count += (int)run.Count;
            byte[] data = new byte[count * ClusterSize];
            int at = 0;
            Span<byte> Next(int entries = 1) { Span<byte> span = data.AsSpan(at, entries * FatVolume.EntrySize); at += span.Length; return span; }
            DateTime time = directory.Time ?? DateTime.Now;
            if (directory.Parent == null) FatVolume.WriteEntry(Next(), "PX86 USB   "u8, FatVolume.LabelAttribute, 0, 0, time);
            else
            {
                FatVolume.WriteEntry(Next(), ".          "u8, FatVolume.DirectoryAttribute, directory.First, 0, time);
                FatVolume.WriteEntry(Next(), "..         "u8, FatVolume.DirectoryAttribute, directory.Parent.Parent == null ? 0 : directory.Parent.First, 0, time);
            }
            foreach (Node node in directory.Children)
            {
                int longEntries = FatVolume.EntriesOf(node.Name) - 1;
                if (longEntries != 0) FatVolume.WriteLongName(Next(longEntries), node.Name, node.ShortName);
                FatVolume.WriteEntry(Next(), node.ShortName, node.Attributes, node.First, node.Size, node.Time ?? time);
            }
            at = 0;
            foreach (Run run in directory.Runs)
                for (uint i = 0; i < run.Count; i++, at += ClusterSize)
                    if (!overlay.ContainsKey(run.Start + i)) directoryData.TryAdd(run.Start + i, data.AsSpan(at, ClusterSize).ToArray());
        }

        // ---- Sectors -----------------------------------------------------------------------------
        internal override void Read(long sector, Span<byte> data)
        {
            while (data.Length != 0)
            {
                int length;
                if (sector < volume.DataStart)
                {
                    length = SectorSize;
                    ReadSystemSector((uint)sector, data[..length]);
                }
                else
                {
                    uint at = (uint)(sector - volume.DataStart), first = at % PerCluster;
                    length = (int)Math.Min(PerCluster - first, data.Length / SectorSize) * SectorSize;
                    ReadCluster(at / PerCluster + FatVolume.RootCluster, (int)first * SectorSize, data[..length]);
                }
                sector += length / SectorSize;
                data = data[length..];
            }
        }

        private void ReadSystemSector(uint sector, Span<byte> data)
        {
            if (sector < FatVolume.HeadSectors) { head.AsSpan((int)sector * SectorSize, SectorSize).CopyTo(data); return; }
            sector -= FatVolume.HeadSectors;
            if (sector >= volume.FatSectors)
            {
                sector -= volume.FatSectors;
                if (secondTable.TryGetValue(sector, out byte[]? other)) { other.CopyTo(data); return; }
            }
            TableSector(sector).CopyTo(data);
        }

        private Span<byte> TableSector(uint sector) => MemoryMarshal.AsBytes(table.AsSpan((int)sector * (SectorSize / 4), SectorSize / 4));

        // Whole sectors of a cluster: what was written last, else the host's file.
        private void ReadCluster(uint cluster, int offset, Span<byte> data)
        {
            if (directoryData.TryGetValue(cluster, out byte[]? directory)) { directory.AsSpan(offset, data.Length).CopyTo(data); return; }
            bool owned = Owner(extents, cluster, out Extent owner);
            if (owned && owner.Node.Directory && !overlay.ContainsKey(cluster))
            {
                Materialize(owner.Node);
                directoryData[cluster].AsSpan(offset, data.Length).CopyTo(data);
                return;
            }
            ulong written = overlay.TryGetValue(cluster, out Slot slot) ? slot.Mask : 0;
            ulong wanted = Mask(offset, data.Length);
            if ((wanted & ~written) != 0)
            {
                if (owned && owner.Node is { Directory: false, OnHost: true }) ReadHost(owner.Node, ((long)owner.Index + cluster - owner.Start) * ClusterSize + offset, data);
                else data.Clear();
            }
            if ((wanted & written) != 0) ReadOverlay(slot, offset, data);
        }

        // The sectors of a cluster a range covers.
        private static ulong Mask(int offset, int length)
        {
            int first = offset / SectorSize, count = (length + SectorSize - 1) / SectorSize;
            return (count == 64 ? ulong.MaxValue : (1UL << count) - 1) << first;
        }

        // Host files stay open for reading while they are in use; others may change them meanwhile.
        private const int OpenFiles = 8;
        private readonly List<(Node Node, FileStream File)> open = [];

        private void ReadHost(Node node, long position, Span<byte> data)
        {
            int at = open.FindIndex(entry => entry.Node == node);
            if (at < 0)
            {
                if (open.Count == OpenFiles) { open[0].File.Dispose(); open.RemoveAt(0); }
                open.Add((node, new FileStream(HostPath(node), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0)));
                at = open.Count - 1;
            }
            FileStream file = open[at].File;
            file.Position = position;
            // Nothing past the end the file had.
            int length = (int)Math.Clamp(node.HostSize - position, 0, data.Length);
            int read = file.ReadAtLeast(data[..length], length, throwOnEndOfStream: false);
            data[read..].Clear();
        }

        private void CloseFiles()
        {
            foreach (var (_, file) in open) file.Dispose();
            open.Clear();
        }

        internal override bool Write(long sector, ReadOnlySpan<byte> data)
        {
            NoteWrite();
            for (; data.Length != 0; sector++, data = data[SectorSize..])
            {
                if (sector < volume.DataStart)
                {
                    if (!WriteSystemSector((uint)sector, data[..SectorSize])) return false;
                    continue;
                }
                uint at = (uint)(sector - volume.DataStart), cluster = at / PerCluster + FatVolume.RootCluster, first = at % PerCluster;
                int length = (int)Math.Min(PerCluster - first, data.Length / SectorSize) * SectorSize;
                WriteCluster(cluster, (int)first * SectorSize, data[..length]);
                sector += length / SectorSize - 1;
                data = data[(length - SectorSize)..];
            }
            return true;
        }

        private bool WriteSystemSector(uint sector, ReadOnlySpan<byte> data)
        {
            if (sector < FatVolume.HeadSectors)
            {
                Span<byte> old = head.AsSpan((int)sector * SectorSize, SectorSize);
                // The folder cannot follow another partition or another shape of the volume.
                bool shape = sector == 0 ? data[446..512].SequenceEqual(old[446..512])
                    : sector is not (FatVolume.PartitionStart or FatVolume.PartitionStart + 6) || data[11..64].SequenceEqual(old[11..64]) && data[510..].SequenceEqual(old[510..]);
                if (!shape) return false;
                data.CopyTo(old);
                return true;
            }
            sector -= FatVolume.HeadSectors;
            bool second = sector >= volume.FatSectors;
            if (second) sector -= volume.FatSectors;
            Span<byte> current = TableSector(sector);
            if (second)
            {
                if (data.SequenceEqual(current)) secondTable.Remove(sector);
                else secondTable[sector] = data.ToArray();
            }
            else if (!data.SequenceEqual(current))
            {
                if (!secondTable.TryGetValue(sector, out byte[]? other)) secondTable[sector] = current.ToArray();
                else if (data.SequenceEqual(other)) secondTable.Remove(sector);
                data.CopyTo(current);
            }
            return true;
        }

        private void WriteCluster(uint cluster, int offset, ReadOnlySpan<byte> data)
        {
            if (!directoryData.TryGetValue(cluster, out byte[]? directory) && !overlay.ContainsKey(cluster) && Owner(extents, cluster, out Extent owner) && owner.Node.Directory)
            {
                Materialize(owner.Node);
                directory = directoryData[cluster];
            }
            fresh.Add(cluster);
            if (directory != null) data.CopyTo(directory.AsSpan(offset));
            else WriteOverlay(cluster, offset, data);
        }

        // ---- Written sectors ---------------------------------------------------------------------
        // In a file of the host's temporary folder that goes away by itself.
        private readonly record struct Slot(long Position, ulong Mask);
        private readonly Dictionary<uint, Slot> overlay = [];
        private readonly Stack<long> freeSlots = [];
        private long slotsEnd;
        private FileStream? overlayFile;
        // Clusters written since the folder was last brought up to date.
        private readonly HashSet<uint> fresh = [];

        private FileStream OverlayFile => overlayFile ??= new FileStream(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "px86-usb-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.DeleteOnClose);

        private void WriteOverlay(uint cluster, int offset, ReadOnlySpan<byte> data)
        {
            if (!overlay.TryGetValue(cluster, out Slot slot))
            {
                if (!freeSlots.TryPop(out long position)) { position = slotsEnd; slotsEnd += ClusterSize; }
                slot = new Slot(position, 0);
                overlay[cluster] = slot;
            }
            OverlayFile.Position = slot.Position + offset;
            OverlayFile.Write(data);
            overlay[cluster] = slot with { Mask = slot.Mask | Mask(offset, data.Length) };
        }

        private void ReadOverlay(Slot slot, int offset, Span<byte> data)
        {
            for (int at = 0; at < data.Length;)
            {
                bool Has(int place) => (slot.Mask >> ((offset + place) / SectorSize) & 1) != 0;
                int end = at + SectorSize;
                if (Has(at))
                {
                    while (end < data.Length && Has(end)) end += SectorSize;
                    OverlayFile.Position = slot.Position + offset + at;
                    OverlayFile.ReadExactly(data[at..Math.Min(end, data.Length)]);
                }
                at = end;
            }
        }

        private void DropOverlay(uint cluster, ulong sectors)
        {
            if (!overlay.TryGetValue(cluster, out Slot slot)) return;
            ulong left = slot.Mask & ~sectors;
            if (left != 0) { overlay[cluster] = slot with { Mask = left }; return; }
            overlay.Remove(cluster);
            freeSlots.Push(slot.Position);
        }

        public override void Dispose()
        {
            CloseFiles();
            overlayFile?.Dispose();
        }
    }
}
