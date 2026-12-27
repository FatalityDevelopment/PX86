using System.Buffers.Binary;
using System.Numerics;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// A search for a number whose size is not known: the same scan for each size it may have, over one
// copy of the memory. Where the same value is found in several sizes, the widest one is the result.
internal static partial class Cdp
{
    private static readonly V1.ScanValueType[]
        SmallNumbers = [V1.ScanValueType.U8, V1.ScanValueType.U16, V1.ScanValueType.U32, V1.ScanValueType.F32],
        LargeNumbers = [V1.ScanValueType.U64, V1.ScanValueType.F32];

    // Whole is missing for a number with a fraction.
    internal sealed record Number(BigInteger? Whole, double Real);

    // The results of one region in order: Bits by size (1, 2, 4, 8 bytes), or At and Widths.
    private sealed record Rows(int Count, uint[]?[]? Bits, int[]? At, byte[]? Widths);

    internal static void BeginAnySize(IReadOnlyCollection<V1.AddressRange> ranges, bool? bigEndian, bool aligned, V1.ScanComparison how, Number? value, Number? to)
    {
        if (how is >= V1.ScanComparison.Changed and <= V1.ScanComparison.DecreasedBy) throw RpcError.Invalid("A first scan has no values before it to compare with");
        lock (searchLock)
        {
            var next = CdpContext.Locked(CancellationToken.None, () =>
            {
                var context = CdpContext.Active();
                var regions = Regions(context, ranges, MostSearchBytes);
                return new MemorySearch
                {
                    Owner = Owner.Of(context), Regions = regions, Type = V1.ScanValueType.Unspecified, Width = 0, Aligned = aligned,
                    Sizes = IsLarge(value) || IsLarge(to) ? LargeNumbers : SmallNumbers,
                    BigEndian = regions.Select(r => bigEndian ?? IsBigEndian(context.Target, r.Space)).ToArray()
                };
            });
            search = null;
            next.Scans.Add(ScanSizes(next, null, how, value, to));
            next.Count = 1;
            search = next;
            DropWithGame();
        }

        static bool IsLarge(Number? number) => number?.Whole is { } whole && (whole > uint.MaxValue || whole < int.MinValue);
    }

    internal static void ContinueAnySize(V1.ScanComparison how, Number? value, Number? to)
    {
        lock (searchLock)
        {
            var now = CurrentSearch();
            if (now.Sizes == null) throw RpcError.Unavailable("This search is of one size");
            now.Scans.Add(ScanSizes(now, now.Scans[^1], how, value, to));
            now.Count++;
            DropOldScans(now);
        }
    }

    // searchLock held.
    private static Scan ScanSizes(MemorySearch now, Scan? last, V1.ScanComparison how, Number? value, Number? to)
    {
        if (value?.Real < 0 || to?.Real < 0) now.Signed = true;
        int sizes = now.Sizes!.Length;
        var compare = new (V1.ScanValueType Type, V1.ScanComparison How, byte[] A, byte[] B)?[sizes];
        for (int s = 0; s < sizes; s++) compare[s] = CompareAs(now.Sizes[s], now.Signed, how, value, to);
        var parts = new Found[sizes * now.Regions.Length];
        var rows = new Rows[now.Regions.Length];
        for (int region = 0; region < rows.Length; region++)
        {
            MemoryImage? image = null;
            for (int s = 0; s < sizes; s++)
            {
                ref Found part = ref parts[region * sizes + s];
                Found? before = last?.Parts[region * sizes + s];
                int width = WidthOf(now.Sizes[s]);
                if (compare[s] is not { } by || before?.Count == 0) part = new Found(0, null, null, [], []);
                else if (before is { At: not null }) part = NarrowFew(now, by.Type, width, region, before, by.How, by.A, by.B, CancellationToken.None);
                else
                {
                    image ??= CopyMemory(now.Owner, [now.Regions[region]], CancellationToken.None)[0];
                    uint[] bits;
                    if (before != null) bits = (uint[])before.Bits!.Clone();
                    else Array.Fill(bits = new uint[(image.Region.Length + 31) / 32], ~0u);
                    part = Narrow(now, by.Type, width, region, image, (before?.Image ?? image).Data, bits, by.How, by.A, by.B);
                }
            }
            rows[region] = RowsOf(now, region, parts.AsSpan(region * sizes, sizes));
        }
        return new Scan(parts) { Rows = rows };
    }

