using Microsoft.Win32.SafeHandles;

namespace PX86.XBOXEmulator.SaveStates;

// The game disc as a source of cache clusters. Titles copy whole files from the disc to the
// hard disk, so most clusters are on it already, at the same offset in one of its files.
internal sealed class DiscSource : IDisposable
{
    private const int SectorSize = 2048;
    private readonly SafeFileHandle image;
    private readonly (long Start, long Size)[] files; // largest first
    private readonly Dictionary<long, byte[]> firstSectors = new();
    private readonly byte[] sector = new byte[SectorSize], compared = new byte[0x10000];
    internal string Path { get; }
    internal long Length { get; }
    internal UInt128 Identity { get; }

    internal DiscSource(string path, UInt128 identity, List<(long Start, long Size)> files)
    {
        Path = path; Identity = identity;
        this.files = files.OrderByDescending(file => file.Size).ToArray();
        image = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(image);
    }
    internal void Read(long position, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int count = RandomAccess.Read(image, bytes, position);
            if (count == 0) throw new EndOfStreamException("Unexpected end of " + Path);
            bytes = bytes[count..]; position += count;
        }
    }
    internal bool Holds(long position, ReadOnlySpan<byte> data)
    {
        if (position < 0 || position > Length - data.Length) return false;
        Span<byte> bytes = compared.AsSpan(0, data.Length);
        Read(position, bytes);
        return data.SequenceEqual(bytes);
    }
    // Where a disc file starts that has this data at this offset; -1 when none has.
    internal long FindFile(ReadOnlySpan<byte> data, long offset)
    {
        ReadOnlySpan<byte> head = data[..Math.Min(data.Length, SectorSize)];
        foreach (var (start, size) in files)
        {
            if (size < offset + data.Length) break;
            if (start + size > Length) continue;
            byte[]? probe = sector;
            if (offset != 0) Read(start + offset, sector);
            else if (!firstSectors.TryGetValue(start, out probe))
            {
                probe = new byte[SectorSize];
                Read(start, probe.AsSpan(0, (int)Math.Min(size, SectorSize)));
                firstSectors.Add(start, probe);
            }
            if (head.SequenceEqual(probe.AsSpan(0, head.Length)) && Holds(start + offset, data)) return start;
        }
        return -1;
    }
    public void Dispose() => image.Dispose();
}
