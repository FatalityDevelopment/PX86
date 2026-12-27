using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Search: scans of memory for values, each narrowing the last, and pointer chains to an address.
// There is one search at a time. A scan's results are, for each region, a copy of it and one bit per
// byte (a value found there), or, once they are few, their offsets and values.
internal static partial class Cdp
{
    private const long MostSearchBytes = 128L << 20;
    private const long MostUndoBytes = 256L << 20; // earlier scans kept beside the current one (never less than one)
    private const uint DefaultResults = 100, MostResults = 10_000;
    private const uint DefaultChains = 1000, MostChains = 100_000, DefaultPointerDepth = 3, MostPointerDepth = 8;
    private const ulong DefaultPointerOffset = 0x1000, MostPointerOffset = 0x10_0000;

    private sealed class MemorySearch
    {
        internal required Owner Owner;
        internal required Region[] Regions;
        internal required bool[] BigEndian;
        internal required V1.ScanValueType Type;
        internal required int Width;
        internal required bool Aligned;
        internal readonly List<Scan> Scans = new(); // the last is the current one
        internal V1.ScanValueType[]? Sizes;         // of a number of any size: every scan has these
        internal bool Signed;
        internal PatternRules? Pattern;             // of the scan being made
        internal uint Count;                        // scans done, those no longer kept included
    }

    private sealed record Scan(Found[] Parts)
    {
        internal Rows[]? Rows { get; init; } // of a number of any size
        internal long Count => Rows?.Sum(r => (long)r.Count) ?? Parts.Sum(p => (long)p.Count);
        internal long Bytes => Parts.Select(p => p.Image).Distinct().Sum(i => (long)(i?.Data.Length ?? 0)) + Parts.Sum(p => (p.Bits?.Length ?? 0) * 4L + (p.At?.Length ?? 0) * 4L + (p.Values?.Length ?? 0));
    }

    // One region's results: Image and Bits, or At and Values (in guest byte order, padded as an image is).
    private sealed record Found(int Count, MemoryImage? Image, uint[]? Bits, int[]? At, byte[]? Values);

    // Mask: the bits of a pattern that count. Pairs: 16-bit characters, little-endian here.
    internal sealed record PatternRules(byte[]? Mask, bool Pairs)
    {
        internal PatternRules For(bool bigEndian) => Pairs && bigEndian && Mask != null ? new(SwapPairs(Mask), Pairs) : this;
    }

    private static MemorySearch? search;
    // Taken before the page lock, never under it.
    private static readonly object searchLock = new();

    private static void RegisterSearch()
    {
        Handle<V1.StartSearchRequest, V1.SearchStatus>("Search/Start", (request, cancel) => Task.FromResult(StartSearch(request, cancel)));
        Handle<V1.NextSearchRequest, V1.SearchStatus>("Search/Next", (request, cancel) => Task.FromResult(NextSearch(request, cancel)));
        Handle<V1.UndoSearchRequest, V1.SearchStatus>("Search/Undo", _ =>
        {
            lock (searchLock)
            {
                var now = CurrentSearch();
                if (now.Scans.Count < 2) throw RpcError.Unavailable("No earlier scan to go back to");
                now.Scans.RemoveAt(now.Scans.Count - 1);
                now.Count--;
                return StatusOf(now);
            }
        });
        Handle<V1.SearchResultsRequest, V1.SearchResultsReply>("Search/Results", (request, cancel) => Task.FromResult(SearchResults(request, cancel)));
        Handle<V1.EndSearchRequest, V1.EndSearchReply>("Search/End", _ =>
        {
            lock (searchLock) search = null;
            return new V1.EndSearchReply();
        });
        Handle<V1.FindPointersRequest, V1.FindPointersReply>("Search/FindPointers", (request, cancel) => Task.FromResult(FindPointers(request, cancel)));
    }

    // searchLock held.
    private static MemorySearch CurrentSearch()
    {
        if (search != null && !search.Owner.Active) search = null;
        return search ?? throw RpcError.Unavailable("No search has been started");
    }

    private static V1.SearchStatus StatusOf(MemorySearch search) => new() { Results = (ulong)search.Scans[^1].Count, Scans = search.Count };

    // The byte order of a space, as Describe reports it: its first CPU's.
    private static bool IsBigEndian(GrpcAdapter target, int index)
    {
        for (int i = 0; i < target.Processors.Length; i++)
            if (target.Spaces[index].Cpu == i || !target.Spaces[index].Bus && target.ExecutesFrom(i, index)) return target.Processors[i].BigEndian;
        return target.Processors[0].BigEndian;
    }

