using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Snapshots: copies of memory kept here, to compare with each other or with memory now. The copying
// is what Search and Memory/Watch use too: out of the console under the page lock, in parts, and all
// the work on it outside.
internal static partial class Cdp
{
    private const long MostSnapshotBytes = 512L << 20;
    private const int MostHistoryBytes = 64, DefaultChanges = 1000, LongestChange = 4096;
    private const long MostDiffBytes = 32L << 20; // before and after, in one reply

    // The game something here belongs to.
    private readonly record struct Owner(GrpcAdapter Target, string Game)
    {
        internal static Owner Of(CdpContext context) => new(context.Target, context.Target.GamePath);
        internal bool Active => GameConsole.ActiveConsole?.Grpc == Target && Target.GamePath == Game;
    }

    private readonly record struct Region(int Space, ulong Address, int Length);

    // A region's bytes, with room behind them for whole vectors to be read at its end. Holes: what
    // could not be read (zero here), ascending.
    private sealed class MemoryImage(Region region)
    {
        internal const int Padding = 64;
        internal readonly Region Region = region;
        internal readonly byte[] Data = GC.AllocateUninitializedArray<byte>(region.Length + Padding);
        internal readonly List<(int Start, int End)> Holes = new();
        internal long Readable => Region.Length - Holes.Sum(h => (long)(h.End - h.Start));

        // What was read of [from, to), in pieces.
        internal IEnumerable<(int Start, int End)> Pieces(int from, int to)
        {
            foreach (var (start, end) in Holes)
            {
                if (end <= from) continue;
                if (start >= to) break;
                if (start > from) yield return (from, start);
                from = end;
            }
            if (from < to) yield return (from, to);
        }
    }

    private sealed record Snapshot(string Id, string Name, ulong Frame, ulong TakenMs, Owner Owner, MemoryImage[] Images)
    {
        internal long Bytes => Images.Sum(i => (long)i.Data.Length);
        internal V1.SnapshotInfo Info => new()
        {
            Id = Id, Name = Name, Frame = Frame, Bytes = (ulong)Images.Sum(i => i.Readable), TakenMs = TakenMs
        };
    }

    // Also the lock over it.
    private static readonly List<Snapshot> snapshots = new();
    private static ulong nextSnapshotId;

    private static void RegisterSnapshots()
    {
        Handle<V1.TakeSnapshotRequest, V1.SnapshotInfo>("Snapshots/Take", (request, cancel) => Task.FromResult(TakeSnapshot(request, cancel)));
        Handle<V1.ListSnapshotsRequest, V1.ListSnapshotsReply>("Snapshots/List", _ =>
        {
            var reply = new V1.ListSnapshotsReply();
            lock (snapshots)
            {
                snapshots.RemoveAll(s => !s.Owner.Active);
                foreach (var snapshot in snapshots) reply.Snapshots.Add(snapshot.Info);
            }
            return reply;
        });
        Handle<V1.DropSnapshotRequest, V1.DropSnapshotReply>("Snapshots/Drop", request =>
        {
            lock (snapshots)
                if (snapshots.RemoveAll(s => s.Id == request.Id) == 0) throw new RpcError(5, "Unknown snapshot");
            return new V1.DropSnapshotReply();
        });
        Handle<V1.DiffSnapshotsRequest, V1.DiffSnapshotsReply>("Snapshots/Diff", (request, cancel) => Task.FromResult(DiffSnapshots(request, cancel)));
        Handle<V1.SnapshotHistoryRequest, V1.SnapshotHistoryReply>("Snapshots/History", Locked<V1.SnapshotHistoryRequest, V1.SnapshotHistoryReply>(SnapshotHistory));
    }

