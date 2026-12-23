using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Storage and Expansions: save media in the console's slots, and hardware added to it.
internal static partial class Cdp
{
    // Raised by every change of a slot or an expansion: what Describe says is then different.
    private static ulong hardwareChanges;
    // Slots whose new option waits for a reset: setting the old one again takes it back.
    private static readonly HashSet<(GrpcAdapter Target, string Slot)> waiting = new();

    private static void RegisterStorage()
    {
        Handle<V1.ListStorageRequest, V1.ListStorageReply>("Storage/List", Locked<V1.ListStorageRequest, V1.ListStorageReply>(ListStorage, game: false));
        Handle<V1.CreateStorageRequest, V1.CreateStorageReply>("Storage/Create", Locked<V1.CreateStorageRequest, V1.CreateStorageReply>(CreateStorage, game: false));
        Handle<V1.InsertStorageRequest, V1.InsertStorageReply>("Storage/Insert", Locked<V1.InsertStorageRequest, V1.InsertStorageReply>(InsertStorage, game: false));
        Handle<V1.EjectStorageRequest, V1.EjectStorageReply>("Storage/Eject", Locked<V1.EjectStorageRequest, V1.EjectStorageReply>(EjectStorage, game: false));
        Handle<V1.FlushStorageRequest, V1.FlushStorageReply>("Storage/Flush", Locked<V1.FlushStorageRequest, V1.FlushStorageReply>(FlushStorage, game: false));
        Handle<V1.ListExpansionsRequest, V1.ListExpansionsReply>("Expansions/List", Locked<V1.ListExpansionsRequest, V1.ListExpansionsReply>(ListExpansions, game: false));
        Handle<V1.SetExpansionRequest, V1.SetExpansionReply>("Expansions/Set", (request, cancel) => Task.FromResult(SetExpansion(request, cancel)));
    }