    private static int WidthOf(V1.ScanValueType type) => type switch
    {
        V1.ScanValueType.U8 or V1.ScanValueType.I8 => 1, V1.ScanValueType.U16 or V1.ScanValueType.I16 => 2,
        V1.ScanValueType.U32 or V1.ScanValueType.I32 or V1.ScanValueType.F32 => 4,
        V1.ScanValueType.U64 or V1.ScanValueType.I64 or V1.ScanValueType.F64 => 8, _ => 0
    };
    private static bool IsPattern(V1.ScanValueType type) => type is V1.ScanValueType.Bytes or V1.ScanValueType.String;

    // A value to compare with: a number little-endian in its width, or a pattern as it is.
    private static byte[] Operand(V1.ScanValueType type, int width, V1.Value? value)
    {
        if (value == null || value.Bytes.Length == 0 && (value.U64 == null || IsPattern(type))) throw RpcError.Invalid("This comparison needs a value");
        if (IsPattern(type))
            return width == 0 || value.Bytes.Length == width ? value.Bytes : throw RpcError.Invalid($"This search is of values {width} bytes long");
        byte[] bytes = value.Bytes;
        if (bytes.Length == 0)
        {
            bytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value.U64!.Value);
        }
        // What does not fit must be no more than the sign.
        bool negative = type is V1.ScanValueType.I8 or V1.ScanValueType.I16 or V1.ScanValueType.I32 or V1.ScanValueType.I64 &&
            bytes.Length > width && (bytes[width - 1] & 0x80) != 0;
        if (bytes.Length > width && bytes.AsSpan(width).ContainsAnyExcept(negative ? (byte)0xFF : (byte)0)) throw RpcError.Invalid("The value does not fit the type");
        byte[] number = new byte[8];
        bytes.AsSpan(0, Math.Min(bytes.Length, width)).CopyTo(number);
        return number;
    }

    private static (byte[] A, byte[] B) Operands(V1.ScanValueType type, int width, V1.ScanComparison how, V1.Value? value, V1.Value? to, bool first)
    {
        bool relative = how is >= V1.ScanComparison.Changed and <= V1.ScanComparison.DecreasedBy;
        if (how is V1.ScanComparison.Unspecified or > V1.ScanComparison.Unknown) throw RpcError.Invalid("Say how to compare");
        if (first && relative) throw RpcError.Invalid("A first scan has no values before it to compare with");
        if (!first && how == V1.ScanComparison.Unknown) throw RpcError.Invalid("Only a first scan takes every address");
        if (IsPattern(type) && how is not (V1.ScanComparison.Equal or V1.ScanComparison.NotEqual or V1.ScanComparison.Changed or V1.ScanComparison.Unchanged))
            throw RpcError.Invalid("Bytes and text are equal or not, changed or unchanged");
        bool valued = how is <= V1.ScanComparison.Between or V1.ScanComparison.IncreasedBy or V1.ScanComparison.DecreasedBy;
        return (valued ? Operand(type, width, value) : [], how == V1.ScanComparison.Between ? Operand(type, width, to) : []);
    }

    private static byte[] SwapPairs(byte[] pattern)
    {
        byte[] swapped = (byte[])pattern.Clone();
        for (int i = 0; i + 1 < swapped.Length; i += 2) (swapped[i], swapped[i + 1]) = (swapped[i + 1], swapped[i]);
        return swapped;
    }

    private static V1.SearchStatus StartSearch(V1.StartSearchRequest request, CancellationToken cancel, PatternRules? rules = null)
    {
        int width = WidthOf(request.Type);
        if (width == 0 && !IsPattern(request.Type)) throw RpcError.Invalid("Say what type of value to look for");
        var (a, b) = Operands(request.Type, width, request.Comparison, request.Value, request.ValueTo, first: true);
        if (IsPattern(request.Type)) width = a.Length;
        lock (searchLock)
        {
            var next = CdpContext.Locked(cancel, () =>
            {
                var context = CdpContext.Active();
                var regions = Regions(context, request.Ranges, MostSearchBytes);
                return new MemorySearch
                {
                    Owner = Owner.Of(context), Regions = regions, Type = request.Type, Width = width, Pattern = rules,
                    // A pattern has no size to be aligned to.
                    Aligned = request.Aligned && !IsPattern(request.Type),
                    BigEndian = regions.Select(r => request.BigEndian ?? IsBigEndian(context.Target, r.Space)).ToArray()
                };
            });
            search = null; // its memory may go before the new copy is made
            var images = CopyMemory(next.Owner, next.Regions, cancel);
            next.Scans.Add(new Scan(images.Select((image, i) =>
            {
                cancel.ThrowIfCancellationRequested();
                uint[] bits = new uint[(image.Region.Length + 31) / 32];
                Array.Fill(bits, ~0u);
                return Narrow(next, next.Type, next.Width, i, image, image.Data, bits, request.Comparison, a, b);
            }).ToArray()));
            next.Count = 1;
            search = next;
            DropWithGame();
            return StatusOf(next);
        }
    }

    private static V1.SearchStatus NextSearch(V1.NextSearchRequest request, CancellationToken cancel, PatternRules? rules = null)
    {
        lock (searchLock)
        {
            var now = CurrentSearch();
            if (now.Sizes != null) throw RpcError.Unavailable("This search was started in the debugger window");
            var (a, b) = Operands(now.Type, now.Width, request.Comparison, request.Value, request.ValueTo, first: false);
            now.Pattern = rules;
            Scan last = now.Scans[^1];
            var parts = new Found[last.Parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Found before = last.Parts[i];
                if (before.Count == 0) parts[i] = before;
                else if (before.Image != null)
                    parts[i] = Narrow(now, now.Type, now.Width, i, CopyMemory(now.Owner, [now.Regions[i]], cancel)[0], before.Image.Data, (uint[])before.Bits!.Clone(), request.Comparison, a, b);
                else parts[i] = NarrowFew(now, now.Type, now.Width, i, before, request.Comparison, a, b, cancel);
            }
            now.Scans.Add(new Scan(parts));
            now.Count++;
            DropOldScans(now);
            return StatusOf(now);
        }
    }

    private static void DropOldScans(MemorySearch now)
    {
        while (now.Scans.Count > 2 && now.Scans.Take(now.Scans.Count - 1).Sum(s => s.Bytes) > MostUndoBytes) now.Scans.RemoveAt(0);
    }

    // A whole region: the bits set keep those whose value passes.
    private static Found Narrow(MemorySearch search, V1.ScanValueType type, int width, int region, MemoryImage image, byte[] before, uint[] bits,
        V1.ScanComparison how, byte[] a, byte[] b)
    {
        int length = image.Region.Length;
        int first = search.Aligned ? (int)((0 - image.Region.Address) & (ulong)(width - 1)) : 0;
        PatternRules? rules = search.Pattern?.For(search.BigEndian[region]);
        if (rules?.Pairs == true && search.BigEndian[region]) a = SwapPairs(a);
        Match(type, how, image.Data, before, bits, length, width, first, every: !search.Aligned, search.BigEndian[region], a, b, rules?.Mask);
        foreach (var (start, end) in image.Holes) ClearBits(bits, start - width + 1, end);
        ClearBits(bits, length - width + 1, bits.Length * 32);
        long count = 0;
        foreach (uint word in bits) count += BitOperations.PopCount(word);
        if (count * (4 + width) > length / 4) return new Found((int)count, image, bits, null, null);
        int[] at = new int[count];
        byte[] values = new byte[count * width + MemoryImage.Padding];
        int n = 0;
        for (int i = 0; i < bits.Length; i++)
            for (uint word = bits[i]; word != 0; word &= word - 1, n++)
            {
                at[n] = i * 32 + BitOperations.TrailingZeroCount(word);
                image.Data.AsSpan(at[n], width).CopyTo(values.AsSpan(n * width));
            }
        return new Found(n, null, null, at, values);
    }

    // A few addresses: their values now, one after the other, compared as a region of aligned ones is.
    private static Found NarrowFew(MemorySearch search, V1.ScanValueType type, int width, int region, Found before, V1.ScanComparison how, byte[] a, byte[] b,
        CancellationToken cancel)
    {
        var (values, readable) = ReadValues(search.Owner, search.Regions[region], before.At!, width, cancel);
        uint[] bits = new uint[(before.Count * width + 31) / 32];
        for (int i = 0, bit = 0; i < before.Count; i++, bit += width) if (readable[i]) bits[bit >> 5] |= 1u << bit;
        PatternRules? rules = search.Pattern?.For(search.BigEndian[region]);
        if (rules?.Pairs == true && search.BigEndian[region]) a = SwapPairs(a);
        Match(type, how, values, before.Values!, bits, before.Count * width, width, 0, every: false, search.BigEndian[region], a, b, rules?.Mask);
        int count = 0;
        foreach (uint word in bits) count += BitOperations.PopCount(word);
        int[] at = new int[count];
        byte[] kept = new byte[count * width + MemoryImage.Padding];
        for (int i = 0, bit = 0, n = 0; i < before.Count; i++, bit += width)
        {
            if ((bits[bit >> 5] >> bit & 1) == 0) continue;
            at[n] = before.At![i];
            values.AsSpan(bit, width).CopyTo(kept.AsSpan(n++ * width));
        }
        return new Found(count, null, null, at, kept);
    }

    // The values at ascending offsets of a region, now. Near ones are read together.
    private static (byte[] Values, bool[] Readable) ReadValues(Owner owner, Region region, int[] at, int width, CancellationToken cancel)
    {
        const int Run = 64 << 10, Gap = 256;
        byte[] values = new byte[at.Length * width + MemoryImage.Padding];
        bool[] readable = new bool[at.Length];
        byte[] block = new byte[Math.Max(Run, width)];
        List<(int Start, int End)> holes = new();
        for (int next = 0; next < at.Length; )
            CdpContext.Locked(cancel, () =>
            {
                RequireOwner(owner);
                for (int budget = 4 << 20; next < at.Length && budget > 0; )
                {
                    int first = next, end = at[first] + width;
                    while (++next < at.Length && at[next] - end <= Gap && at[next] + width - at[first] <= block.Length) end = at[next] + width;
                    holes.Clear();
                    CopyRange(owner.Target, region.Space, region.Address + (uint)at[first], block.AsSpan(0, end - at[first]), holes, at[first]);
                    int hole = 0;
                    for (int i = first; i < next; i++)
                    {
                        while (hole < holes.Count && holes[hole].End <= at[i]) hole++;
                        if (!(readable[i] = hole == holes.Count || holes[hole].Start >= at[i] + width)) continue;
                        block.AsSpan(at[i] - at[first], width).CopyTo(values.AsSpan(i * width));
                    }
                    budget -= end - at[first] + 256;
                }
                return 0;
            });
        return (values, readable);
    }

    private static void ClearBits(uint[] bits, int from, int to)
    {
        from = Math.Max(0, from);
        for (; from < to && (from & 31) != 0; from++) bits[from >> 5] &= ~(1u << from);
        for (; from + 32 <= to; from += 32) bits[from >> 5] = 0;
        for (; from < to; from++) bits[from >> 5] &= ~(1u << from);
    }

    private static V1.SearchResultsReply SearchResults(V1.SearchResultsRequest request, CancellationToken cancel, List<V1.ScanValueType>? types = null)
    {
        lock (searchLock)
        {
            var now = CurrentSearch();
            Scan scan = now.Scans[^1];
            var reply = new V1.SearchResultsReply { Total = (ulong)scan.Count };
            ulong skip = request.Offset;
            int left = (int)(request.Limit == 0 ? DefaultResults : Math.Min(request.Limit, MostResults));
            if (now.Sizes != null) return AnySizeResults(now, skip, left, types);
            for (int i = 0; i < scan.Parts.Length && left > 0; i++)
            {
                Found part = scan.Parts[i];
                if (skip >= (ulong)part.Count) { skip -= (ulong)part.Count; continue; }
                int from = (int)skip, count = Math.Min(left, part.Count - from);
                skip = 0;
                left -= count;
                int[] at = part.At != null ? part.At[from..(from + count)] : Offsets(part.Bits!, from, count);
                var (values, readable) = ReadValues(now.Owner, now.Regions[i], at, now.Width, cancel);
                for (int n = 0; n < count; n++)
                    reply.Results.Add(new V1.SearchResult
                    {
                        Address = new V1.Address { Space = now.Owner.Target.Spaces[now.Regions[i].Space].Id, Address_ = now.Regions[i].Address + (uint)at[n] },
                        Value = readable[n] ? ValueOf(values.AsSpan(n * now.Width, now.Width), i) : null,
                        Previous = ValueOf(part.At != null ? part.Values.AsSpan((from + n) * now.Width, now.Width) : part.Image!.Data.AsSpan(at[n], now.Width), i)
                    });
            }
            return reply;

            // Numbers are little-endian on the wire whatever the console is.
            V1.Value ValueOf(ReadOnlySpan<byte> guest, int region)
            {
                byte[] bytes = guest.ToArray();
                if (IsPattern(now.Type)) return new V1.Value { Bytes = bytes };
                if (now.BigEndian[region]) Array.Reverse(bytes);
                Span<byte> wide = stackalloc byte[8];
                wide.Clear();
                bytes.CopyTo(wide);
                return new V1.Value { Bytes = bytes, U64 = BinaryPrimitives.ReadUInt64LittleEndian(wide) };
            }
        }
    }

    // Where the results from one number on are.
    private static int[] Offsets(uint[] bits, int skip, int count)
    {
        int[] at = new int[count];
        int n = 0, i = 0;
        for (; BitOperations.PopCount(bits[i]) is int here && skip >= here; i++) skip -= here;
        for (; n < count; i++)
            for (uint word = bits[i]; word != 0 && n < count; word &= word - 1)
                if (skip > 0) skip--;
                else at[n++] = i * 32 + BitOperations.TrailingZeroCount(word);
        return at;
    }

    // Keeps the bits whose values pass: of values at every byte, or every `width` bytes from `first`.
    private static void Match(V1.ScanValueType type, V1.ScanComparison how, byte[] now, byte[] before, uint[] bits, int length, int width,
        int first, bool every, bool swap, byte[] a, byte[] b, byte[]? mask = null)
    {
        if (IsPattern(type))
        {
            if (mask != null && how is (V1.ScanComparison.Equal or V1.ScanComparison.NotEqual)) MatchMasked(how == V1.ScanComparison.Equal, now, bits, length, a, mask);
            else MatchPattern(how, now, before, bits, length, a, width);
            return;
        }
        // Whether a value is the same is a matter of its bits (a NaN is not equal to itself).
        if (how is V1.ScanComparison.Changed or V1.ScanComparison.Unchanged or V1.ScanComparison.Unknown)
            type = width switch { 1 => V1.ScanValueType.U8, 2 => V1.ScanValueType.U16, 4 => V1.ScanValueType.U32, _ => V1.ScanValueType.U64 };
        switch (type)
        {
            case V1.ScanValueType.U8: Numbers<byte>(); break;
            case V1.ScanValueType.U16: Numbers<ushort>(); break;
            case V1.ScanValueType.U32: Numbers<uint>(); break;
            case V1.ScanValueType.U64: Numbers<ulong>(); break;
            case V1.ScanValueType.I8: Numbers<sbyte>(); break;
            case V1.ScanValueType.I16: Numbers<short>(); break;
            case V1.ScanValueType.I32: Numbers<int>(); break;
            case V1.ScanValueType.I64: Numbers<long>(); break;
            case V1.ScanValueType.F32: Numbers<float>(); break;
            case V1.ScanValueType.F64: Numbers<double>(); break;
        }

        void Numbers<T>() where T : unmanaged, INumber<T>
        {
            T x = a.Length != 0 ? MemoryMarshal.Read<T>(a) : default, y = b.Length != 0 ? MemoryMarshal.Read<T>(b) : default;
            if (how == V1.ScanComparison.Between && x > y) (x, y) = (y, x);
            switch (how)
            {
                case V1.ScanComparison.Equal: MatchNumbers<T, IsEqual<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.NotEqual: MatchNumbers<T, IsNotEqual<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Greater: MatchNumbers<T, IsGreater<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Less: MatchNumbers<T, IsLess<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Between: MatchNumbers<T, IsBetween<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Changed: MatchNumbers<T, IsChanged<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Unchanged: MatchNumbers<T, IsUnchanged<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Increased: MatchNumbers<T, IsIncreased<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Decreased: MatchNumbers<T, IsDecreased<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.IncreasedBy: MatchNumbers<T, IsIncreasedBy<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.DecreasedBy: MatchNumbers<T, IsDecreasedBy<T>>(now, before, bits, first, every, swap, x, y); break;
                case V1.ScanComparison.Unknown: MatchNumbers<T, IsAnything<T>>(now, before, bits, first, every, swap, x, y); break;
            }
        }
    }

    private interface IMatch<T>
    {
        static abstract Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b);
    }
    private struct IsEqual<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.Equals(now, a); }
    private struct IsNotEqual<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => ~Vector256.Equals(now, a); }
    private struct IsGreater<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.GreaterThan(now, a); }
    private struct IsLess<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.LessThan(now, a); }
    private struct IsBetween<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.GreaterThanOrEqual(now, a) & Vector256.LessThanOrEqual(now, b); }
    private struct IsChanged<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => ~Vector256.Equals(now, before); }
    private struct IsUnchanged<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.Equals(now, before); }
    private struct IsIncreased<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.GreaterThan(now, before); }
    private struct IsDecreased<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.LessThan(now, before); }
    // The sum or the difference: a float rounds one of them.
    private struct IsIncreasedBy<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.Equals(now, before + a) | Vector256.Equals(now - before, a); }
    private struct IsDecreasedBy<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256.Equals(now, before - a) | Vector256.Equals(before - now, a); }
    private struct IsAnything<T> : IMatch<T> { public static Vector256<T> Of(Vector256<T> now, Vector256<T> before, Vector256<T> a, Vector256<T> b) => Vector256<T>.AllBitsSet; }

    // 32 byte positions a turn, one bit each: values of `size` bytes at the first of them, then (at
    // every byte) at the next `size - 1`.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void MatchNumbers<T, TMatch>(byte[] now, byte[] before, uint[] bits, int first, bool every, bool swap, T a, T b)
        where T : unmanaged where TMatch : struct, IMatch<T>
    {
        int size = sizeof(T), last = every ? size - 1 : first;
        uint lanes = size switch { 1 => ~0u, 2 => 0x55555555, 4 => 0x11111111, _ => 0x01010101 };
        Span<byte> reversed = stackalloc byte[32];
        for (int i = 0; i < 32; i++) reversed[i] = (byte)(i ^ (size - 1));
        var order = Vector256.Create<byte>(reversed);
        Vector256<T> x = Vector256.Create(a), y = Vector256.Create(b);
        swap &= size > 1;
        fixed (byte* pNow = now, pBefore = before)
        fixed (uint* pBits = bits)
            for (nint block = 0; block < bits.Length; block++)
            {
                uint keep = pBits[block];
                if (keep == 0) continue;
                uint found = 0;
                for (int at = first; at <= last; at++)
                {
                    var value = Vector256.Load(pNow + block * 32 + at);
                    var old = Vector256.Load(pBefore + block * 32 + at);
                    if (swap)
                    {
                        // Within each half, so one instruction on AVX2.
                        value = Avx2.IsSupported ? Avx2.Shuffle(value, order) : Vector256.Shuffle(value, order);
                        old = Avx2.IsSupported ? Avx2.Shuffle(old, order) : Vector256.Shuffle(old, order);
                    }
                    found |= (TMatch.Of(value.As<byte, T>(), old.As<byte, T>(), x, y).AsByte().ExtractMostSignificantBits() & lanes) << at;
                }
                pBits[block] = keep & found;
            }
    }

    private static void MatchPattern(V1.ScanComparison how, byte[] now, byte[] before, uint[] bits, int length, byte[] pattern, int width)
    {
        if (how == V1.ScanComparison.Equal)
        {
            uint[] found = new uint[bits.Length];
            ReadOnlySpan<byte> memory = now.AsSpan(0, length);
            for (int at = 0, next; (next = memory[at..].IndexOf(pattern)) >= 0; at++)
            {
                at += next;
                found[at >> 5] |= 1u << at;
            }
            for (int i = 0; i < bits.Length; i++) bits[i] &= found[i];
            return;
        }
        for (int i = 0; i < bits.Length; i++)
            for (uint word = bits[i]; word != 0; word &= word - 1)
            {
                int at = i * 32 + BitOperations.TrailingZeroCount(word);
                if (at + width > length) continue; // no value: the caller clears it
                bool same = now.AsSpan(at, width).SequenceEqual(how == V1.ScanComparison.NotEqual ? pattern : before.AsSpan(at, width));
                if (same != (how == V1.ScanComparison.Unchanged)) bits[i] &= ~(1u << at);
            }
    }

    // A pattern of which only some bits count. Its longest run of whole bytes says where to look.
    private static void MatchMasked(bool equal, byte[] now, uint[] bits, int length, byte[] pattern, byte[] mask)
    {
        int run = 0, start = 0;
        for (int i = 0, from = 0; i <= mask.Length; i++)
        {
            if (i < mask.Length && mask[i] == 0xFF) continue;
            if (i - from > run) (run, start) = (i - from, from);
            from = i + 1;
        }
        uint[] found = new uint[bits.Length];
        ReadOnlySpan<byte> memory = now.AsSpan(0, length), whole = pattern.AsSpan(start, run);
        for (int at = 0; at <= length - pattern.Length; at++)
        {
            if (run != 0)
            {
                int next = memory[(at + start)..].IndexOf(whole);
                if (next < 0 || (at += next) > length - pattern.Length) break;
            }
            int i = 0;
            while (i < pattern.Length && ((memory[at + i] ^ pattern[i]) & mask[i]) == 0) i++;
            if (i == pattern.Length) found[at >> 5] |= 1u << at;
        }
        for (int i = 0; i < bits.Length; i++) bits[i] &= equal ? found[i] : ~found[i];
    }

    // Pointer chains, from the target back: every pointer in the ranges by where it points, then the
    // ones to at most max_offset below the target, the ones to those, and so on, shortest first.
    private static V1.FindPointersReply FindPointers(V1.FindPointersRequest request, CancellationToken cancel)
    {
        var goal = request.Target ?? throw RpcError.Invalid("Missing target");
        uint depth = request.MaxDepth == 0 ? DefaultPointerDepth : Math.Min(request.MaxDepth, MostPointerDepth);
        ulong reach = request.MaxOffset == 0 ? DefaultPointerOffset : Math.Min(request.MaxOffset, MostPointerOffset);
        int limit = (int)(request.Limit == 0 ? DefaultChains : Math.Min(request.Limit, MostChains));
        ulong[] bases = [];
        var (owner, regions, cpu, end) = CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active();
            GrpcAdapter target = context.Target;
            // Every physical space one after the other, with a page between them (a page of the CPU may
            // hold less memory than its size): a place is one number from here on.
            bases = new ulong[target.Spaces.Length + 1];
            for (int i = 0; i < target.Spaces.Length; i++) bases[i + 1] = bases[i] + (target.Spaces[i].Bus ? 0 : (target.Spaces[i].Size + 8191 & ~4095UL));
            MemorySpace space = Space(context, goal.Space);
            if (goal.Address_ >= space.Size) throw RpcError.Invalid("Address outside memory space");
            int index = Array.IndexOf(target.Spaces, space), processor = Math.Max(0, space.Cpu);
            ulong offset = goal.Address_;
            if (space.Bus && !target.Translate(processor, (uint)goal.Address_, false, out index, out offset) || target.Spaces[index].Bus)
                throw RpcError.Invalid("No memory is mapped at the target");
            // The ranges as physical memory; with none, the memories of the target's CPU.
            List<V1.AddressRange> physical = new();
            foreach (var region in Regions(context, request.Ranges, MostSearchBytes))
            {
                MemorySpace from = target.Spaces[region.Space];
                if (!from.Bus)
                {
                    if (request.Ranges.Count != 0 || from.Cpu == processor || target.ExecutesFrom(processor, region.Space))
                        physical.Add(RangeOf(target, region.Space, region.Address, (uint)region.Length));
                    continue;
                }
                for (int at = 0, part; at < region.Length; at += part)
                {
                    uint here = (uint)region.Address + (uint)at;
                    part = Math.Min(region.Length - at, 256 - (int)(here & 255));
                    if (Mapped(target, Math.Max(0, from.Cpu), here, part) is { } mapped) physical.Add(RangeOf(target, mapped.Space, mapped.Offset, (uint)part));
                }
            }
            return (Owner.Of(context), physical.Count != 0 ? Regions(context, physical, MostSearchBytes) : [], processor, bases[index] + offset);
        });
        var images = CopyMemory(owner, regions, cancel);

        // A pointer as the CPU loads one, and what its compilers align it to.
        var processor = owner.Target.Processors[cpu];
        int width = processor.Bits <= 16 ? 2 : processor.Isa == "65816" ? 3 : 4;
        int step = width != 4 ? 1 : processor.Isa == "m68000" ? 2 : 4;
        uint mask = processor.Bits >= 32 ? ~0u : (1u << processor.Bits) - 1;
        uint least = width == 4 ? 0x10000u : 1; // small numbers are not pointers
        int shift = width == 4 && processor.Bits >= 32 ? 12 : 8;
        // Where each page of the CPU's addresses is, for the pages something points into.
        const long Unseen = -1, Pointed = -2, Unmapped = -3;
        long[] pages = new long[(mask >> shift) + 1];
        Array.Fill(pages, Unseen);
        foreach (var image in images)
        {
            cancel.ThrowIfCancellationRequested();
            MarkPages(image, width, step, processor.BigEndian, mask, least, shift, pages);
        }
        for (int page = 0; page < pages.Length; )
            CdpContext.Locked(cancel, () =>
            {
                RequireOwner(owner);
                for (int budget = 1 << 16; page < pages.Length && budget > 0; page++)
                {
                    if (pages[page] != Pointed) continue;
                    budget--;
                    pages[page] = owner.Target.Translate(cpu, (uint)page << shift, false, out int space, out ulong offset) && !owner.Target.Spaces[space].Bus
                        ? (long)(bases[space] + offset) : Unmapped;
                }
                return 0;
            });
        // The pointers in order of the 256 bytes they point into.
        int[] starts = new int[(int)(bases[^1] >> 8) + 2];
        foreach (var image in images) CountPointers(image, width, step, processor.BigEndian, mask, least, shift, pages, starts);
        for (int i = 1; i < starts.Length; i++) starts[i] += starts[i - 1];
        cancel.ThrowIfCancellationRequested();
        var pointers = new (uint To, uint At)[starts[^1]];
        foreach (var image in images) PlacePointers(image, (uint)bases[image.Region.Space], width, step, processor.BigEndian, mask, least, shift, pages, starts, pointers);
        // Filled from their ends down, `starts` are the starts now.

        List<(uint At, uint Offset, int Next, int Depth)> chains = new();
        List<(uint To, uint At)> near = new();
        for (int current = -1; current < chains.Count && chains.Count < limit; current++)
        {
            cancel.ThrowIfCancellationRequested();
            if (current >= 0 && chains[current].Depth >= depth) break;
            ulong to = current < 0 ? end : chains[current].At;
            int space = Array.FindIndex(bases, b => b > to) - 1;
            ulong low = to - Math.Min(reach, to - bases[space]);
            near.Clear();
            for (int i = starts[low >> 8]; i < starts[(to >> 8) + 1]; i++)
                if (pointers[i].To >= low && pointers[i].To <= to) near.Add(pointers[i]);
            near.Sort((p, q) => p.To != q.To ? q.To.CompareTo(p.To) : p.At.CompareTo(q.At));
            foreach (var (at, from) in near)
            {
                bool loops = false;
                for (int i = current; i >= 0 && !loops; i = chains[i].Next) loops = chains[i].At == from;
                if (loops) continue;
                chains.Add((from, (uint)(to - at), current, current < 0 ? 1 : chains[current].Depth + 1));
                if (chains.Count >= limit) break;
            }
        }
        var reply = new V1.FindPointersReply();
        foreach (var chain in chains)
        {
            int space = Array.FindIndex(bases, b => b > chain.At) - 1;
            var item = new V1.PointerChain { Base = new V1.Address { Space = owner.Target.Spaces[space].Id, Address_ = chain.At - bases[space] } };
            item.Offsets.Add(chain.Offset);
            for (int i = chain.Next; i >= 0; i = chains[i].Next) item.Offsets.Add(chains[i].Offset);
            reply.Chains.Add(item);
        }
        return reply;
    }

    // The word at `at`, and whether it can be a pointer.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PointerAt(ref byte memory, int at, int width, bool big, uint mask, uint least, out uint value)
    {
        if (width == 4)
        {
            value = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref memory, at));
            if (big) value = BinaryPrimitives.ReverseEndianness(value);
        }
        else
        {
            uint low = Unsafe.Add(ref memory, at), high = Unsafe.Add(ref memory, at + 1);
            value = big ? low << 8 | high : low | high << 8;
            if (width == 3) value |= (uint)Unsafe.Add(ref memory, at + 2) << 16;
        }
        value &= mask;
        return value >= least;
    }

    // Three passes over the same words: the pages they point into, how many point into each 256
    // bytes, and each to its place.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MarkPages(MemoryImage image, int width, int step, bool big, uint mask, uint least, int shift, long[] pages)
    {
        ref byte memory = ref MemoryMarshal.GetArrayDataReference(image.Data);
        for (int at = (int)((0 - image.Region.Address) & (ulong)(step - 1)), end = image.Region.Length - width; at <= end; at += step)
            if (PointerAt(ref memory, at, width, big, mask, least, out uint value)) pages[value >> shift] = -2;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void CountPointers(MemoryImage image, int width, int step, bool big, uint mask, uint least, int shift, long[] pages, int[] counts)
    {
        ref byte memory = ref MemoryMarshal.GetArrayDataReference(image.Data);
        for (int at = (int)((0 - image.Region.Address) & (ulong)(step - 1)), end = image.Region.Length - width; at <= end; at += step)
            if (PointerAt(ref memory, at, width, big, mask, least, out uint value) && pages[value >> shift] is long page and >= 0)
                counts[(page + (value & (1u << shift) - 1)) >> 8]++;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PlacePointers(MemoryImage image, uint start, int width, int step, bool big, uint mask, uint least, int shift, long[] pages, int[] ends, (uint To, uint At)[] pointers)
    {
        ref byte memory = ref MemoryMarshal.GetArrayDataReference(image.Data);
        for (int at = (int)((0 - image.Region.Address) & (ulong)(step - 1)), end = image.Region.Length - width; at <= end; at += step)
            if (PointerAt(ref memory, at, width, big, mask, least, out uint value) && pages[value >> shift] is long page and >= 0)
            {
                uint to = (uint)page + (value & (1u << shift) - 1);
                pointers[--ends[to >> 8]] = (to, start + (uint)image.Region.Address + (uint)at);
            }
    }
}