    // The memory a request names, in order, touching ranges joined; with none, every writable memory
    // of the console. A length of 0 runs to the end of the space.
    private static Region[] Regions(CdpContext context, IReadOnlyCollection<V1.AddressRange> ranges, long most)
    {
        MemorySpace[] spaces = context.Target.Spaces;
        if (spaces.Length == 0) throw RpcError.Unsupported();
        List<(int Space, ulong Start, ulong End)> parts = new();
        if (ranges.Count == 0)
            for (int i = 0; i < spaces.Length; i++)
            {
                if (spaces[i] is { Bus: false, Writable: true } && !IsView(spaces, i)) parts.Add((i, 0, spaces[i].Size));
            }
        foreach (var range in ranges)
        {
            MemorySpace space = Space(context, range.Space);
            if (range.Address >= space.Size || range.Length > space.Size - range.Address) throw RpcError.Invalid("Address outside memory space");
            parts.Add((Array.IndexOf(spaces, space), range.Address, range.Length == 0 ? space.Size : range.Address + range.Length));
        }
        parts.Sort();
        ulong total = 0;
        List<Region> regions = new();
        for (int i = 0; i < parts.Count; )
        {
            var (space, start, end) = parts[i++];
            for (; i < parts.Count && parts[i].Space == space && parts[i].Start <= end; i++) end = Math.Max(end, parts[i].End);
            total += end - start;
            if (total > (ulong)most) throw new RpcError(8, $"That is more than {most >> 20} MB of memory: name smaller ranges");
            regions.Add(new Region(space, start, (int)(end - start)));
        }
        return regions.ToArray();
    }

    // "arm7-main-ram" beside "main-ram", of the same size: one memory as a second CPU has it.
    private static bool IsView(MemorySpace[] spaces, int index) =>
        spaces.Any(s => !s.Bus && s.Cpu != spaces[index].Cpu && s.Size == spaces[index].Size && spaces[index].Id.EndsWith("-" + s.Id));

    private static MemoryImage[] CopyMemory(Owner owner, Region[] regions, CancellationToken cancel)
    {
        var images = new MemoryImage[regions.Length];
        for (int i = 0; i < images.Length; i++)
        {
            var image = images[i] = new MemoryImage(regions[i]);
            int part = owner.Target.Spaces[regions[i].Space].Bus ? 64 << 10 : 4 << 20;
            for (int at = 0; at < regions[i].Length; at += part)
                CdpContext.Locked(cancel, () =>
                {
                    RequireOwner(owner);
                    CopyRange(owner.Target, regions[i].Space, regions[i].Address + (uint)at, image.Data.AsSpan(at, Math.Min(part, regions[i].Length - at)), image.Holes, at);
                    return 0;
                });
            image.Data.AsSpan(regions[i].Length).Clear();
        }
        return images;
    }

    private static void RequireOwner(Owner owner)
    {
        if (!owner.Active) throw RpcError.Unavailable("The game has changed");
    }

    // Bytes of a space, page lock held. What cannot be read is zero, and in `holes` (from `at` on).
    internal static void CopyRange(GrpcAdapter target, int index, ulong address, Span<byte> data, List<(int Start, int End)> holes, int at)
    {
        MemorySpace space = target.Spaces[index];
        if (!space.Bus)
        {
            if (target.ReadPhysical(index, address, data)) return;
            Span<byte> probe = stackalloc byte[1];
            // A console that reads its memories by their offsets has no more of this one than it reads
            // (a cartridge's RAM is smaller than the most there can be, or missing).
            bool physical = false;
            for (int i = 0; i < target.Spaces.Length && !physical; i++) physical = !target.Spaces[i].Bus && target.ReadPhysical(i, 0, probe);
            if (physical)
            {
                int low = 0, high = data.Length;
                while (low < high)
                {
                    int middle = (low + high) >> 1;
                    if (target.ReadPhysical(index, address + (uint)middle, probe)) low = middle + 1;
                    else high = middle;
                }
                if (low != 0 && !target.ReadPhysical(index, address, data[..low])) low = 0;
                data[low..].Clear();
                AddHole(holes, at + low, at + data.Length);
                return;
            }
        }
        uint start = (uint)(space.Origin + address);
        if (target.TryReadBlock(start, data)) return;
        for (int offset = 0; offset < data.Length; )
        {
            uint here = start + (uint)offset;
            int page = Math.Min(data.Length - offset, 4096 - (int)(here & 4095)), part = Math.Min(page, 256 - (int)(here & 255));
            // By the memory mapped there, a page or the smallest banks' size at a time.
            if (space is { Bus: true, Cpu: >= 0, Origin: 0 })
            {
                if (CopyMapped(target, space.Cpu, here, data.Slice(offset, page))) { offset += page; continue; }
                if (part < page && CopyMapped(target, space.Cpu, here, data.Slice(offset, part))) { offset += part; continue; }
            }
            for (int end = offset + part; offset < end; )
            {
                byte size = (byte)(end - offset >= 8 ? 8 : 1);
                byte[] block = target.Read(start + (uint)offset, size);
                if (block.Length != size && size > 1) block = target.Read(start + (uint)offset, size = 1);
                if (block.Length == size) block.CopyTo(data[offset..]);
                else
                {
                    data[offset] = 0;
                    AddHole(holes, at + offset, at + offset + 1);
                }
                offset += size;
            }
        }
    }

