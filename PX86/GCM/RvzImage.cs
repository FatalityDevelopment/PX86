using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VendoredZSTD;

namespace PX86
{
    // An RVZ holds a disc in groups, each compressed by itself. The filler between the files
    // is kept as the seed of the generator that made it.
    internal sealed class RvzImage : IDisposable
    {
        internal const int DiscHeaderOffset = 0x58;
        private const int SectorBytes = 0x8000;
        private const int SeedWords = 17;
        private const int FillerWords = 521;
        private const int FillerBytes = FillerWords * 4;
        private const int FillerLag = 32;

        private readonly record struct Area(long Start, long End, uint Group, uint Groups);
        private readonly record struct Group(long Offset, int Size, bool Compressed, int Packed);

        private sealed class CachedGroup
        {
            public long Start = -1;
            public long Used;
            public byte[] Data = [];
        }

        private readonly FileStream file;
        private readonly Decompressor decompressor = new();
        private readonly byte[] discHeader = new byte[0x80];
        private readonly bool compression;
        private readonly int groupBytes;
        private readonly Area[] areas;
        private readonly Group[] groups;
        private readonly CachedGroup[] cache = new CachedGroup[4];
        private readonly byte[] stored;
        private readonly byte[] unpacked;
        private readonly uint[] filler = new uint[FillerWords];
        private int fillerPosition;
        private long uses;
        public readonly long Length;

        public RvzImage(string path)
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                byte[] head = new byte[0x48];
                ReadFile(0, head);
                if (!head.AsSpan(0, 4).SequenceEqual("RVZ\u0001"u8))
                    throw new InvalidDataException("The file is not an RVZ image.");
                if (U32(head, 8) > 0x01000000)
                    throw new InvalidDataException("The RVZ image needs a newer reader.");
                int size = (int)U32(head, 12);
                if (size is < 0xD5 or > 0x1000) throw new InvalidDataException("Invalid RVZ header.");
                byte[] disc = new byte[size];
                ReadFile(0x48, disc);
                if (!SHA1.HashData(disc).AsSpan().SequenceEqual(head.AsSpan(16, 20)))
                    throw new InvalidDataException("The RVZ header is damaged.");
                Length = (long)U64(head, 36);
                if (U32(disc, 0) != 1) throw new InvalidDataException("The RVZ image is not a GameCube disc.");
                compression = U32(disc, 4) switch
                {
                    0 => false,
                    5 => true,
                    1 => throw new InvalidDataException("RVZ images with Purge compression are not supported."),
                    2 => throw new InvalidDataException("RVZ images with bzip2 compression are not supported."),
                    3 or 4 => throw new InvalidDataException("RVZ images with LZMA compression are not supported."),
                    _ => throw new InvalidDataException("Unknown RVZ compression.")
                };
                groupBytes = (int)U32(disc, 12);
                if (groupBytes < SectorBytes || groupBytes > 1 << 26 || groupBytes % SectorBytes != 0)
                    throw new InvalidDataException("Invalid RVZ group size.");
                disc.AsSpan(16, discHeader.Length).CopyTo(discHeader);