    // A console's refusal as the protocol's.
    private static T Refusing<T>(Func<T> work)
    {
        try { return work(); }
        catch (ArgumentException error) { throw RpcError.Invalid(error.Message); }
        catch (InvalidOperationException error) { throw RpcError.Unavailable(error.Message); }
        catch (NotSupportedException) { throw RpcError.Unsupported(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw RpcError.Unavailable(error.Message); }
    }

    private static V1.StorageMedium Medium(StorageMediumInfo medium) =>
        new() { Path = medium.Path, Format = medium.Format, Size = medium.Size, ReadOnly = medium.ReadOnly };

    private static V1.StorageSlot StorageSlot(StorageSlotInfo slot)
    {
        var item = new V1.StorageSlot { Id = slot.Id, Name = slot.Name, Kind = (V1.StorageKind)slot.Kind, HotSwap = slot.HotSwap, ProvidedBy = slot.ProvidedBy };
        foreach (var format in slot.Formats)
        {
            var kind = new V1.StorageFormat { Id = format.Id, Name = format.Name };
            kind.Sizes.AddRange(format.Sizes);
            kind.Extensions.AddRange(format.Extensions);
            item.Formats.Add(kind);
        }
        if (slot.Current is { } medium) item.Current = Medium(medium);
        return item;
    }

    private static V1.ExpansionSlot ExpansionSlot(ExpansionSlotInfo slot)
    {
        var item = new V1.ExpansionSlot { Id = slot.Id, Name = slot.Name, Location = slot.Location, Current = slot.Current };
        foreach (var option in slot.Options)
        {
            var choice = new V1.ExpansionOption { Id = option.Id, Name = option.Name, Description = option.Description, RequiresReset = option.RequiresReset };
            choice.AddsStorage.AddRange(option.AddsStorage ?? []);
            item.Options.Add(choice);
        }
        return item;
    }

    private static V1.ListStorageReply ListStorage(CdpContext context, V1.ListStorageRequest request, CancellationToken cancel)
    {
        var reply = new V1.ListStorageReply();
        foreach (var slot in Refusing(context.Target.StorageSlots)) reply.Slots.Add(StorageSlot(slot));
        return reply;
    }

    private static StorageSlotInfo FindStorage(CdpContext context, string id)
    {
        var slots = Refusing(context.Target.StorageSlots);
        if (slots.Length == 0) throw RpcError.Unsupported();
        return Array.Find(slots, s => s.Id == id) ?? throw new RpcError(5, "Unknown storage slot");
    }

    private static string StoragePath(string path) =>
        Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : throw RpcError.Invalid("Give a full path on this machine");

    private static void StorageChanged(string slot)
    {
        hardwareChanges++;
        Publish(e => e.StorageChanged = new V1.StorageChanged { Slot = slot });
        GrpcServer.NotifyChanged();
    }

    private static V1.CreateStorageReply CreateStorage(CdpContext context, V1.CreateStorageRequest request, CancellationToken cancel)
    {
        var slot = FindStorage(context, request.Slot);
        var format = request.Format.Length == 0 && slot.Formats.Length == 1 ? slot.Formats[0]
            : Array.Find(slot.Formats, f => f.Id == request.Format) ?? throw RpcError.Invalid("Unknown storage format");
        ulong size = request.Size == 0 && format.Sizes.Length != 0 ? format.Sizes[0] : request.Size;
        if (format.Sizes.Length != 0 && !format.Sizes.Contains(size)) throw RpcError.Invalid("Not a size of this format");
        string path = StoragePath(request.Path);
        // Never over something that is there.
        if (Path.Exists(path)) throw new RpcError(6, "A file is there already");
        if (!Directory.Exists(Path.GetDirectoryName(path))) throw RpcError.Invalid("No such folder");
        Refusing(() => { context.Target.CreateStorage(slot.Id, format.Id, size, path); return 0; });
        if (!request.Insert) return new V1.CreateStorageReply { Medium = Medium(new StorageMediumInfo(path, format.Id, size)) };
        return new V1.CreateStorageReply { Medium = Insert(context, slot.Id, path, format.Id, readOnly: false) };
    }

    private static V1.StorageMedium Insert(CdpContext context, string slot, string path, string format, bool readOnly)
    {
        Refusing(() => { context.Target.InsertStorage(slot, path, format, readOnly); return 0; });
        StorageChanged(slot);
        // Where a slot takes a medium only at the next reset, it does not show it yet.
        return FindStorage(context, slot).Current is { } medium && string.Equals(medium.Path, path, StringComparison.OrdinalIgnoreCase)
            ? Medium(medium) : new V1.StorageMedium { Path = path, Format = format, ReadOnly = readOnly };
    }

    private static V1.InsertStorageReply InsertStorage(CdpContext context, V1.InsertStorageRequest request, CancellationToken cancel)
    {
        var slot = FindStorage(context, request.Slot);
        if (request.Format.Length != 0 && !slot.Formats.Any(f => f.Id == request.Format)) throw RpcError.Invalid("Unknown storage format");
        string path = StoragePath(request.Path);
        if (!Path.Exists(path)) throw new RpcError(5, "No such file");
        return new V1.InsertStorageReply { Medium = Insert(context, slot.Id, path, request.Format, request.ReadOnly) };
    }

    private static V1.EjectStorageReply EjectStorage(CdpContext context, V1.EjectStorageRequest request, CancellationToken cancel)
    {
        var slot = FindStorage(context, request.Slot);
        // An empty slot too: a medium may be on its way in, or wait for the next reset.
        Refusing(() => { context.Target.EjectStorage(slot.Id); return 0; });
        StorageChanged(slot.Id);
        return new V1.EjectStorageReply();
    }

    private static V1.FlushStorageReply FlushStorage(CdpContext context, V1.FlushStorageRequest request, CancellationToken cancel)
    {
        var slots = request.Slot.Length != 0 ? [FindStorage(context, request.Slot)] : Refusing(context.Target.StorageSlots);
        if (slots.Length == 0) throw RpcError.Unsupported();
        foreach (var slot in slots)
            if (slot.Current is { ReadOnly: false }) Refusing(() => { context.Target.FlushStorage(slot.Id); return 0; });
        return new V1.FlushStorageReply();
    }

    private static V1.ListExpansionsReply ListExpansions(CdpContext context, V1.ListExpansionsRequest request, CancellationToken cancel)
    {
        var reply = new V1.ListExpansionsReply();
        foreach (var slot in Refusing(context.Target.ExpansionSlots)) reply.Slots.Add(ExpansionSlot(slot));
        return reply;
    }

    private static V1.SetExpansionReply SetExpansion(V1.SetExpansionRequest request, CancellationToken cancel)
    {
        bool pending = CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active(game: false);
            var slots = Refusing(context.Target.ExpansionSlots);
            if (slots.Length == 0) throw RpcError.Unsupported();
            var slot = Array.Find(slots, s => s.Id == request.Slot) ?? throw new RpcError(5, "Unknown expansion slot");
            if (!slot.Options.Any(o => o.Id == request.Option)) throw RpcError.Invalid("Unknown expansion option");
            bool same = slot.Current == request.Option;
            if (!waiting.Remove((context.Target, slot.Id)) && same) return false;
            bool waits = Refusing(() => context.Target.SetExpansion(slot.Id, request.Option)) && context.Loaded && !same;
            if (waits) waiting.Add((context.Target, slot.Id));
            hardwareChanges++;
            return waits;
        });
        GrpcServer.NotifyChanged();
        if (!pending || !request.Reset) return new V1.SetExpansionReply { PendingReset = pending };
        Reset(new V1.ResetRequest { Hard = true }, cancel);
        return new V1.SetExpansionReply();
    }
}