    private static void AddHole(List<(int Start, int End)> holes, int start, int end)
    {
        if (holes.Count != 0 && holes[^1].End == start) holes[^1] = (holes[^1].Start, end);
        else if (start < end) holes.Add((start, end));
    }

    // CPU addresses that all lie in one stretch of a physical space, read there.
    private static bool CopyMapped(GrpcAdapter target, int cpu, uint address, Span<byte> data)
    {
        if (Mapped(target, cpu, address, data.Length) is not { } at) return false;
        return target.ReadPhysical(at.Space, at.Offset, data) || target.TryReadBlock((uint)(target.Spaces[at.Space].Origin + at.Offset), data);
    }

    // By whole words: a CPU may translate no other address.
    private static (int Space, ulong Offset)? Mapped(GrpcAdapter target, int cpu, uint address, int length)
    {
        uint first = address & ~3u, last = (address + (uint)length - 1) & ~3u;
        if (!target.Translate(cpu, first, false, out int space, out ulong offset) || target.Spaces[space].Bus ||
            !target.Translate(cpu, last, false, out int other, out ulong end) || other != space || end != offset + (last - first)) return null;
        return (space, offset + (address & 3));
    }

    private static V1.SnapshotInfo TakeSnapshot(V1.TakeSnapshotRequest request, CancellationToken cancel)
    {
        var (owner, regions) = CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active();
            return (Owner.Of(context), Regions(context, request.Ranges, MostSnapshotBytes));
        });
        long bytes = regions.Sum(r => (long)r.Length + MemoryImage.Padding);
        lock (snapshots) RequireRoom();
        ulong frame = VulkanCapture.Current?.Presented ?? 0, taken = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Not under the lock over the snapshots: the page lock is never taken inside it.
        var images = CopyMemory(owner, regions, cancel);
        lock (snapshots)
        {
            RequireRoom(); // another may have been taken meanwhile
            ulong id = ++nextSnapshotId;
            var snapshot = new Snapshot($"snapshot-{id}", request.Name.Length != 0 ? request.Name : $"Snapshot {id}", frame, taken, owner,
                images.Where(i => i.Readable != 0).ToArray());
            snapshots.Add(snapshot);
            DropWithGame();
            return snapshot.Info;
        }

        void RequireRoom()
        {
            snapshots.RemoveAll(s => !s.Owner.Active);
            if (snapshots.Sum(s => s.Bytes) + bytes > MostSnapshotBytes)
                throw new RpcError(8, $"Snapshots hold at most {MostSnapshotBytes >> 20} MB: drop one first");
        }
    }

    private static Snapshot FindSnapshot(string id)
    {
        lock (snapshots)
        {
            snapshots.RemoveAll(s => !s.Owner.Active);
            return snapshots.Find(s => s.Id == id) ?? throw new RpcError(5, "Unknown snapshot");
        }
    }

    // What differs where both hold memory, a word at a time: words that follow each other are one change.
    private static V1.DiffSnapshotsReply DiffSnapshots(V1.DiffSnapshotsRequest request, CancellationToken cancel)
    {
        Snapshot from = FindSnapshot(request.From);
        MemoryImage[] to = request.To.Length != 0 ? FindSnapshot(request.To).Images
            : CopyMemory(from.Owner, from.Images.Select(i => i.Region).ToArray(), cancel);
        uint limit = request.Limit == 0 ? DefaultChanges : request.Limit;
        long room = MostDiffBytes;
        bool common = false;
        var reply = new V1.DiffSnapshotsReply();
        foreach (var a in from.Images)
            foreach (var b in to)
            {
                if (a.Region.Space != b.Region.Space) continue;
                ulong start = Math.Max(a.Region.Address, b.Region.Address);
                ulong end = Math.Min(a.Region.Address + (uint)a.Region.Length, b.Region.Address + (uint)b.Region.Length);
                if (start >= end) continue;
                common = true;
                int first = (int)(start - a.Region.Address), other = (int)(start - b.Region.Address);
                foreach (var (left, right) in a.Pieces(first, first + (int)(end - start)))
                    foreach (var (at, stop) in b.Pieces(left - first + other, right - first + other))
                    {
                        cancel.ThrowIfCancellationRequested();
                        Compare(a, at - other + first, b, at, stop - at);
                    }
            }
        if (!common) throw RpcError.Invalid("The snapshots hold no memory in common");
        return reply;

        void Compare(MemoryImage a, int atA, MemoryImage b, int atB, int length)
        {
            ReadOnlySpan<byte> before = a.Data.AsSpan(atA, length), after = b.Data.AsSpan(atB, length);
            ulong address = a.Region.Address + (uint)atA;
            for (int at = 0; (at += before[at..].CommonPrefixLength(after[at..])) < length; )
            {
                int start = Math.Max(0, at - (int)((address + (uint)at) & 3)), end = start;
                while (end < length)
                {
                    int word = Math.Min(length, end + 4 - (int)((address + (uint)end) & 3));
                    if (end - start >= LongestChange || before[end..word].SequenceEqual(after[end..word])) break;
                    end = word;
                }
                at = end;
                reply.Total++;
                if (reply.Changes.Count >= limit || room < 2 * (end - start)) continue;
                room -= 2 * (end - start);
                reply.Changes.Add(new V1.SnapshotChange
                {
                    Range = RangeOf(from.Owner.Target, a.Region.Space, address + (uint)start, (uint)(end - start)),
                    Before = before[start..end].ToArray(), After = after[start..end].ToArray()
                });
            }
        }
    }

    private static V1.SnapshotHistoryReply SnapshotHistory(CdpContext context, V1.SnapshotHistoryRequest request, CancellationToken cancel)
    {
        var range = request.Range ?? throw RpcError.Invalid("Missing range");
        MemorySpace space = Space(context, range.Space);
        ulong length = Math.Max(1, range.Length);
        if (length > MostHistoryBytes) throw RpcError.Invalid($"A history is of at most {MostHistoryBytes} bytes");
        if (range.Address >= space.Size || length > space.Size - range.Address) throw RpcError.Invalid("Address outside memory space");
        // A CPU address is in the snapshots of the memory mapped there too.
        var places = new List<(int Space, ulong Address)> { (Array.IndexOf(context.Target.Spaces, space), range.Address) };
        if (space is { Bus: true, Cpu: >= 0 } && Mapped(context.Target, space.Cpu, (uint)range.Address, (int)length) is { } mapped)
            places.Add(mapped);
        var reply = new V1.SnapshotHistoryReply();
        lock (snapshots)
        {
            snapshots.RemoveAll(s => !s.Owner.Active);
            foreach (var snapshot in snapshots)
                foreach (var (index, address) in places)
                {
                    var image = Array.Find(snapshot.Images, i => i.Region.Space == index && address >= i.Region.Address &&
                        address + length <= i.Region.Address + (uint)i.Region.Length);
                    if (image == null) continue;
                    int at = (int)(address - image.Region.Address);
                    if (image.Holes.Any(h => h.Start < at + (int)length && h.End > at)) continue;
                    reply.Values.Add(new V1.SnapshotValue { Snapshot = snapshot.Info, Data = image.Data.AsSpan(at, (int)length).ToArray() });
                    break;
                }
        }
        return reply;
    }

    // While a search or snapshots are kept: looks every second whether their game is still there, and
    // gives their memory back when it is not.
    private static Timer? gameTimer;
    private static readonly object gameTimerLock = new();
    private static int unloadedTicks;

    private static void DropWithGame()
    {
        lock (gameTimerLock) gameTimer ??= new Timer(_ => DropForgotten(), null, 1000, 1000);
    }

    private static void DropForgotten()
    {
        // Not running and not paused is also how the start of a pause looks: twice is closed.
        var console = GameConsole.ActiveConsole;
        bool loaded = console?.Grpc?.Running == true || console?.DebuggerWindow?.Paused == true;
        unloadedTicks = loaded ? 0 : unloadedTicks + 1;
        bool closed = unloadedTicks >= 2, kept = true;
        // A scan or a snapshot at work holds its lock: next time.
        if (Monitor.TryEnter(searchLock))
        {
            try
            {
                if (search != null && (closed || !search.Owner.Active)) search = null;
                if (Monitor.TryEnter(snapshots))
                {
                    try
                    {
                        snapshots.RemoveAll(s => closed || !s.Owner.Active);
                        kept = search != null || snapshots.Count != 0;
                        if (!kept)
                            lock (gameTimerLock)
                            {
                                gameTimer?.Dispose();
                                gameTimer = null;
                                unloadedTicks = 0;
                            }
                    }
                    finally { Monitor.Exit(snapshots); }
                }
            }
            finally { Monitor.Exit(searchLock); }
        }
    }
}