                byte[] table = ReadTable((long)U64(disc, 0xB8), U32(disc, 0xC0), U32(disc, 0xB4), 24);
                areas = new Area[table.Length / 24];
                for (int i = 0; i < areas.Length; i++)
                {
                    int at = i * 24;
                    long start = (long)U64(table, at), end = checked(start + (long)U64(table, at + 8));
                    // The first area counts from the end of the disc header.
                    areas[i] = new Area(start - start % SectorBytes, end, U32(table, at + 16), U32(table, at + 20));
                }
                table = ReadTable((long)U64(disc, 0xC8), U32(disc, 0xD0), U32(disc, 0xC4), 12);
                groups = new Group[table.Length / 12];
                int largestStored = 0, largestPacked = 0;
                for (int i = 0; i < groups.Length; i++)
                {
                    int at = i * 12;
                    uint bytes = U32(table, at + 4);
                    Group group = new((long)U32(table, at) << 2, (int)(bytes & 0x7FFFFFFF), (bytes >> 31) != 0, (int)U32(table, at + 8));
                    if (group.Offset + group.Size > file.Length || group.Packed < 0)
                        throw new InvalidDataException("Invalid RVZ group table.");
                    largestStored = Math.Max(largestStored, group.Size);
                    largestPacked = Math.Max(largestPacked, group.Packed);
                    groups[i] = group;
                }
                foreach (Area area in areas)
                    if (area.Start < 0 || area.End < area.Start || area.End > Length || (ulong)area.Group + area.Groups > (ulong)groups.Length ||
                        (area.End - area.Start + groupBytes - 1) / groupBytes > area.Groups)
                        throw new InvalidDataException("Invalid RVZ data table.");
                stored = new byte[largestStored];
                unpacked = new byte[largestPacked];
                for (int i = 0; i < cache.Length; i++) cache[i] = new CachedGroup { Data = new byte[groupBytes] };
            }
            catch (Exception error)
            {
                Dispose();
                if (error is ZstdException or OverflowException) throw new InvalidDataException("The RVZ image is damaged.", error);
                throw;
            }
        }

        public void Read(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset > Length || destination.Length > Length - offset)
                throw new EndOfStreamException("GameCube disc read exceeds the image.");
            lock (cache)
            {
                while (destination.Length > 0)
                {
                    int count = ReadPart(offset, destination);
                    destination = destination[count..];
                    offset += count;
                }
            }
        }

        private int ReadPart(long offset, Span<byte> destination)
        {
            if (offset < discHeader.Length)
            {
                int count = (int)Math.Min(discHeader.Length - offset, destination.Length);
                discHeader.AsSpan((int)offset, count).CopyTo(destination);
                return count;
            }
            long next = Length;
            foreach (Area area in areas)
            {
                if (offset >= area.End) continue;
                if (offset < area.Start)
                {
                    next = Math.Min(next, area.Start);
                    continue;
                }
                long index = (offset - area.Start) / groupBytes;
                long start = area.Start + index * groupBytes;
                int length = (int)Math.Min(groupBytes, area.End - start);
                byte[] data = Load(groups[area.Group + index], start, length);
                int from = (int)(offset - start), count = Math.Min(length - from, destination.Length);
                data.AsSpan(from, count).CopyTo(destination);
                return count;
            }
            int gap = (int)Math.Min(next - offset, destination.Length);
            destination[..gap].Clear();
            return gap;
        }

        private byte[] Load(Group group, long start, int length)
        {
            CachedGroup oldest = cache[0];
            foreach (CachedGroup entry in cache)
            {
                if (entry.Start == start)
                {
                    entry.Used = ++uses;
                    return entry.Data;
                }
                if (entry.Used < oldest.Used) oldest = entry;
            }
            oldest.Start = -1;
            Span<byte> output = oldest.Data.AsSpan(0, length);
            if (group.Size == 0)
                output.Clear();
            else
            {
                Span<byte> raw = stored.AsSpan(0, group.Size);
                ReadFile(group.Offset, raw);
                try
                {
                    if (group.Packed == 0)
                    {
                        if (group.Compressed) Expect(decompressor.Unwrap(raw, output), length);
                        else raw[..length].CopyTo(output);
                    }
                    else
                    {
                        if (group.Compressed)
                        {
                            Expect(decompressor.Unwrap(raw, unpacked.AsSpan(0, group.Packed)), group.Packed);
                            raw = unpacked.AsSpan(0, group.Packed);
                        }
                        Unpack(raw, output, start);
                    }
                }
                catch (Exception error) when (error is ZstdException or ArgumentOutOfRangeException)
                {
                    throw new InvalidDataException("The RVZ image is damaged.", error);
                }
            }
            oldest.Start = start;
            oldest.Used = ++uses;
            return oldest.Data;
        }

        private static void Expect(int actual, int expected)
        {
            if (actual != expected) throw new InvalidDataException("The RVZ image is damaged.");
        }

        private void Unpack(ReadOnlySpan<byte> source, Span<byte> output, long offset)
        {
            while (output.Length > 0)
            {
                uint size = BinaryPrimitives.ReadUInt32BigEndian(source);
                source = source[4..];
                Span<byte> part = output[..(int)(size & 0x7FFFFFFF)];
                if ((size >> 31) == 0)
                {
                    source[..part.Length].CopyTo(part);
                    source = source[part.Length..];
                }
                else
                {
                    SeedFiller(source[..(SeedWords * 4)], (int)(offset % SectorBytes));
                    source = source[(SeedWords * 4)..];
                    Fill(part);
                }
                output = output[part.Length..];
                offset += part.Length;
            }
        }

        // The filler of a sector is a lagged Fibonacci sequence. It gives bits 24-31, 18-25, 8-15 and 0-7
        // of each word.
        private void SeedFiller(ReadOnlySpan<byte> seed, int skip)
        {
            for (int i = 0; i < SeedWords; i++) filler[i] = BinaryPrimitives.ReadUInt32BigEndian(seed[(i * 4)..]);
            for (int i = SeedWords; i < FillerWords; i++)
                filler[i] = (filler[i - 17] << 23) ^ (filler[i - 16] >> 9) ^ filler[i - 1];
            for (int i = 0; i < FillerWords; i++)
                filler[i] = BinaryPrimitives.ReverseEndianness((filler[i] & 0xFF00FFFF) | ((filler[i] >> 2) & 0x00FF0000));
            for (int i = 0; i < 4; i++) StepFiller();
            for (; skip >= FillerBytes; skip -= FillerBytes) StepFiller();
            fillerPosition = skip;
        }

        private void StepFiller()
        {
            for (int i = 0; i < FillerLag; i++) filler[i] ^= filler[i + FillerWords - FillerLag];
            for (int i = FillerLag; i < FillerWords; i++) filler[i] ^= filler[i - FillerLag];
        }

        private void Fill(Span<byte> part)
        {
            while (part.Length > 0)
            {
                if (fillerPosition == FillerBytes)
                {
                    StepFiller();
                    fillerPosition = 0;
                }
                int count = Math.Min(part.Length, FillerBytes - fillerPosition);
                MemoryMarshal.AsBytes(filler.AsSpan()).Slice(fillerPosition, count).CopyTo(part);
                fillerPosition += count;
                part = part[count..];
            }
        }

        private byte[] ReadTable(long offset, uint size, uint entries, int entryBytes)
        {
            if (offset < 0 || offset + size > file.Length || entries > (1u << 26) / (uint)entryBytes)
                throw new InvalidDataException("Invalid RVZ table.");
            byte[] data = new byte[size], table = new byte[entries * entryBytes];
            ReadFile(offset, data);
            if (compression) Expect(decompressor.Unwrap(data, table.AsSpan()), table.Length);
            else data.AsSpan(0, table.Length).CopyTo(table);
            return table;
        }

        private void ReadFile(long offset, Span<byte> destination)
        {
            while (destination.Length > 0)
            {
                int read = RandomAccess.Read(file.SafeFileHandle, destination, offset);
                if (read == 0) throw new EndOfStreamException("The RVZ image is incomplete.");
                destination = destination[read..];
                offset += read;
            }
        }

        private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
        private static ulong U64(byte[] data, int offset) => BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset));

        public void Dispose()
        {
            file.Dispose();
            decompressor.Dispose();
        }
    }
}
