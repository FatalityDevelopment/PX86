using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// PX86's own debugger window: the same services a remote client calls, called directly. Both see
// one set of breakpoints and watches, one search and one paused console. Calls throw RpcError.
internal static partial class Cdp
{
    internal static T InProcess<T>(Func<CdpContext, T> work, bool game = true) =>
        CdpContext.Locked(CancellationToken.None, () => work(CdpContext.Active(game)));

    // A breakpoint or watch as a list and the margin beside code and memory show it.
    // Key: a breakpoint's record. Physical: where it is in a physical space, as a record key (0: unmapped).
    internal sealed record PointView(V1.Breakpoint Point, int Cpu, ulong Key, ulong Physical, string Place, string Code);

    // Null while no game is loaded. Pause: why it stopped and where every CPU is; one object a stop.
    internal static (bool Loaded, V1.PauseInfo? Pause) RunStateNow() => CdpContext.Locked(CancellationToken.None, () =>
    {
        if (GameConsole.ActiveConsole?.Grpc == null) return (false, (V1.PauseInfo?)null);
        var context = CdpContext.Active(game: false);
        return (context.Loaded, context.Paused && !context.Target.Running ? Stopped(context) : null);
    });

    // The window names processors by their debugger index.
    internal static int CpuOf(GrpcAdapter target, int processor) => Array.FindIndex(target.Processors, p => p.DebugIndex == processor);

    internal static List<PointView> Points() => InProcess(context =>
    {
        GrpcAdapter target = context.Target;
        List<PointView> list = new();
        foreach (var point in ListBreakpoints(context, new(), CancellationToken.None).Breakpoints)
        {
            if (point.Kind == V1.BreakpointKind.Execute)
            {
                int cpu = (int)(point.Id >> 40) - 1;
                ulong key = point.Id & 0xFF_FFFF_FFFFUL;
                int space = (int)(key >> 32);
                var processor = target.Processors[cpu];
                byte[] code = new byte[16];
                if (space == 0) code = context.Debugger.ReadExecution(processor.DebugIndex, (uint)key, 16);
                else CopyRange(target, space - 1, (uint)key, code, new(), 0);
                string text = code.Length < Math.Max(1, processor.InstructionBytes) ? "" :
                    context.Debugger.Disassemble(processor.DebugIndex, code, 0, (uint)key, target.Isa(cpu), out _).Trim();
                list.Add(new(point, cpu, key, space != 0 ? key : target.PhysicalKey(cpu, (uint)key),
                    space == 0 ? processor.Name : SpaceName(context, space - 1), text));
            }
            else
            {
                int space = Array.FindIndex(target.Spaces, s => s.Id == point.Address!.Space);
                ulong offset = point.Address!.Address_;
                string place = SpaceName(context, space);
                if (target.Spaces[space].Bus && !target.Translate(Math.Max(0, target.Spaces[space].Cpu), (uint)offset, false, out space, out offset)) space = -1;
                list.Add(new(point, -1, 0, space < 0 ? 0 : (ulong)(space + 1) << 32 | offset, place, ""));
            }
        }
        return list;
    }, game: false);

    // `replaces`: the one it was edited from. Its count goes on when it is the same place.
    internal static V1.Breakpoint SetPoint(V1.Breakpoint point, ulong replaces = 0) => InProcess(context =>
    {
        ulong hits = 0;
        lock (context.Target.Points) if (context.Target.Points.TryGetValue(replaces, out var old)) hits = old.Hits;
        var set = SetBreakpoint(context, new() { Breakpoint = point }, CancellationToken.None).Breakpoint!;
        if (replaces != 0 && replaces != set.Id) DropPoint(context.Target, replaces);
        else if (hits != 0)
            lock (context.Target.Points) if (context.Target.Points.TryGetValue(set.Id, out var now)) now.Hits += hits;
        return set;
    }, game: false);

    internal static void RemovePoint(ulong id) => InProcess(context => DropPoint(context.Target, id), game: false);
    internal static void EnablePoint(ulong id, bool enabled) =>
        InProcess(context => SetBreakpointEnabled(context, new() { Id = id, Enabled = enabled }, CancellationToken.None), game: false);

    internal static Task StepNow(V1.StepKind kind, int cpu) => Step(new() { Kind = kind, Cpu = ActiveProcessor(cpu), Count = 1 }, CancellationToken.None);
    internal static Task RunToNow(int cpu, ulong address) => RunTo(new() { Cpu = ActiveProcessor(cpu), Address = address }, CancellationToken.None);
    internal static Task AdvanceFrame() => FrameAdvance(new() { Count = 1 }, CancellationToken.None);
    private static string ActiveProcessor(int cpu) => cpu < 0 ? throw RpcError.Unavailable("This processor cannot be stepped") :
        (GameConsole.ActiveConsole?.Grpc ?? throw RpcError.Unavailable()).Processors[cpu].Id;

