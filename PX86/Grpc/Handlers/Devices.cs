using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Save states through the console's own slots and state transfer.
internal static partial class Cdp
{
    private const int StateSlots = 10;

    private static void RegisterDevices()
    {
        Handle<V1.SaveStateRequest, V1.SaveStateReply>("State/Save", SaveState);
        Handle<V1.LoadStateRequest, V1.LoadStateReply>("State/Load", LoadState);
        Handle<V1.ListStatesRequest, V1.ListStatesReply>("State/List", Locked<V1.ListStatesRequest, V1.ListStatesReply>(ListStates));
        Handle<V1.DeleteStateRequest, V1.DeleteStateReply>("State/Delete", Locked<V1.DeleteStateRequest, V1.DeleteStateReply>(DeleteState));
    }

    // A state's screenshot lies beside it.
    private static string PicturePath(string state) => state + ".png";

    private static V1.StateEntry StateEntry(string path, uint? slot)
    {
        FileInfo file = new(path), picture = new(PicturePath(path));
        return new V1.StateEntry
        {
            // One left from an older state of the slot is not this state's.
            Thumbnail = picture.Exists && picture.LastWriteTimeUtc >= file.LastWriteTimeUtc ? File.ReadAllBytes(picture.FullName) : [],
            Slot = slot, Path = path, Size = (ulong)file.Length,
            CreatedUnixMs = (ulong)new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds()
        };
    }

    private static string SlotPath(CdpContext context, uint slot)
    {
        if (slot >= StateSlots) throw RpcError.Invalid("Specify a slot from 0 to 9 or a path");
        string path = context.Target.StatePath((int)slot);
        if (string.IsNullOrWhiteSpace(path)) throw RpcError.Unsupported();
        return path;
    }

    private static async Task<V1.SaveStateReply> SaveState(V1.SaveStateRequest request, CancellationToken cancel)
    {
        // The picture first: the state then holds that frame or one just after it. A paused console
        // presents nothing: its state goes without one.
        byte[] picture = [];
        if (request.WithScreenshot && GameConsole.ActiveConsole?.DebuggerWindow?.Paused != true)
            picture = (await Screenshot(new V1.ScreenshotRequest { Format = V1.ImageFormat.Png }, cancel)).Data;
        if (request.TargetCase == V1.SaveStateRequest.TargetOneofCase.Inline)
            return await ThroughFile(cancel, async file =>
            {
                await TransferState(save: true, null, file, cancel);
                var inline = StateEntry(file, null);
                inline.Path = "";
                inline.Thumbnail = picture;
                return new V1.SaveStateReply { State = inline, Data = File.ReadAllBytes(file) };
            });
        uint? slot = request.TargetCase == V1.SaveStateRequest.TargetOneofCase.Slot ? request.Slot : null;
        string path = await TransferState(save: true, slot, request.TargetCase == V1.SaveStateRequest.TargetOneofCase.Path ? request.Path : null, cancel);
        if (picture.Length != 0) File.WriteAllBytes(PicturePath(path), picture);
        return new V1.SaveStateReply { State = StateEntry(path, slot) };
    }

    private static async Task<V1.LoadStateReply> LoadState(V1.LoadStateRequest request, CancellationToken cancel)
    {
        if (request.SourceCase == V1.LoadStateRequest.SourceOneofCase.Data)
            await ThroughFile(cancel, file =>
            {
                File.WriteAllBytes(file, request.Data ?? []);
                return TransferState(save: false, null, file, cancel);
            });
        else
            await TransferState(save: false, request.SourceCase == V1.LoadStateRequest.SourceOneofCase.Slot ? request.Slot : null,
                request.SourceCase == V1.LoadStateRequest.SourceOneofCase.Path ? request.Path : null, cancel);
        GrpcServer.NotifyChanged();
        return new V1.LoadStateReply();
    }

    // The consoles save and load files: inline states pass through one beside the game's slots,
    // where a console may keep data its states share (Xbox: the HDD cache clusters, which such a
    // state names but does not hold).
    private static async Task<T> ThroughFile<T>(CancellationToken cancel, Func<string, Task<T>> work)
    {
        string folder = CdpContext.Locked(cancel, () => Path.GetDirectoryName(Path.GetFullPath(SlotPath(CdpContext.Active(game: false), 0)))!);
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"Inline.{Guid.NewGuid():N}.sav");
        try { return await work(file); }
        finally { File.Delete(file); }
    }

    // Queued on the console's thread (running or paused); completes when the transfer has.
    private static async Task<string> TransferState(bool save, uint? slot, string? file, CancellationToken cancel)
    {
        Task<bool> completed;
        string path = "";
        completed = CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active(game: false);
            if (!context.Target.SupportsGameplayControls) throw RpcError.Unsupported();
            if (slot.HasValue == (file != null)) throw RpcError.Invalid("Specify a slot from 0 to 9 or a path");
            path = slot is uint number ? SlotPath(context, number) : file!;
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) throw RpcError.Invalid("Invalid save state path");
            if (!save && !File.Exists(path)) throw new RpcError(5, "Save state not found");
            if (!context.Paused && !context.Target.Running) throw RpcError.Unavailable();
            return CrossThreadCMD.QueueState(context.Console, path, save, context.Paused)
                ?? throw RpcError.Unavailable("Console command queue is busy");
        });
        try
        {
            if (!await completed.WaitAsync(cancel)) throw RpcError.Unavailable(save ? "Save failed" : "Load failed");
        }
        finally { CrossThreadCMD.CancelState(completed); }
        return path;
    }

    private static V1.ListStatesReply ListStates(CdpContext context, V1.ListStatesRequest request, CancellationToken cancel)
    {
        if (!context.Target.SupportsGameplayControls) throw RpcError.Unsupported();
        var reply = new V1.ListStatesReply();
        for (uint slot = 0; slot < StateSlots; slot++)
        {
            string path = context.Target.StatePath((int)slot);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) reply.States.Add(StateEntry(path, slot));
        }
        return reply;
    }

    private static V1.DeleteStateReply DeleteState(CdpContext context, V1.DeleteStateRequest request, CancellationToken cancel)
    {
        if (!context.Target.SupportsGameplayControls) throw RpcError.Unsupported();
        string path = request.TargetCase switch
        {
            V1.DeleteStateRequest.TargetOneofCase.Slot => SlotPath(context, request.Slot!.Value),
            V1.DeleteStateRequest.TargetOneofCase.Path => request.Path!,
            _ => throw RpcError.Invalid("Specify a slot from 0 to 9 or a path")
        };
        // Only the console's own save states: never an arbitrary file a client names.
        string folder = Path.GetDirectoryName(Path.GetFullPath(SlotPath(context, 0))) ?? "";
        string full = Path.GetFullPath(path);
        if (folder.Length == 0 || !full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new RpcError(7, "Only this console's save states can be deleted");
        if (!File.Exists(full)) throw new RpcError(5, "Save state not found");
        File.Delete(full);
        File.Delete(PicturePath(full));
        return new V1.DeleteStateReply();
    }
}
