using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace PX86.XBOXEmulator.SaveStates;

// Clusters of the HDD cache partitions (X, Y, Z) the save states of one title
// depend on, stored once per distinct content beside the slots. Cache.<n>.bin
// holds the clusters; Cache.idx holds n, then one 32-byte record per cluster
// (hash, position, length), appended only after the cluster itself. A state
// names its clusters by hash. Replacing the index switches both at once.
// A cluster that is on the game disc is not stored: its record has the position
// on the disc, inverted. The header names that disc.
internal sealed class CacheStore : IDisposable
{
    internal sealed class Chunk
    {
        internal CacheStore Store = null!;
        internal UInt128 Hash;
        internal long Position;
        internal int Length;
        internal bool OnDisc;
        internal bool Sought; // already looked for on the disc
    }
    private const int RecordSize = 32;
    private const long CompactSlack = 16L << 20;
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
    private DiscSource? disc;
    private long discLength;
    private UInt128 discIdentity;
    private bool headerWritten;

    internal CacheStore(string folder)
    {
        Folder = folder;
        indexPath = Path.Combine(folder, "Cache.idx");
        byte[] index = File.Exists(indexPath) ? File.ReadAllBytes(indexPath) : [];
        if (index.Length >= RecordSize)
        {
            generation = MemoryMarshal.Read<long>(index);
            discLength = MemoryMarshal.Read<long>(index.AsSpan(8));
            discIdentity = MemoryMarshal.Read<UInt128>(index.AsSpan(16));
            headerWritten = true;
        }
        dataPath = DataPath(generation);
        foreach (string file in Directory.EnumerateFiles(folder, "Cache.*.bin"))
            if (!string.Equals(Path.GetFileName(file), Path.GetFileName(dataPath), StringComparison.OrdinalIgnoreCase)) File.Delete(file);
        data = Open();
        length = RandomAccess.GetLength(data);
        for (int at = RecordSize; at + RecordSize <= index.Length; at += RecordSize)
        {
            var record = index.AsSpan(at, RecordSize);
            var chunk = new Chunk { Store = this, Hash = MemoryMarshal.Read<UInt128>(record),
                Position = MemoryMarshal.Read<long>(record[16..]), Length = MemoryMarshal.Read<int>(record[24..]),
                Sought = record[28] != 0 };
            if (chunk.Position < 0) { chunk.OnDisc = true; chunk.Position = ~chunk.Position; }
            if (chunk.Length > 0 && chunk.Position <= (chunk.OnDisc ? discLength : length) - chunk.Length) chunks[chunk.Hash] = chunk;
        }
    }
    // The disc in the drive. A store that already names another one never uses it.
    internal void UseDisc(DiscSource? next)
    {
        if (next == null) return;
        if (discLength == 0) { discLength = next.Length; discIdentity = next.Identity; headerWritten = false; }
        if (next.Length == discLength && next.Identity == discIdentity) disc = next;
    }
    internal DiscSource? Disc => disc;
    private string DataPath(long n) => Path.Combine(Folder, $"Cache.{n}.bin");
    private SafeFileHandle Open() => File.OpenHandle(dataPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.RandomAccess);

    internal Chunk? Find(UInt128 hash) => chunks.GetValueOrDefault(hash);
    // discPosition: where the disc has the same bytes, or -1.
    internal Chunk Add(ReadOnlySpan<byte> bytes, long discPosition)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        UInt128 hash = MemoryMarshal.Read<UInt128>(digest);
        if (chunks.TryGetValue(hash, out Chunk? known))
        {
            Settle(known, discPosition);
            return known;
        }
        if (discPosition >= 0)
        {
            var onDisc = new Chunk { Store = this, Hash = hash, Position = discPosition, Length = bytes.Length, OnDisc = true, Sought = true };
            chunks.Add(hash, onDisc); added.Add(onDisc);
            return onDisc;
        }
        if (pendingBytes + bytes.Length > pending.Length) WritePending();
        bytes.CopyTo(pending.AsSpan(pendingBytes));
        var chunk = new Chunk { Store = this, Hash = hash, Position = length + pendingBytes, Length = bytes.Length, Sought = disc != null };
        pendingBytes += bytes.Length;
        chunks.Add(hash, chunk); added.Add(chunk);
        return chunk;
    }
    // A stored cluster after a search of the disc: found there, its copy is no longer needed.
    internal void Settle(Chunk chunk, long discPosition)
    {
        if (chunk.OnDisc || discPosition < 0 && (chunk.Sought || disc == null)) return;
        chunk.Sought = true;
        if (discPosition >= 0) { chunk.OnDisc = true; chunk.Position = discPosition; }
        added.Add(chunk);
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
        using (var index = new FileStream(indexPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
        {
            if (!headerWritten || index.Length < RecordSize) WriteHeader(index, generation);
            index.Position = index.Length / RecordSize * RecordSize;
            WriteIndex(index, added);
            headerWritten = true;
        }
        added.Clear();
    }
    private void WriteHeader(Stream index, long n)
    {
        Span<byte> record = stackalloc byte[RecordSize];
        MemoryMarshal.Write(record, in n); MemoryMarshal.Write(record[8..], in discLength); MemoryMarshal.Write(record[16..], in discIdentity);
        index.Write(record);
    }
    private static void WriteIndex(Stream index, List<Chunk> list)
    {
        byte[] records = new byte[list.Count * RecordSize];
        for (int i = 0; i < list.Count; i++)
        {
            var record = records.AsSpan(i * RecordSize, RecordSize);
            long position = list[i].OnDisc ? ~list[i].Position : list[i].Position;
            MemoryMarshal.Write(record, in list[i].Hash); MemoryMarshal.Write(record[16..], in position);
            MemoryMarshal.Write(record[24..], in list[i].Length);
            record[28] = list[i].Sought ? (byte)1 : (byte)0;
        }
        index.Write(records);
    }
    internal void Read(Chunk chunk, int within, Span<byte> bytes)
    {
        if (within + bytes.Length > chunk.Length) throw new EndOfStreamException("Save state cache cluster is too short.");
        if (chunk.OnDisc)
        {
            if (disc == null) throw new IOException("The game disc of the save state's Xbox cache data is not in the drive.");
            disc.Read(chunk.Position + within, bytes);
            return;
        }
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
        foreach (Chunk chunk in chunks.Values) if (live.Contains(chunk.Hash)) { kept.Add(chunk); if (!chunk.OnDisc) used += chunk.Length; }
        if (length - used <= used / 4 + CompactSlack) return;
        kept.Sort((a, b) => a.Position.CompareTo(b.Position));
        string nextData = DataPath(generation + 1), nextIndex = indexPath + ".new";
        var positions = new long[kept.Count];
        long total = 0;
        using (var output = new FileStream(nextData, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            byte[] buffer = new byte[1 << 16];
            for (int i = 0; i < kept.Count; i++)
            {
                if (kept[i].OnDisc) { positions[i] = kept[i].Position; continue; }
                if (buffer.Length < kept[i].Length) buffer = new byte[kept[i].Length];
                Read(kept[i], 0, buffer.AsSpan(0, kept[i].Length));
                output.Write(buffer, 0, kept[i].Length);
                positions[i] = total; total += kept[i].Length;
            }
        }
        var moved = new List<Chunk>(kept.Count);
        for (int i = 0; i < kept.Count; i++) moved.Add(new Chunk { Hash = kept[i].Hash, Position = positions[i], Length = kept[i].Length,
            OnDisc = kept[i].OnDisc, Sought = kept[i].Sought });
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