    // The name the window has for a memory, or the processor whose addresses the space holds.
    internal static string SpaceName(CdpContext context, int space)
    {
        MemorySpace at = context.Target.Spaces[space];
        if (at.Bus) return context.Target.Processors[Math.Max(0, at.Cpu)].Name + " address";
        var regions = context.Debugger.MemoryRegions();
        for (int i = 0; i < regions.Length; i++)
            if (PlaceOf(context, i, regions[i]) is { } place && place.Space == space) return regions[i].Name;
        return at.Id;
    }

    // The physical space and offset a memory region of the debugger starts at: by the adapter's
    // edits, by place and size, or by name. Null: a memory no CPU or device access is watched in.
    internal static (int Space, ulong Offset)? PlaceOf(CdpContext context, int index, (string Name, uint Start, int Length, int Processor) region)
    {
        GrpcAdapter target = context.Target;
        int cpu = CpuOf(target, region.Processor), found = -1;
        ulong start = 0;
        for (int i = 0; i < target.Spaces.Length; i++)
        {
            MemorySpace space = target.Spaces[i];
            if (space.Bus || !target.CanWatch(i)) continue;
            for (uint offset = 0; offset <= 0x1000 && offset < space.Size; offset += 0x1000)
            {
                if (target.WriteRegion(i, offset) != (index, 0u) || found >= 0 && (target.Spaces[found].Cpu == cpu || space.Cpu != cpu)) continue;
                found = i;
                start = offset;
            }
        }
        if (found >= 0) return (found, start);
        string name = region.Name.ToLowerInvariant().Replace(' ', '-');
        for (int i = 0; i < target.Spaces.Length; i++)
        {
            MemorySpace space = target.Spaces[i];
            if (space.Bus || !target.CanWatch(i) || target.WriteRegion(i, 0).Region >= 0) continue;
            if (space.Size == (ulong)region.Length && space.Origin == region.Start && space.Cpu == cpu || space.Id == name ||
                space.Id == "rom" && name == "cartridge-rom") return (i, 0);
        }
        return null;
    }

    // The region and offset holding an address of a space; null when the window has no such memory.
    internal static (int Region, uint Offset)? RegionOf(CdpContext context, int space, ulong offset)
    {
        GrpcAdapter target = context.Target;
        if (target.Spaces[space].Bus && !target.Translate(Math.Max(0, target.Spaces[space].Cpu), (uint)offset, false, out space, out offset)) return null;
        var regions = context.Debugger.MemoryRegions();
        for (int i = 0; i < regions.Length; i++)
            if (PlaceOf(context, i, regions[i]) is { } place && place.Space == space && offset >= place.Offset && offset - place.Offset < (ulong)regions[i].Length)
                return (i, (uint)(offset - place.Offset));
        return null;
    }

    // Where the window's memories lie in the spaces, and the address each one starts at on its page.
    internal static List<(string Space, ulong Offset, ulong Length, uint Start)> Places() => InProcess(context =>
    {
        List<(string, ulong, ulong, uint)> list = new();
        var regions = context.Debugger.MemoryRegions();
        for (int i = 0; i < regions.Length; i++)
            if (PlaceOf(context, i, regions[i]) is { } place) list.Add((context.Target.Spaces[place.Space].Id, place.Offset, (ulong)regions[i].Length, regions[i].Start));
        return list;
    }, game: false);

    // Writes to a space, between two slices of a running console. False: not all of it could be.
    internal static bool WriteSpace(int space, ulong address, byte[] data) => InProcess(context => context.Exclusive(() =>
        WriteMemory(context, new() { Address = new() { Space = context.Target.Spaces[space].Id, Address_ = address }, Data = data }, CancellationToken.None).Written == (uint)data.Length));

    // Writes what a CPU executes at one of its own addresses.
    internal static bool WriteCode(int cpu, ulong address, byte[] data) => InProcess(context =>
    {
        if (!context.Target.Translate(cpu, (uint)address, false, out int space, out ulong offset))
            (space, offset) = (context.Target.BusSpace(cpu), address);
        return space >= 0 && WriteSpace(space, offset, data);
    });

    internal static void WritePc(int cpu, ulong address) => InProcess(context => context.Exclusive(() =>
        WriteRegister(context, new() { Cpu = context.Target.Processors[cpu].Id, Register = "pc", Value = new() { U64 = address } }, CancellationToken.None)));

