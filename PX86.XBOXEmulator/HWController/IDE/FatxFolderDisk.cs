using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

// Folder-backed retail ATA disk. The guest sees ordinary FATX sectors; no XBE/kernel
// interception and no raw HDD image. Only modified clusters use temporary storage.
internal sealed class FatxFolderDisk : IDisposable
{
    internal const long Length = 0x1DDD80000L;
    // Retail kernel's fixed layout, 512-byte sectors, 16 KiB clusters.
    private static readonly (string Letter, long Offset, long Size)[] RetailLayout =
    [
        ("X", 0x00080000, 0x2EE00000), ("Y", 0x2EE80000, 0x2EE00000), ("Z", 0x5DC80000, 0x2EE00000),
        ("C", 0x8CA80000, 0x1F400000), ("E", 0xABE80000, 0x131F00000L)
    ];
    private readonly string root;
    internal string RootPath => root;
    private readonly byte[] config = new byte[0x80000];
    private readonly Partition[] partitions;
    private bool configDirty;
    private readonly FileStream folderLock;
    internal FatxFolderDisk(string path)
    {
        root = Path.GetFullPath(path);
        Directory.CreateDirectory(root);
        CheckLink(root);
        string lockPath = Path.Combine(root, ".px86-fatx.lock");
        if (File.Exists(lockPath)) CheckLink(lockPath);
        folderLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var opened = new List<Partition>();
        try
        {
            ReadConfig();
            foreach (var (letter, offset, size) in RetailLayout) opened.Add(new(root, letter, offset, size));
            partitions = opened.ToArray();
        }
        catch
        {
            foreach (var p in opened) p.Dispose();
            folderLock.Dispose();
            throw;
        }
    }
    // A new raw image of the whole disk, formatted. Sparse: only what is written takes space.
    internal static void CreateImage(string path)
    {
        using var image = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            DeviceIoControl(image.SafeFileHandle, 0x000900C4, 0, 0, 0, 0, out _, 0); // FSCTL_SET_SPARSE; without it only slower
            image.SetLength(Length);
            image.Position = 0x600;
            image.Write("BRFR"u8);
            foreach (var (letter, offset, size) in RetailLayout) Partition.Format(image, letter, offset, size);
            image.Flush(true);
        }
        catch
        {
            image.Dispose();
            File.Delete(path);
            throw;
        }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int DeviceIoControl(SafeFileHandle file, uint code, nint input, uint inputSize, nint output, uint outputSize, out uint returned, nint overlapped);