    // A comparison as one size makes it. Null: no value of that size passes.
    private static (V1.ScanValueType, V1.ScanComparison, byte[], byte[])? CompareAs(V1.ScanValueType type, bool signed, V1.ScanComparison how, Number? value, Number? to)
    {
        if (type != V1.ScanValueType.F32 && signed) type = type + (V1.ScanValueType.I8 - V1.ScanValueType.U8);
        bool valued = how is <= V1.ScanComparison.Between or V1.ScanComparison.IncreasedBy or V1.ScanComparison.DecreasedBy;
        if (!valued) return (type, how, [], []);
        if (value == null || how == V1.ScanComparison.Between && to == null) throw RpcError.Invalid("This comparison needs a value");
        if (type == V1.ScanValueType.F32)
        {
            return (type, how, Single(value), to == null ? [] : Single(to));
            static byte[] Single(Number number) { byte[] bytes = new byte[8]; BinaryPrimitives.WriteSingleLittleEndian(bytes, (float)number.Real); return bytes; }
        }

        int bits = WidthOf(type) * 8;
        BigInteger least = signed ? -(BigInteger.One << bits - 1) : 0, most = (BigInteger.One << (signed ? bits - 1 : bits)) - 1;
        var all = (type, V1.ScanComparison.Unknown, Array.Empty<byte>(), Array.Empty<byte>());
        BigInteger a, b;
        switch (how)
        {
            case V1.ScanComparison.Equal: return value.Whole is { } same && Fits(same) ? (type, how, Bytes(same), []) : null;
            case V1.ScanComparison.NotEqual: return value.Whole is { } other && Fits(other) ? (type, how, Bytes(other), []) : all;
            case V1.ScanComparison.Greater:
                a = value.Whole ?? new BigInteger(Math.Floor(value.Real));
                return a >= most ? null : a < least ? all : (type, how, Bytes(a), []);
            case V1.ScanComparison.Less:
                a = value.Whole ?? new BigInteger(Math.Ceiling(value.Real));
                return a <= least ? null : a > most ? all : (type, how, Bytes(a), []);
            case V1.ScanComparison.Between:
                var (low, high) = value.Real <= to!.Real ? (value, to) : (to, value);
                a = BigInteger.Max(low.Whole ?? new BigInteger(Math.Ceiling(low.Real)), least);
                b = BigInteger.Min(high.Whole ?? new BigInteger(Math.Floor(high.Real)), most);
                return a > b ? null : (type, how, Bytes(a), Bytes(b));
            default: // by an amount, either way
                return value.Whole is { } by && BigInteger.Abs(by) < BigInteger.One << bits ? (type, how, Bytes(by), []) : null;
        }

        bool Fits(BigInteger number) => number >= least && number <= most;
        byte[] Bytes(BigInteger number)
        {
            byte[] bytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, (ulong)(number & ulong.MaxValue));
            bytes.AsSpan(bits / 8).Clear();
            return bytes;
        }
    }

    private static Rows RowsOf(MemorySearch now, int region, ReadOnlySpan<Found> parts)
    {
        int words = (now.Regions[region].Length + 31) / 32;
        var found = new uint[]?[4];
        for (int s = 0; s < parts.Length; s++)
        {
            if (parts[s].Count == 0) continue;
            uint[] bits = found[BitOperations.Log2((uint)WidthOf(now.Sizes![s]))] ??= new uint[words];
            if (parts[s].Bits is { } from) for (int i = 0; i < words; i++) bits[i] |= from[i];
            else foreach (int at in parts[s].At!) bits[at >> 5] |= 1u << at;
        }
        // The narrower value that is the low part of a wider one: at its address, or at its end.
        for (int size = 0; size < 4; size++)
            for (int wider = size + 1; wider < 4 && found[size] is { } bits; wider++)
            {
                if (found[wider] is not { } over) continue;
                int shift = now.BigEndian[region] ? (1 << wider) - (1 << size) : 0;
                if (shift == 0) for (int i = 0; i < words; i++) bits[i] &= ~over[i];
                else for (int i = 0; i < words; i++) bits[i] &= ~(over[i] << shift | (i == 0 ? 0 : over[i - 1] >> 32 - shift));
            }
        long count = 0;
        foreach (uint[]? bits in found) if (bits != null) foreach (uint word in bits) count += BitOperations.PopCount(word);
        var rows = new Rows((int)Math.Min(count, int.MaxValue), found, null, null);
        if (count * 5 > words * 4L) return rows;
        var few = TakeRows(rows, 0, (int)count);
        return new Rows((int)count, null, few.ConvertAll(r => r.At).ToArray(), few.ConvertAll(r => (byte)r.Width).ToArray());
    }

    private static List<(int At, int Width)> TakeRows(Rows rows, int skip, int count)
    {
        List<(int, int)> taken = new(count);
        if (rows.At != null)
        {
            for (int i = skip; i < skip + count; i++) taken.Add((rows.At[i], rows.Widths![i]));
            return taken;
        }
        uint[]?[] bits = rows.Bits!;
        int words = bits.Max(b => b?.Length ?? 0);
        for (int i = 0; i < words && taken.Count < count; i++)
        {
            uint any = 0;
            int here = 0;
            foreach (uint[]? size in bits) if (size != null) { any |= size[i]; here += BitOperations.PopCount(size[i]); }
            if (skip >= here) { skip -= here; continue; }
            for (; any != 0; any &= any - 1)
                for (int size = 3; size >= 0; size--)
                {
                    int bit = BitOperations.TrailingZeroCount(any);
                    if (bits[size] == null || (bits[size]![i] >> bit & 1) == 0) continue;
                    if (skip > 0) skip--;
                    else if (taken.Count < count) taken.Add((i * 32 + bit, 1 << size));
                }
        }
        return taken;
    }

    // searchLock held. Types: what each result is as.
    private static V1.SearchResultsReply AnySizeResults(MemorySearch now, ulong skip, int left, List<V1.ScanValueType>? types)
    {
        Scan scan = now.Scans[^1];
        var reply = new V1.SearchResultsReply { Total = (ulong)scan.Count };
        int sizes = now.Sizes!.Length;
        for (int region = 0; region < now.Regions.Length && left > 0; region++)
        {
            Rows rows = scan.Rows![region];
            if (skip >= (ulong)rows.Count) { skip -= (ulong)rows.Count; continue; }
            var taken = TakeRows(rows, (int)skip, Math.Min(left, rows.Count - (int)skip));
            skip = 0;
            left -= taken.Count;
            var values = new byte[]?[taken.Count];
            for (int width = 1; width <= 8; width *= 2)
            {
                int[] of = Enumerable.Range(0, taken.Count).Where(i => taken[i].Width == width).ToArray();
                if (of.Length == 0) continue;
                var (read, readable) = ReadValues(now.Owner, now.Regions[region], Array.ConvertAll(of, i => taken[i].At), width, CancellationToken.None);
                for (int n = 0; n < of.Length; n++) if (readable[n]) values[of[n]] = read.AsSpan(n * width, width).ToArray();
            }
            for (int n = 0; n < taken.Count; n++)
            {
                var (at, width) = taken[n];
                byte[]? before = null;
                V1.ScanValueType type = default;
                for (int s = 0; s < sizes; s++)
                {
                    if (WidthOf(now.Sizes[s]) != width) continue;
                    Found part = scan.Parts[region * sizes + s];
                    int index = part.At == null ? at : Array.BinarySearch(part.At, at);
                    if (part.At == null ? (part.Bits![at >> 5] >> at & 1) == 0 : index < 0) continue;
                    byte[] value = (part.At == null ? part.Image!.Data.AsSpan(at, width) : part.Values.AsSpan(index * width, width)).ToArray();
                    if (before != null && !(now.Sizes[s] == V1.ScanValueType.F32 && ReadsAsFloat(value))) continue;
                    (before, type) = (value, now.Sizes[s]);
                }
                types?.Add(now.Signed && type != V1.ScanValueType.F32 ? type + (V1.ScanValueType.I8 - V1.ScanValueType.U8) : type);
                reply.Results.Add(new V1.SearchResult
                {
                    Address = new V1.Address { Space = now.Owner.Target.Spaces[now.Regions[region].Space].Id, Address_ = now.Regions[region].Address + (uint)at },
                    Value = values[n] is { } bytes ? Number(bytes) : null,
                    Previous = Number(before!)
                });
            }

            V1.Value Number(byte[] bytes)
            {
                if (now.BigEndian[region]) Array.Reverse(bytes);
                Span<byte> wide = stackalloc byte[8];
                wide.Clear();
                bytes.CopyTo(wide);
                return new V1.Value { Bytes = bytes, U64 = BinaryPrimitives.ReadUInt64LittleEndian(wide) };
            }
            // Bits that a float of an ordinary size has; as a whole number they would be a huge one.
            bool ReadsAsFloat(byte[] bytes)
            {
                uint raw = now.BigEndian[region] ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                return (raw >> 23 & 0xFF) is >= 104 and <= 158;
            }
        }
        return reply;
    }
}