    // One instruction in the CPU's own syntax, as its disassembler prints it.
    internal static bool CanAssemble(GrpcAdapter target, int cpu) => cpu >= 0 && IsaAssembler.For(target.Isa(cpu)) != null;
    internal static byte[] AssembleOne(GrpcAdapter target, int cpu, string text, ulong address)
    {
        var reply = Assemble(new() { Isa = target.Isa(cpu), Source = text, Address = address }, CancellationToken.None);
        return reply.Errors.Count == 0 && reply.Data.Length != 0 ? reply.Data : throw RpcError.Invalid(reply.Errors.Count != 0 ? reply.Errors[0].Message : "No instruction");
    }

    internal static bool SpaceBigEndian(GrpcAdapter target, int space) => IsBigEndian(target, space);

    // The search there is, a remote client's too, with its results from `offset` on and their
    // values now. Null when there is none, or a scan still runs.
    // Types: of each result, where the search is of any size (Type unspecified).
    internal static (V1.SearchResultsReply Page, V1.ScanValueType Type, List<V1.ScanValueType> Types, uint Scans, bool CanUndo)? SearchPage(ulong offset, uint limit)
    {
        if (!Monitor.TryEnter(searchLock)) return null;
        try
        {
            if (search?.Owner.Active != true) return null;
            List<V1.ScanValueType> types = new();
            return (SearchResults(new() { Offset = offset, Limit = limit }, CancellationToken.None, types), search.Type, types, search.Count, search.Scans.Count > 1);
        }
        finally { Monitor.Exit(searchLock); }
    }

    internal static void BeginSearch(V1.StartSearchRequest request, PatternRules? rules) => StartSearch(request, CancellationToken.None, rules);
    internal static void ContinueSearch(V1.NextSearchRequest request, PatternRules? rules) => NextSearch(request, CancellationToken.None, rules);
    internal static void UndoScan()
    {
        lock (searchLock)
        {
            var now = CurrentSearch();
            if (now.Scans.Count < 2) return;
            now.Scans.RemoveAt(now.Scans.Count - 1);
            now.Count--;
        }
    }
    internal static Task StopGame() => UnloadGame(CancellationToken.None);

    // The game's slots. Saved: when, null while a slot is empty.
    internal sealed record StateView(string Name, DateTime? Saved);
    internal static List<StateView> States() => InProcess(context =>
    {
        if (!context.Target.SupportsGameplayControls) throw RpcError.Unsupported();
        List<StateView> list = new();
        string[]? names = null;
        for (int i = 0; i < StateSlots; i++)
        {
            string path = context.Target.StatePath(i);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { list.Add(new("", null)); continue; }
            names ??= SidePanel.ReadSlotNames(Path.GetDirectoryName(path) ?? "");
            list.Add(new(names[i] == $"Slot {i}" ? "" : names[i], File.GetLastWriteTime(path)));
        }
        return list;
    });
    internal static Task TransferSlot(bool save, int slot) => save
        ? SaveState(new() { Slot = (uint)slot }, CancellationToken.None) : LoadState(new() { Slot = (uint)slot }, CancellationToken.None);
    internal static void DeleteSlot(int slot) => InProcess(context => DeleteState(context, new() { Slot = (uint)slot }, CancellationToken.None));

    internal static async Task<byte[]> CapturePicture() => (await Screenshot(new() { Format = V1.ImageFormat.Png }, CancellationToken.None)).Data;

    // Memories to search or save, as spaces: not a processor's addresses, and not one memory twice.
    internal static List<(int Space, string Name, bool Writable)> Memories() => InProcess(context =>
    {
        List<(int, string, bool)> list = new();
        MemorySpace[] spaces = context.Target.Spaces;
        for (int i = 0; i < spaces.Length; i++) if (!spaces[i].Bus && !IsView(spaces, i)) list.Add((i, SpaceName(context, i), spaces[i].Writable));
        return list;
    }, game: false);

    // Each writable memory in turn.
    internal static void CopyMemories(Action<string, ReadOnlyMemory<byte>> take)
    {
        Owner owner = InProcess(Owner.Of);
        foreach (var (space, name, writable) in Memories())
        {
            if (!writable) continue;
            MemoryImage image = CopyMemory(owner, [new Region(space, 0, (int)owner.Target.Spaces[space].Size)], CancellationToken.None)[0];
            if (image.Readable != 0) take(name, image.Data.AsMemory(0, image.Region.Length));
        }
    }

    internal static void EndSearch() { lock (searchLock) search = null; }
}