    // Why a file is not a raw image of an Xbox hard disk; null when it is one.
    internal static string? ImageError(string path)
    {
        using var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var (_, last, size) = RetailLayout[^1];
        if ((image.Length & 511) != 0 || image.Length < last + size) return "Not an Xbox hard disk image: a whole raw disk, in 512-byte sectors, is needed.";
        Span<byte> magic = stackalloc byte[4];
        image.Position = last;
        image.ReadExactly(magic);
        return magic.SequenceEqual("FATX"u8) ? null : "Not an Xbox hard disk image: its E partition is not FATX.";
    }
    private void ReadConfig()
    {
        string configPath = Path.Combine(root, ".px86-config");
        Array.Clear(config); configDirty = false;
        if (File.Exists(configPath))
        {
            CheckLink(configPath);
            using var input = File.OpenRead(configPath);
            if (input.Length != config.Length) throw new IOException("Invalid Xbox HDD configuration area.");
            input.ReadExactly(config);
        }
        else { "BRFR"u8.CopyTo(config.AsSpan(0x600)); configDirty = true; }
    }
    // A loaded save state uses the cache partitions as they were when it was
    // saved; the folder belongs to whichever titles ran since, as recorded in
    // the kernel's table in the configuration area. Neither is published from
    // such a session, and a cold reset mounts the folder again.
    private bool detached;
    internal void DetachCaches() => detached = true;
    internal void AttachCaches()
    {
        if (!detached) return;
        ReadConfig();
        foreach (var p in partitions) if (p.Utility) p.Import();
        detached = false;
    }
    private static void CheckLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Xbox Folder Mode does not follow links: " + path);
    }
    internal void Read(long offset, Span<byte> bytes)
    {
        if (offset < 0 || offset > Length - bytes.Length || (offset & 511) != 0 || (bytes.Length & 511) != 0)
            throw new IOException("Invalid Xbox HDD read range.");
        // Whole runs per region (config, one partition); partitions split them
        // at their own metadata and cluster boundaries.
        while (!bytes.IsEmpty)
        {
            int run = 512;
            if (offset < config.Length)
            {
                run = (int)Math.Min(bytes.Length, config.Length - offset);
                config.AsSpan((int)offset, run).CopyTo(bytes);
            }
            else foreach (var p in partitions)
                if (offset >= p.Offset && offset < p.Offset + p.Size)
                {
                    run = (int)Math.Min(bytes.Length, p.Offset + p.Size - offset);
                    p.ReadRun(offset - p.Offset, bytes[..run]); break;
                }
            offset += run; bytes = bytes[run..];
        }
    }
    internal void Write(long offset, ReadOnlySpan<byte> bytes)
    {
        if (offset < 0 || offset > Length - bytes.Length || (offset & 511) != 0 || (bytes.Length & 511) != 0)
            throw new IOException("Invalid Xbox HDD write range.");
        while (!bytes.IsEmpty)
        {
            int run = 512;
            if (offset < config.Length)
            {
                run = (int)Math.Min(bytes.Length, config.Length - offset);
                Span<byte> destination = config.AsSpan((int)offset, run);
                if (!bytes[..run].SequenceEqual(destination)) { bytes[..run].CopyTo(destination); configDirty = true; }
            }
            else foreach (var p in partitions)
                if (offset >= p.Offset && offset < p.Offset + p.Size)
                {
                    run = (int)Math.Min(bytes.Length, p.Offset + p.Size - offset);
                    p.WriteRun(offset - p.Offset, bytes[..run]); break;
                }
            offset += run; bytes = bytes[run..];
        }
    }
    // closing: the console is done with the disk. Until then the cache partitions
    // and the kernel's table of their owners stay in this session, together: a
    // guest flush publishes only C and E, never hundreds of megabytes of cache.
    internal void Flush(bool durable = true, bool closing = false)
    {
        // Validate all changed filesystems before any host directory is replaced.
        // X, Y and Z are title utility caches: a title rebuilds them when they
        // are invalid. One the guest left inconsistent (a save state restores
        // the guest's cached allocation, not the host folder it was taken
        // from) keeps its last valid host contents; its writes stay pending
        // in this session and are never published as files.
        foreach (var p in partitions)
        {
            if (p.Utility && (!closing || detached)) continue;
            try { p.Prepare(); }
            catch (IOException) when (p.Utility) { }
        }
        foreach (var p in partitions) p.Commit(durable);
        if (configDirty && closing && !detached)
        {
            string path = Path.Combine(root, ".px86-config"), temp = path + ".new";
            if (File.Exists(temp)) CheckLink(temp);
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            { output.Write(config); output.Flush(durable); }
            File.Move(temp, path, true);
            configDirty = false;
        }
    }
    // Save states restore the title's memory, including what it cached and
    // where. The cache partitions it has used are therefore part of the state:
    // another title, or a later level, replaces them. C and E are persistent
    // storage and are never rolled back.
    internal void SaveCaches(BinaryWriter w, CacheStore store)
    {
        foreach (var p in partitions) if (p.Utility) p.SaveCache(w, store);
        store.Flush();
    }
    // Validates a whole record; the returned action mounts it.
    internal Action ReadCaches(BinaryReader r, CacheStore store)
    {
        Action mount = () => { };
        foreach (var p in partitions) if (p.Utility) mount += p.ReadCache(r, store);
        return mount;
    }
    internal void MountedCaches(HashSet<UInt128> live) { foreach (var p in partitions) p.MountedCache(live); }
    // The cluster hashes of a record, for CacheStore.Compact.
    internal static void CacheHashes(BinaryReader r, HashSet<UInt128> live)
    {
        for (int i = 0; i < 3; i++)
        {
            if (!r.ReadBoolean()) continue;
            r.ReadInt32();
            SkipBytes(r, r.ReadInt32()); SkipBytes(r, r.ReadInt32());
            for (int count = r.ReadInt32(); count > 0; count--) { r.ReadInt32(); live.Add(ReadHash(r)); }
        }
    }
    private static UInt128 ReadHash(BinaryReader r) { ulong low = r.ReadUInt64(); return new UInt128(r.ReadUInt64(), low); }
    // Versions 2-6 embedded a folder-disk snapshot between IDE and APU state.
    // Consume that obsolete field without changing the mounted persistent media.
    internal void SkipLegacyState(BinaryReader r, int version)
    {
        SkipBytes(r, config.Length);
        foreach (var partition in partitions) partition.SkipLegacyState(r, version);
    }
    private static void SkipBytes(BinaryReader r, long length)
    {
        Span<byte> buffer = stackalloc byte[4096];
        while (length > 0)
        {
            int count = (int)Math.Min(length, buffer.Length);
            r.BaseStream.ReadExactly(buffer[..count]);
            length -= count;
        }
    }
    private static void SkipString(BinaryReader r)
    {
        int length = r.Read7BitEncodedInt();
        if (length < 0) throw new InvalidDataException("Invalid legacy Xbox HDD string length.");
        SkipBytes(r, length);
    }
    public void Dispose()
    {
        foreach (var p in partitions) p.Dispose();
        foreach (CacheStore store in cacheStores) store.Dispose();
        folderLock.Dispose();
    }
    // The open store of a title's state folder. Each stays open: the mounted partitions may
    // still read clusters out of the previous title's.
    private readonly List<CacheStore> cacheStores = new();
    internal CacheStore Store(string folder)
    {
        foreach (CacheStore store in cacheStores)
            if (string.Equals(store.Folder, folder, StringComparison.OrdinalIgnoreCase)) return store;
        var next = new CacheStore(folder);
        cacheStores.Add(next);
        return next;
    }

    private sealed class Partition : IDisposable
    {
        private const int DefaultClusterSize = 0x4000, HeaderSize = 0x1000, DirentSize = 64;
        internal readonly long Offset, Size;
        private readonly string path, staging, backup, geometryPath, letter;
        // Geometry follows the partition's own FATX header: the kernel formats
        // with 16 KiB clusters, a title may format its utility partition with
        // others (e.g. 64 KiB). Remembered next to the folder for the next run.
        private int ClusterSize = DefaultClusterSize, fatWidth, clusterCount, dataStart;
        private byte[] metadata = Array.Empty<byte>(), tail = Array.Empty<byte>(), clusterBuffer = Array.Empty<byte>();
        private uint endOfChain;
        // File payloads stay in their original host files. Directory clusters and FAT
        // are synthesized in memory; guest-changed data uses a compact scratch store.
        private readonly Dictionary<int, byte[]> directories = new();
        private readonly Dictionary<int, (string Name, long Position, int Count)> sources = new();
        private readonly Dictionary<int, long> dirtyClusters = new();
        // Clusters whose current content a save state's store holds: read from
        // there when nothing else backs them (a loaded state), and not stored
        // again by the next save.
        private readonly Dictionary<int, CacheStore.Chunk> stored = new();
        private bool used; // the guest read or wrote file data here
        private readonly Stack<long> freeScratch = new();
        private FileStream? scratch;
        private SafeFileHandle? readHandle;
        private string? readName;
        private bool changed;
        private int nextCluster = 1;
        private Dictionary<string, HostEntry> snapshot = new(StringComparer.OrdinalIgnoreCase);
        private List<Entry>? prepared;
        private sealed record HostEntry(string Name, bool Directory, long Size, DateTime Created, DateTime Write, DateTime Accessed, FileAttributes Attributes);
        private sealed record Entry(string Name, bool Directory, uint Size, byte Attributes, uint Created, uint Modified, uint Accessed, List<int> Chain);
        private static uint U32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32LittleEndian(data);
        private static void U32(Span<byte> data, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data, value);
        internal Partition(string root, string letter, long offset, long size)
        {
            Offset = offset; Size = size; this.letter = letter;
            path = Path.Combine(root, letter);
            geometryPath = Path.Combine(root, ".px86-fatx-" + letter + "-cluster");
            staging = Path.Combine(root, ".px86-fatx-" + letter + "-stage");
            backup = Path.Combine(root, ".px86-fatx-" + letter + "-backup");
            // A prior interrupted directory transaction must never be silently removed.
            if (Directory.Exists(staging) || Directory.Exists(backup) || File.Exists(staging) || File.Exists(backup))
                throw new IOException("Interrupted Xbox HDD folder transaction; preserve and inspect " + staging + " and " + backup + ".");
            bool fresh = !Directory.Exists(path);
            Directory.CreateDirectory(path); CheckLink(path);
            if (fresh && letter == "E")
            {
                Directory.CreateDirectory(Path.Combine(path, "UDATA"));
                Directory.CreateDirectory(Path.Combine(path, "TDATA"));
            }
            Import();
        }
        // Mounts the host folder's contents, dropping anything in this session.
        internal void Import()
        {
            int cluster = DefaultClusterSize;
            if (File.Exists(geometryPath))
            {
                CheckLink(geometryPath);
                if (!int.TryParse(File.ReadAllText(geometryPath).Trim(), out cluster) || !ValidClusterSize(cluster))
                    throw new IOException("Invalid Xbox HDD cluster size record: " + geometryPath);
            }
            CloseRead();
            directories.Clear(); sources.Clear(); dirtyClusters.Clear(); freeScratch.Clear(); stored.Clear();
            scratch?.SetLength(0);
            nextCluster = 1; prepared = null; changed = used = false;
            Layout(cluster);
            "FATX"u8.CopyTo(metadata);
            U32(metadata.AsSpan(4), 0x50583800u | (uint)letter[0]);
            U32(metadata.AsSpan(8), (uint)ClusterSize / 512);
            U32(metadata.AsSpan(12), 1);
            SetFat(0, endOfChain - 7);
            snapshot = ScanHost();
            var children = snapshot.Values.ToLookup(x => Path.GetDirectoryName(x.Name) ?? string.Empty, StringComparer.OrdinalIgnoreCase);
            ImportDirectory(string.Empty, true, children);
        }
        private static bool ValidClusterSize(int bytes) => bytes is >= 512 and <= 0x10000 && (bytes & (bytes - 1)) == 0;
        private static (int FatWidth, int DataStart) Geometry(long size, int cluster)
        {
            int entries = checked((int)(size / cluster + 1)), width = entries < 0xFFF0 ? 2 : 4;
            return (width, HeaderSize + ((entries * width + 4095) & ~4095));
        }
        // An empty filesystem at its place in a raw image that is all zeros: header, FAT and a
        // root directory, with the folders the kernel's title storage lives in on E.
        internal static void Format(Stream image, string letter, long offset, long size)
        {
            string[] folders = letter == "E" ? ["TDATA", "UDATA"] : [];
            var (width, start) = Geometry(size, DefaultClusterSize);
            byte[] header = new byte[HeaderSize + (folders.Length + 2) * width];
            "FATX"u8.CopyTo(header);
            U32(header.AsSpan(4), 0x50583800u | (uint)letter[0]);
            U32(header.AsSpan(8), DefaultClusterSize / 512);
            U32(header.AsSpan(12), 1);
            header.AsSpan(HeaderSize).Fill(0xFF); // every cluster its own chain
            header[HeaderSize] = 0xF8;
            image.Position = offset;
            image.Write(header);
            byte[] directories = new byte[(folders.Length + 1) * DefaultClusterSize];
            Array.Fill(directories, (byte)0xFF);
            for (int i = 0; i < folders.Length; i++)
            {
                var entry = directories.AsSpan(i * DirentSize, DirentSize);
                entry[0] = (byte)folders[i].Length;
                entry[1] = 0x10;
                Encoding.Latin1.GetBytes(folders[i], entry[2..44]);
                U32(entry[44..], (uint)i + 2);
                U32(entry[48..], 0);
                for (int at = 52; at < DirentSize; at += 4) U32(entry[at..], Timestamp(DateTime.UtcNow));
            }
            image.Position = offset + start;
            image.Write(directories);
        }
        private void Layout(int cluster)
        {
            ClusterSize = cluster;
            (fatWidth, dataStart) = Geometry(Size, ClusterSize);
            endOfChain = fatWidth == 2 ? 0xFFFFu : uint.MaxValue;
            clusterCount = (int)((Size - dataStart) / ClusterSize);
            metadata = new byte[dataStart];
            tail = new byte[(int)(Size - dataStart - (long)clusterCount * ClusterSize)];
            clusterBuffer = new byte[ClusterSize];
        }
        // The guest formatted the partition with another cluster size. Adopt
        // that geometry; every byte it has written so far keeps its exact
        // partition offset (header, FAT and anything already written after it).
        // Content synthesized from host files is not carried over: the guest
        // has just declared the old filesystem gone.
        private void Reformat(int cluster)
        {
            var written = new List<(long Offset, byte[] Data)> { (0, metadata.ToArray()) };
            foreach (var (n, record) in dirtyClusters)
            {
                var data = new byte[ClusterSize];
                scratch!.Position = record; scratch.ReadExactly(data);
                written.Add((dataStart + (long)(n - 1) * ClusterSize, data));
            }
            if (tail.Length != 0) written.Add((dataStart + (long)clusterCount * ClusterSize, tail.ToArray()));
            CloseRead();
            directories.Clear(); sources.Clear(); dirtyClusters.Clear(); freeScratch.Clear(); stored.Clear();
            scratch?.SetLength(0);
            nextCluster = 1;
            Layout(cluster);
            foreach (var (at, data) in written)
                for (int i = 0; i + 512 <= data.Length; i += 512)
                    Store(at + i, data.AsSpan(i, 512));
            changed = true;
        }
        private uint Fat(int cluster)
        {
            var p = metadata.AsSpan(HeaderSize + cluster * fatWidth);
            return fatWidth == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(p) : U32(p);
        }
        private void SetFat(int cluster, uint value)
        {
            var p = metadata.AsSpan(HeaderSize + cluster * fatWidth);
            if (fatWidth == 2) BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)value);
            else U32(p, value);
        }
        private List<int> Allocate(int count)
        {
            if (count < 0 || count > clusterCount - nextCluster + 1) throw new IOException("Xbox FATX partition is full: " + path);
            var chain = new List<int>(count);
            for (int i = 0; i < count; i++)
            { int n = nextCluster++; chain.Add(n); SetFat(n, i + 1 == count ? endOfChain : (uint)(n + 1)); }
            return chain;
        }
        private static void ValidateName(string name)
        {
            if (name.Length is < 1 or > 42 || name is "." or ".." || name.EndsWith(' ') || name.EndsWith('.'))
                throw new IOException("Invalid FATX/host filename: " + name);
            foreach (char c in name)
                if (c < 32 || c > 255 || "\"*+,/:;<=>?\\|".Contains(c))
                    throw new IOException("Invalid FATX/host filename: " + name);
            string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3])))
                throw new IOException("Reserved host filename: " + name);
        }
        private Dictionary<string, HostEntry> ScanHost()
        {
            var result = new Dictionary<string, HostEntry>(StringComparer.OrdinalIgnoreCase);
            void Scan(string parent, int depth)
            {
                if (depth > 128) throw new IOException("FATX directory nesting exceeds supported limit.");
                var entries = new DirectoryInfo(Path.Combine(path, parent)).EnumerateFileSystemInfos().ToArray();
                if (entries.Length > 4096) throw new IOException("Too many FATX directory entries: " + parent);
                foreach (var item in entries)
                {
                    CheckLink(item.FullName); ValidateName(item.Name);
                    string name = Path.Combine(parent, item.Name);
                    bool dir = (item.Attributes & FileAttributes.Directory) != 0;
                    long size = dir ? 0 : ((FileInfo)item).Length;
                    if (size > uint.MaxValue) throw new IOException("File exceeds FATX size limit: " + name);
                    if (name.Length > 237 || !result.TryAdd(name, new(name, dir, size, item.CreationTimeUtc, item.LastWriteTimeUtc, item.LastAccessTimeUtc, item.Attributes)))
                        throw new IOException("FATX path too long or duplicate name: " + name);
                    if (dir) Scan(name, depth + 1);
                }
            }
            Scan(string.Empty, 0);
            return result;
        }
        // FATX date/time pairs are little-endian DOS-style fields, with year 2000.
        private static uint Timestamp(DateTime t)
        {
            int year = Math.Clamp(t.Year - 2000, 0, 127);
            return (uint)((year << 25) | (t.Month << 21) | (t.Day << 16) | (t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));
        }
        private static DateTime? Date(uint t)
        {
            if (t == 0 || t == uint.MaxValue) return null;
            int year = 2000 + (int)(t >> 25), month = (int)(t >> 21 & 15), day = (int)(t >> 16 & 31);
            int hour = (int)(t >> 11 & 31), min = (int)(t >> 5 & 63), sec = (int)(t & 31) * 2;
            if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || min > 59 || sec > 59) return null;
            return new DateTime(year, month, day, hour, min, sec, DateTimeKind.Utc);
        }
        private static byte Attributes(FileAttributes a, bool directory) => (byte)(((uint)a & 0x27) | (directory ? 0x10u : 0));
        private int ImportDirectory(string name, bool root, ILookup<string, HostEntry> children)
        {
            var items = children[name]
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (root && items.Length > 256) throw new IOException("FATX root directory exceeds 256 entries: " + path);
            var chain = Allocate(Math.Max(1, (items.Length + 255) / 256));
            foreach (int n in chain) { byte[] dir = new byte[ClusterSize]; Array.Fill(dir, (byte)0xFF); directories.Add(n, dir); }
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i]; int first;
                if (item.Directory) first = ImportDirectory(item.Name, false, children);
                else
                {
                    var fileChain = Allocate((int)((item.Size + ClusterSize - 1) / ClusterSize));
                    first = fileChain.Count == 0 ? 0 : fileChain[0];
                    for (int k = 0; k < fileChain.Count; k++)
                        sources.Add(fileChain[k], (item.Name, (long)k * ClusterSize, (int)Math.Min(ClusterSize, item.Size - (long)k * ClusterSize)));
                }
                var entry = directories[chain[i / 256]].AsSpan(i % 256 * DirentSize, DirentSize);
                string basename = Path.GetFileName(item.Name);
                entry[0] = (byte)basename.Length; entry[1] = Attributes(item.Attributes, item.Directory);
                Encoding.Latin1.GetBytes(basename.AsSpan(), entry[2..44]);
                U32(entry[44..], (uint)first); U32(entry[48..], (uint)item.Size);
                U32(entry[52..], Timestamp(item.Created));
                U32(entry[56..], Timestamp(item.Write)); U32(entry[60..], Timestamp(item.Accessed));
            }
            return chain[0];
        }
        private void CloseRead()
        {
            readHandle?.Dispose(); readHandle = null; readName = null;
        }
        private void ReadHost(string name, long pos, Span<byte> destination)
        {
            if (readName != name)
            {
                CloseRead(); string full = Path.Combine(path, name);
                for (string? parent = full; parent != null; parent = Path.GetDirectoryName(parent))
                {
                    CheckLink(parent);
                    if (string.Equals(parent, path, StringComparison.OrdinalIgnoreCase)) break;
                }
                readHandle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
                readName = name;
            }
            int done = 0;
            while (done < destination.Length)
            {
                int count = RandomAccess.Read(readHandle!, destination[done..], pos + done);
                if (count == 0) throw new EndOfStreamException("Unexpected end of Xbox HDD backing file: " + name);
                done += count;
            }
        }
        private void ReadCluster(int cluster, int within, Span<byte> bytes)
        {
            if (dirtyClusters.TryGetValue(cluster, out long record))
            { scratch!.Position = record + within; scratch.ReadExactly(bytes); return; }
            if (directories.TryGetValue(cluster, out byte[]? directory))
            { directory.AsSpan(within, bytes.Length).CopyTo(bytes); return; }
            if (sources.TryGetValue(cluster, out var file))
            {
                bytes.Clear();
                if (within < file.Count) ReadHost(file.Name, file.Position + within, bytes[..Math.Min(file.Count - within, bytes.Length)]);
            }
            else if (stored.TryGetValue(cluster, out CacheStore.Chunk? chunk)) chunk.Store.Read(chunk, within, bytes);
            else bytes.Clear();
        }
        internal void SaveCache(BinaryWriter w, CacheStore store)
        {
            w.Write(used);
            if (!used) return;
            w.Write(ClusterSize);
            w.Write(metadata.Length); w.Write(metadata);
            w.Write(tail.Length); w.Write(tail);
            var clusters = new List<int>();
            for (int n = 1; n <= clusterCount; n++)
                if (dirtyClusters.ContainsKey(n) || (Fat(n) != 0 || stored.ContainsKey(n)) &&
                    (directories.ContainsKey(n) || sources.ContainsKey(n) || stored.ContainsKey(n))) clusters.Add(n);
            w.Write(clusters.Count);
            foreach (int n in clusters)
            {
                if (!stored.TryGetValue(n, out CacheStore.Chunk? chunk) || chunk.Store != store)
                {
                    ReadCluster(n, 0, clusterBuffer);
                    stored[n] = chunk = store.Add(clusterBuffer);
                }
                w.Write(n); w.Write((ulong)chunk.Hash); w.Write((ulong)(chunk.Hash >> 64));
            }
        }
        internal Action ReadCache(BinaryReader r, CacheStore store)
        {
            if (!r.ReadBoolean()) return () => used = false;
            int cluster = r.ReadInt32();
            if (!ValidClusterSize(cluster)) throw new InvalidDataException("Invalid Xbox cache partition in save state.");
            byte[] savedMetadata = ReadBlock(r), savedTail = ReadBlock(r);
            int count = r.ReadInt32();
            if (count < 0 || count > Size / cluster) throw new InvalidDataException("Invalid Xbox cache partition in save state.");
            var clusters = new List<(int, CacheStore.Chunk)>(count);
            for (int i = 0; i < count; i++)
            {
                int n = r.ReadInt32();
                if (store.Find(ReadHash(r)) is not CacheStore.Chunk chunk || chunk.Length != cluster || n < 1 || n > Size / cluster)
                    throw new InvalidDataException("The save state's Xbox cache data (Cache files beside the slots) is missing or damaged.");
                clusters.Add((n, chunk));
            }
            return () =>
            {
                CloseRead();
                directories.Clear(); sources.Clear(); dirtyClusters.Clear(); freeScratch.Clear(); stored.Clear();
                scratch?.SetLength(0);
                Layout(cluster);
                savedMetadata.AsSpan(0, Math.Min(metadata.Length, savedMetadata.Length)).CopyTo(metadata);
                savedTail.AsSpan(0, Math.Min(tail.Length, savedTail.Length)).CopyTo(tail);
                foreach (var (n, chunk) in clusters) stored[n] = chunk;
                prepared = null; used = changed = true;
            };
        }
        private static byte[] ReadBlock(BinaryReader r)
        {
            int size = r.ReadInt32();
            if (size is < 0 or > 1 << 26) throw new InvalidDataException("Invalid Xbox cache partition in save state.");
            byte[] block = new byte[size];
            r.BaseStream.ReadExactly(block);
            return block;
        }
        internal void MountedCache(HashSet<UInt128> live) { foreach (CacheStore.Chunk chunk in stored.Values) live.Add(chunk.Hash); }
        internal void Read(long offset, Span<byte> bytes)
        {
            if (offset < dataStart) { metadata.AsSpan((int)offset, bytes.Length).CopyTo(bytes); return; }
            long relative = offset - dataStart;
            int cluster = (int)(relative / ClusterSize) + 1, within = (int)(relative % ClusterSize);
            if (cluster > clusterCount) { tail.AsSpan(within, bytes.Length).CopyTo(bytes); return; }
            used = true;
            ReadCluster(cluster, within, bytes);
        }
        // Sector-aligned run: split where Read/Write handle one region (the
        // metadata area, one cluster, or the tail past the last cluster).
        private int RunLength(long offset, int length)
        {
            if (offset < dataStart) return (int)Math.Min(length, dataStart - offset);
            long relative = offset - dataStart;
            if (relative / ClusterSize + 1 > clusterCount) return length;
            return (int)Math.Min(length, ClusterSize - relative % ClusterSize);
        }
        internal void ReadRun(long offset, Span<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int run = RunLength(offset, bytes.Length);
                Read(offset, bytes[..run]);
                offset += run; bytes = bytes[run..];
            }
        }
        internal void WriteRun(long offset, ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                // Sector 0 alone: a new FATX header can reformat (cluster size)
                // before the following sectors are placed.
                int run = offset == 0 ? 512 : RunLength(offset, bytes.Length);
                Write(offset, bytes[..run]);
                offset += run; bytes = bytes[run..];
            }
        }
        internal void Write(long offset, ReadOnlySpan<byte> bytes)
        {
            Store(offset, bytes);
            // A FATX header with another cluster size is a format.
            if (offset == 0 && metadata.AsSpan(0, 4).SequenceEqual("FATX"u8))
            {
                long sectors = U32(metadata.AsSpan(8));
                if (sectors * 512 != ClusterSize && sectors * 512 <= int.MaxValue && ValidClusterSize((int)(sectors * 512)))
                    Reformat((int)(sectors * 512));
            }
        }
        private void Store(long offset, ReadOnlySpan<byte> bytes)
        {
            if (offset < dataStart)
            {
                Span<byte> destination = metadata.AsSpan((int)offset, bytes.Length);
                if (bytes.SequenceEqual(destination)) return;
                bytes.CopyTo(destination); changed = true; return;
            }
            long relative = offset - dataStart;
            int cluster = (int)(relative / ClusterSize) + 1, within = (int)(relative % ClusterSize);
            if (cluster > clusterCount) { bytes.CopyTo(tail.AsSpan(within, bytes.Length)); return; }
            used = true;
            if (!dirtyClusters.TryGetValue(cluster, out long record))
            {
                ReadCluster(cluster, 0, clusterBuffer);
                if (bytes.SequenceEqual(clusterBuffer.AsSpan(within, bytes.Length))) return;
                record = StoreCluster(cluster);
            }
            stored.Remove(cluster);
            scratch!.Position = record + within; scratch.Write(bytes);
            changed = true;
        }
        private long PreserveCluster(int cluster)
        {
            if (dirtyClusters.TryGetValue(cluster, out long record)) return record;
            ReadCluster(cluster, 0, clusterBuffer);
            return StoreCluster(cluster);
        }
        private long StoreCluster(int cluster)
        {
            scratch ??= new FileStream(Path.Combine(Path.GetTempPath(), "PX86-FATX-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
            long record = freeScratch.Count != 0 ? freeScratch.Pop() : scratch.Length;
            scratch.Position = record; scratch.Write(clusterBuffer);
            dirtyClusters.Add(cluster, record);
            return record;
        }
        private List<int> Chain(uint start, HashSet<int> used, long count = -1)
        {
            var result = new List<int>();
            if (start == 0 && count == 0) return result;
            while (true)
            {
                if (start == 0 || start > clusterCount || !used.Add((int)start))
                    throw new IOException("Invalid, cyclic or cross-linked FATX cluster chain: " + path);
                result.Add((int)start);
                uint next = Fat((int)start);
                if (next >= endOfChain - 7) break;
                start = next;
            }
            if (count >= 0 && result.Count < count) throw new IOException("FATX file has a truncated cluster chain: " + path);
            return result;
        }
        internal void Prepare()
        {
            prepared = null;
            if (!changed) return;
            if (!metadata.AsSpan(0, 4).SequenceEqual("FATX"u8) || U32(metadata.AsSpan(8)) * 512L != ClusterSize)
                throw new IOException("Invalid FATX volume header: " + path);
            CheckLink(path);
            var result = new List<Entry>(); var used = new HashSet<int>(); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Parse(string parent, List<int> chain, int depth)
            {
                if (depth > 128) throw new IOException("FATX directory nesting exceeds supported limit.");
                int count = 0;
                // Separate buffer per directory because nested reads must not overwrite parent entries.
                byte[] data = new byte[ClusterSize];
                foreach (int n in chain)
                {
                    ReadCluster(n, 0, data);
                    for (int i = 0; i < ClusterSize; i += DirentSize)
                    {
                        var entry = data.AsSpan(i, DirentSize);
                        int len = entry[0]; if (len is 0 or 255) return; if (len == 0xE5) continue;
                        if (len > 42 || ++count > (depth == 0 ? 256 : 4096)) throw new IOException("Invalid FATX directory entry: " + path);
                        string basename = Encoding.Latin1.GetString(entry.Slice(2, len)); ValidateName(basename);
                        string name = Path.Combine(parent, basename);
                        if (name.Length > 237 || !names.Add(name)) throw new IOException("Duplicate or overlong FATX path: " + name);
                        bool dir = (entry[1] & 0x10) != 0; uint size = U32(entry[48..]);
                        var child = Chain(U32(entry[44..]), used, dir ? -1 : ((long)size + ClusterSize - 1) / ClusterSize);
                        result.Add(new(name, dir, size, entry[1], U32(entry[52..]), U32(entry[56..]), U32(entry[60..]), child));
                        if (dir) Parse(name, child, depth + 1);
                    }
                }
            }
            var rootChain = Chain(U32(metadata.AsSpan(12)), used);
            Parse(string.Empty, rootChain, 0);
            // Retain the guest's exact current directory bytes and chain locations after commit.
            result.Insert(0, new(string.Empty, true, 0, 0x10, 0, 0, 0, rootChain));
            prepared = result;
        }
        private bool Unchanged(Entry entry)
        {
            if (!snapshot.TryGetValue(entry.Name, out var old) || old.Directory || old.Size != entry.Size ||
                Attributes(old.Attributes, false) != (entry.Attributes & 0x27) || Timestamp(old.Write) != entry.Modified)
                return false;
            // Timestamp differences also require a separate file; hard links share metadata.
            if (Timestamp(old.Created) != entry.Created || Timestamp(old.Accessed) != entry.Accessed) return false;
            for (int i = 0; i < entry.Chain.Count; i++)
            {
                int n = entry.Chain[i];
                if (dirtyClusters.ContainsKey(n) || !sources.TryGetValue(n, out var source) || source.Name != old.Name || source.Position != (long)i * ClusterSize) return false;
            }
            // The guest namespace is authoritative while mounted. Host metadata
            // changes are not a flush error, but may disqualify a hard-link reuse.
            string full = Path.Combine(path, old.Name);
            var live = new FileInfo(full);
            if (!live.Exists || live.Length != entry.Size ||
                Attributes(live.Attributes, false) != (entry.Attributes & 0x27) ||
                Timestamp(live.LastWriteTimeUtc) != entry.Modified ||
                Timestamp(live.CreationTimeUtc) != entry.Created ||
                Timestamp(live.LastAccessTimeUtc) != entry.Accessed) return false;
            for (string? parent = full; parent != null; parent = Path.GetDirectoryName(parent))
            {
                CheckLink(parent);
                if (string.Equals(parent, path, StringComparison.OrdinalIgnoreCase)) break;
            }
            return true;
        }
        [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern int CreateHardLink(string newName, string existingName, nint reserved);
        private static void ApplyMetadata(string file, Entry entry)
        {
            if (entry.Directory)
            {
                if (Date(entry.Created) is DateTime created) Directory.SetCreationTimeUtc(file, created);
                if (Date(entry.Modified) is DateTime modified) Directory.SetLastWriteTimeUtc(file, modified);
                if (Date(entry.Accessed) is DateTime accessed) Directory.SetLastAccessTimeUtc(file, accessed);
            }
            else
            {
                if (Date(entry.Created) is DateTime created) File.SetCreationTimeUtc(file, created);
                if (Date(entry.Modified) is DateTime modified) File.SetLastWriteTimeUtc(file, modified);
                if (Date(entry.Accessed) is DateTime accessed) File.SetLastAccessTimeUtc(file, accessed);
            }
            // Only standard FATX attribute bits; directories are created as directories.
            FileAttributes attrs = (FileAttributes)(entry.Attributes & 0x27);
            File.SetAttributes(file, attrs == 0 ? FileAttributes.Normal : attrs);
        }
        private static void DeleteTree(string directory)
        {
            FileAttributes attrs = File.GetAttributes(directory);
            if ((attrs & FileAttributes.ReparsePoint) == 0)
            {
                foreach (string item in Directory.EnumerateFileSystemEntries(directory))
                {
                    FileAttributes child = File.GetAttributes(item);
                    if ((child & FileAttributes.Directory) != 0) DeleteTree(item);
                    else
                    {
                        if ((child & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
                            File.SetAttributes(item, child & ~FileAttributes.ReadOnly);
                        File.Delete(item);
                    }
                }
                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(directory, attrs & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(directory, false);
        }
        // Same namespace and allocation: no partition-wide copy, rename, or
        // deletion is needed. All dirty payloads already reside in scratch.
        private bool CommitExisting(List<Entry> entries, bool durable)
        {
            var live = ScanHost();
            if (entries.Count != snapshot.Count + 1 || live.Count != snapshot.Count) return false;
            int fileClusters = 0, directoryClusters = 0;
            foreach (var entry in entries)
            {
                if (entry.Name.Length != 0 && (!snapshot.TryGetValue(entry.Name, out var old) ||
                    !live.TryGetValue(entry.Name, out var current) || old.Name != entry.Name || current.Name != entry.Name ||
                    old.Directory != entry.Directory || current.Directory != entry.Directory ||
                    old.Size != entry.Size || current.Size != entry.Size)) return false;
                if (entry.Directory)
                {
                    foreach (int n in entry.Chain) { if (!directories.ContainsKey(n)) return false; directoryClusters++; }
                    continue;
                }
                for (int i = 0; i < entry.Chain.Count; i++)
                {
                    int n = entry.Chain[i]; long position = (long)i * ClusterSize;
                    int count = (int)Math.Clamp((long)entry.Size - position, 0, ClusterSize);
                    if (!sources.TryGetValue(n, out var source) || source.Name != entry.Name ||
                        source.Position != position || source.Count != count) return false;
                    if (dirtyClusters.ContainsKey(n) && (live[entry.Name].Attributes & FileAttributes.ReadOnly) != 0) return false;
                    fileClusters++;
                }
            }
            if (fileClusters != sources.Count || directoryClusters != directories.Count) return false;
            CloseRead();
            foreach (var entry in entries)
            {
                if (entry.Directory) continue;
                string full = Path.Combine(path, entry.Name);
                bool dirty = entry.Chain.Any(n => dirtyClusters.ContainsKey(n));
                if (dirty)
                {
                    using (var output = new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        foreach (int n in entry.Chain)
                        {
                            if (!dirtyClusters.TryGetValue(n, out long record)) continue;
                            var source = sources[n];
                            scratch!.Position = record; scratch.ReadExactly(clusterBuffer.AsSpan(0, source.Count));
                            output.Position = source.Position; output.Write(clusterBuffer, 0, source.Count);
                        }
                        output.Flush(durable);
                    }
                }
                if (dirty || MetadataChanged(entry, live[entry.Name])) ApplyMetadata(full, entry);
            }
            foreach (var entry in entries.AsEnumerable().Reverse())
                if (entry.Directory && entry.Name.Length != 0 && MetadataChanged(entry, live[entry.Name]))
                    ApplyMetadata(Path.Combine(path, entry.Name), entry);
            // Do not release scratch data until all writes have succeeded.
            foreach (var pair in directories)
                if (dirtyClusters.TryGetValue(pair.Key, out long record))
                { scratch!.Position = record; scratch.ReadExactly(pair.Value); }
            foreach (int n in directories.Keys.Concat(sources.Keys))
                if (dirtyClusters.Remove(n, out long record)) freeScratch.Push(record);
            snapshot = ScanHost(); prepared = null; changed = false;
            return true;
        }
        private static bool MetadataChanged(Entry entry, HostEntry current) =>
            Attributes(current.Attributes, entry.Directory) != (entry.Attributes & 0x37) ||
            Timestamp(current.Created) != entry.Created || Timestamp(current.Write) != entry.Modified ||
            Timestamp(current.Accessed) != entry.Accessed;
        internal bool Utility => letter is "X" or "Y" or "Z";
        internal void Commit(bool durable)
        {
            if (prepared == null) return;
            var entries = prepared;
            if (CommitExisting(entries, durable)) { SaveGeometry(durable); return; }
            // Build an entire new namespace before replacing any old host file. Unchanged
            // writable files are hard-linked on Windows; changed/renamed files are streamed.
            if (Directory.Exists(staging) || Directory.Exists(backup) || File.Exists(staging) || File.Exists(backup))
                throw new IOException("Xbox HDD staging or backup already exists: " + path);
            Directory.CreateDirectory(staging);
            var nextDirectories = new Dictionary<int, byte[]>();
            var nextSources = new Dictionary<int, (string Name, long Position, int Count)>();
            bool moved = false, published = false;
            try
            {
                foreach (var entry in entries)
                {
                    string dest = Path.Combine(staging, entry.Name);
                    if (entry.Directory)
                    {
                        Directory.CreateDirectory(dest);
                        foreach (int n in entry.Chain) { byte[] data = new byte[ClusterSize]; ReadCluster(n, 0, data); nextDirectories.Add(n, data); }
                        continue;
                    }
                    bool unchanged = Unchanged(entry);
                    bool linked = unchanged && OperatingSystem.IsWindows() && (entry.Attributes & 1) == 0 &&
                        CreateHardLink(dest, Path.Combine(path, snapshot[entry.Name].Name), 0) != 0;
                    if (!linked)
                    {
                        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            long left = entry.Size;
                            foreach (int n in entry.Chain)
                            {
                                int count = (int)Math.Min(left, ClusterSize); if (count == 0) break;
                                ReadCluster(n, 0, clusterBuffer.AsSpan(0, count)); output.Write(clusterBuffer, 0, count); left -= count;
                            }
                            output.Flush(durable);
                        }
                        ApplyMetadata(dest, entry);
                    }
                    for (int i = 0; i < entry.Chain.Count; i++)
                    {
                        long pos = (long)i * ClusterSize; int count = (int)Math.Clamp((long)entry.Size - pos, 0, ClusterSize);
                        nextSources.Add(entry.Chain[i], (entry.Name, pos, count));
                    }
                }
                foreach (var entry in entries.AsEnumerable().Reverse())
                    if (entry.Directory && entry.Name.Length != 0) ApplyMetadata(Path.Combine(staging, entry.Name), entry);
                // A guest may temporarily unlink an allocated chain, flush, then
                // link it under a new directory entry. Keep such data until remapped.
                foreach (int n in directories.Keys.Concat(sources.Keys))
                    if (!nextDirectories.ContainsKey(n) && !nextSources.ContainsKey(n) && Fat(n) != 0)
                        PreserveCluster(n);
                CloseRead();
                CheckLink(path);
                Directory.Move(path, backup); moved = true;
                Directory.Move(staging, path); published = true;
            }
            catch
            {
                if (moved && !published && !Directory.Exists(path)) Directory.Move(backup, path);
                if (!published && Directory.Exists(staging)) DeleteTree(staging);
                throw;
            }
            // Only discard scratch clusters after the host transaction has been published.
            directories.Clear(); foreach (var pair in nextDirectories) directories.Add(pair.Key, pair.Value);
            sources.Clear(); foreach (var pair in nextSources) sources.Add(pair.Key, pair.Value);
            foreach (int n in nextDirectories.Keys.Concat(nextSources.Keys))
                if (dirtyClusters.Remove(n, out long record)) freeScratch.Push(record);
            snapshot = ScanHost(); prepared = null; changed = false;
            DeleteTree(backup);
            SaveGeometry(durable);
        }
        private void SaveGeometry(bool durable)
        {
            bool exists = File.Exists(geometryPath);
            if (ClusterSize == DefaultClusterSize) { if (exists) { CheckLink(geometryPath); File.Delete(geometryPath); } return; }
            if (exists) { CheckLink(geometryPath); if (File.ReadAllText(geometryPath).Trim() == ClusterSize.ToString()) return; }
            string temp = geometryPath + ".new";
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            { output.Write(System.Text.Encoding.ASCII.GetBytes(ClusterSize.ToString())); output.Flush(durable); }
            File.Move(temp, geometryPath, true);
        }
        internal void SkipLegacyState(BinaryReader r, int version)
        {
            // Legacy snapshots always used the 16 KiB layout.
            int fatEntries = checked((int)(Size / DefaultClusterSize + 1)), width = fatEntries < 0xFFF0 ? 2 : 4;
            int start = HeaderSize + ((fatEntries * width + 4095) & ~4095), clusters = (int)((Size - start) / DefaultClusterSize);
            SkipBytes(r, (long)start + (Size - start - (long)clusters * DefaultClusterSize) + sizeof(int) + sizeof(byte));
            int count = LegacyCount(r, clusters);
            for (int i = 0; i < count; i++)
            {
                SkipBytes(r, sizeof(int)); // cluster number
                SkipString(r);            // obsolete host filename
                SkipBytes(r, sizeof(long) + sizeof(int));
            }
            if (version >= 6)
            {
                int versions = LegacyCount(r, count);
                for (int i = 0; i < versions; i++) { SkipString(r); SkipString(r); }
            }
            int directories = LegacyCount(r, clusters);
            SkipBytes(r, (long)directories * (sizeof(int) + DefaultClusterSize));
            int dirty = LegacyCount(r, clusters);
            SkipBytes(r, (long)dirty * (sizeof(int) + DefaultClusterSize));
        }
        private static int LegacyCount(BinaryReader r, int maximum)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > maximum) throw new InvalidDataException("Invalid legacy Xbox HDD record count.");
            return count;
        }
        public void Dispose() { CloseRead(); scratch?.Dispose(); }
    }
}
