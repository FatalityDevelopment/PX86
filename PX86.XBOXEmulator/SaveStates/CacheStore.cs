using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace PX86.XBOXEmulator.SaveStates;

// Clusters of the HDD cache partitions (X, Y, Z) the save states of one title
// depend on, stored once per distinct content beside the slots. Cache.<n>.bin
// holds the clusters; Cache.idx holds n, then one 32-byte record per cluster
// (hash, position, length), appended only after the cluster itself. A state
// names its clusters by hash. Replacing the index switches both at once.
internal sealed class CacheStore : IDisposable
{
    internal sealed class Chunk
    {
        internal CacheStore Store = null!;
        internal UInt128 Hash;
        internal long Position;
        internal int Length;
    }
    private const int RecordSize = 32;
    private const long CompactSlack = 256L << 20;
    private readonly string indexPath;
    private string dataPath;
    private long generation;
    internal string Folder { get; }
    private readonly Dictionary<UInt128, Chunk> chunks = new();
    private readonly List<Chunk> added = new();
    private readonly byte[] pending = new byte[4 << 20];
    private int pendingBytes;
    private SafeFileHandle data;
    private long length;

    internal CacheStore(string folder)
    {
        Folder = folder;
        indexPath = Path.Combine(folder, "Cache.idx");
        byte[] index = File.Exists(indexPath) ? File.ReadAllBytes(indexPath) : [];
        if (index.Length >= RecordSize) generation = MemoryMarshal.Read<long>(index);
        dataPath = DataPath(generation);
        foreach (string file in Directory.EnumerateFiles(folder, "Cache.*.bin"))
            if (!string.Equals(Path.GetFileName(file), Path.GetFileName(dataPath), StringComparison.OrdinalIgnoreCase)) File.Delete(file);
        data = Open();
        length = RandomAccess.GetLength(data);
        for (int at = RecordSize; at + RecordSize <= index.Length; at += RecordSize)
        {
            var record = index.AsSpan(at, RecordSize);
            var chunk = new Chunk { Store = this, Hash = MemoryMarshal.Read<UInt128>(record),
                Position = MemoryMarshal.Read<long>(record[16..]), Length = MemoryMarshal.Read<int>(record[24..]) };
            if (chunk.Position >= 0 && chunk.Length > 0 && chunk.Position + chunk.Length <= length) chunks[chunk.Hash] = chunk;
        }
    }
    private string DataPath(long n) => Path.Combine(Folder, $"Cache.{n}.bin");
    private SafeFileHandle Open() => File.OpenHandle(dataPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.RandomAccess);

    internal Chunk? Find(UInt128 hash) => chunks.GetValueOrDefault(hash);
    internal Chunk Add(ReadOnlySpan<byte> bytes)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        UInt128 hash = MemoryMarshal.Read<UInt128>(digest);
        if (chunks.TryGetValue(hash, out Chunk? known)) return known;
        if (pendingBytes + bytes.Length > pending.Length) WritePending();
        bytes.CopyTo(pending.AsSpan(pendingBytes));
        var chunk = new Chunk { Store = this, Hash = hash, Position = length + pendingBytes, Length = bytes.Length };
        pendingBytes += bytes.Length;
        chunks.Add(hash, chunk); added.Add(chunk);
        return chunk;
    }
    private void WritePending()
    {
        RandomAccess.Write(data, pending.AsSpan(0, pendingBytes), length);
        length += pendingBytes; pendingBytes = 0;
    }
    // Everything added so far is on disk and indexed.
    internal void Flush()
    {
        if (pendingBytes != 0) WritePending();
        if (added.Count == 0) return;
        using (var index = new FileStream(indexPath, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            if (index.Length == 0) WriteHeader(index, generation);
            WriteIndex(index, added);
        }
        added.Clear();
    }
    private static void WriteHeader(Stream index, long n)
    {
        Span<byte> record = stackalloc byte[RecordSize];
        record.Clear(); MemoryMarshal.Write(record, in n);
        index.Write(record);
    }
    private static void WriteIndex(Stream index, List<Chunk> list)
    {
        byte[] records = new byte[list.Count * RecordSize];
        for (int i = 0; i < list.Count; i++)
        {
            var record = records.AsSpan(i * RecordSize, RecordSize);
            MemoryMarshal.Write(record, in list[i].Hash); MemoryMarshal.Write(record[16..], in list[i].Position);
            MemoryMarshal.Write(record[24..], in list[i].Length);
        }
        index.Write(records);
    }
    internal void Read(Chunk chunk, int within, Span<byte> bytes)
    {
        if (within + bytes.Length > chunk.Length) throw new EndOfStreamException("Save state cache cluster is too short.");
        for (int done = 0; done < bytes.Length;)
        {
            int count = RandomAccess.Read(data, bytes[done..], chunk.Position + within + done);
            if (count == 0) throw new EndOfStreamException("Unexpected end of " + dataPath);
            done += count;
        }
    }
    // Drops clusters no remaining state or mounted partition names, once they
    // outweigh the live ones.
    internal void Compact(HashSet<UInt128> live)
    {
        long used = 0;
        var kept = new List<Chunk>();
        foreach (Chunk chunk in chunks.Values) if (live.Contains(chunk.Hash)) { kept.Add(chunk); used += chunk.Length; }
        if (length - used <= used + CompactSlack) return;
        kept.Sort((a, b) => a.Position.CompareTo(b.Position));
        string nextData = DataPath(generation + 1), nextIndex = indexPath + ".new";
        var positions = new long[kept.Count];
        long total = 0;
        using (var output = new FileStream(nextData, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            byte[] buffer = new byte[1 << 16];
            for (int i = 0; i < kept.Count; i++)
            {
                if (buffer.Length < kept[i].Length) buffer = new byte[kept[i].Length];
                Read(kept[i], 0, buffer.AsSpan(0, kept[i].Length));
                output.Write(buffer, 0, kept[i].Length);
                positions[i] = total; total += kept[i].Length;
            }
        }
        var moved = new List<Chunk>(kept.Count);
        for (int i = 0; i < kept.Count; i++) moved.Add(new Chunk { Hash = kept[i].Hash, Position = positions[i], Length = kept[i].Length });
        using (var index = new FileStream(nextIndex, FileMode.Create, FileAccess.Write, FileShare.None))
        { WriteHeader(index, generation + 1); WriteIndex(index, moved); index.Flush(true); }
        File.Move(nextIndex, indexPath, true);
        string old = dataPath;
        data.Dispose();
        generation++; dataPath = nextData; data = Open();
        chunks.Clear(); length = total;
        for (int i = 0; i < kept.Count; i++) { kept[i].Position = positions[i]; chunks.Add(kept[i].Hash, kept[i]); }
        File.Delete(old);
    }
    public void Dispose() => data.Dispose();

    // Stores left behind by titles whose last state was deleted.
    internal static void RemoveUnused(string states)
    {
        if (!Directory.Exists(states)) return;
        foreach (string folder in Directory.EnumerateDirectories(states))
        {
            if (!File.Exists(Path.Combine(folder, "Cache.idx")) || Directory.EnumerateFiles(folder, "*.sav").Any()) continue;
            try
            {
                foreach (string file in Directory.GetFiles(folder, "Cache.*.bin")) File.Delete(file);
                File.Delete(Path.Combine(folder, "Cache.idx"));
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
