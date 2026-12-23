using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Choosing the console and its game, through the same owner-thread mailbox as the UI.
internal static partial class Cdp
{
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(60);

    private static void RegisterGames()
    {
        Handle<V1.SelectSystemRequest, V1.SelectSystemReply>("Target/SelectSystem", (request, cancel) =>
            Task.FromResult(CdpContext.Locked(cancel, () => SelectSystem(request.System))));
        Handle<V1.LoadGameRequest, V1.LoadGameReply>("Target/LoadGame", LoadGame);
        Handle<V1.UnloadGameRequest, V1.UnloadGameReply>("Target/UnloadGame", async (_, cancel) =>
        {
            await UnloadGame(cancel);
            return new V1.UnloadGameReply();
        });
    }

    private static Consoles SystemType(string id)
    {
        foreach (var (type, adapter) in GameConsole.GrpcTargets)
            if (adapter.SystemId == id) return type;
        throw RpcError.Invalid($"Unknown system: {id} (this run serves the systems ListSystems reports)");
    }

    private static bool GameLoaded => GameConsole.ActiveConsole is { } console &&
        (console.Grpc?.Running == true || console.DebuggerWindow?.Paused == true);

    // Only between games: a loaded game keeps its console.
    private static V1.SelectSystemReply SelectSystem(string id)
    {
        Consoles type = SystemType(id);
        if (GameConsole.ActiveConsole != null && GameConsole.ActiveType == type) return new V1.SelectSystemReply();
        if (GameLoaded || CrossThreadCMD.UI_MSG_READY) throw RpcError.Unavailable("Unload the game first");
        GameConsole.SwitchConsoles(type);
        GrpcServer.NotifyChanged();
        return new V1.SelectSystemReply();
    }

    private static async Task<V1.LoadGameReply> LoadGame(V1.LoadGameRequest request, CancellationToken cancel)
    {
        string path = request.Path;
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) throw RpcError.Invalid("Invalid game path");
        path = Path.GetFullPath(path);
        if (!File.Exists(path) && !Directory.Exists(path)) throw new RpcError(5, "Game not found");
        Consoles type = request.System.Length != 0 ? SystemType(request.System)
            : CdpLaunch.ConsoleForGameFile(path) ?? throw RpcError.Invalid("This game's system is not clear from its file type: give system");
        // A run started with -console registers that console alone (see ListSystems): refuse
        // before the running game is stopped.
        if (!GameConsole.GrpcTargets.Any(entry => entry.Type == type))
            throw RpcError.Unavailable($"This game's console ({type}) is not part of this run");

        // Firmware for this game alone: read in place of the console's settings until it ends.
        var (folder, files) = GameConsole.GrpcTargets.First(entry => entry.Type == type).Adapter.Firmware;
        Dictionary<string, string> firmware = new();
        foreach (var (name, file) in request.Firmware)
        {
            var setting = Array.Find(files, f => f.Name == name);
            if (setting.Key == null) throw RpcError.Invalid(files.Length == 0 ? "This system takes no firmware"
                : $"Unknown firmware '{name}': this system takes {string.Join(", ", files.Select(f => f.Name))}");
            if (string.IsNullOrWhiteSpace(file) || file.Contains('\0')) throw RpcError.Invalid("Invalid firmware path");
            string full = Path.GetFullPath(file);
            if (!File.Exists(full)) throw new RpcError(5, $"Firmware not found: {name}");
            firmware[setting.Key] = full;
            if (setting.Enable != null) firmware[setting.Enable] = "1";
        }

        // A launch on its way (the command line's, the UI's) finishes first.
        var deadline = DateTime.UtcNow + LaunchTimeout;
        while (!GameLoaded && (CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.UIHandling) && DateTime.UtcNow < deadline) await Task.Delay(10, cancel);
        if (GameLoaded) await UnloadGame(cancel);
        int handled;
        lock (UnifiedMemory.PageLock)
        {
            cancel.ThrowIfCancellationRequested();
            if (GameLoaded || CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.UIHandling) throw RpcError.Unavailable("Console command queue is busy");
            GameConsole.SwitchConsoles(type);
            if (GameConsole.ActiveConsole == null || GameConsole.ActiveType != type) throw RpcError.Unavailable("Console is unavailable");
            handled = Volatile.Read(ref CrossThreadCMD.UICompletions);
            // Waiting for the console's loop, so nothing of the game runs before it.
            if (request.StartPaused)
            {
                CdpContext.Accepted(CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause));
                pendingReason = V1.PauseReason.GameLoaded;
            }
            global::PX86.Settings.SetForGame(folder, firmware);
            CdpContext.Accepted(CrossThreadCMD.SendUI("play_rom", path, Path.GetFileNameWithoutExtension(path)));
        }

        // Started once the console runs this game; failed when the owner thread finished the command first.
        deadline = DateTime.UtcNow + LaunchTimeout;
        while (true)
        {
            await Task.Delay(10, cancel);
            lock (UnifiedMemory.PageLock)
            {
                var console = GameConsole.ActiveConsole;
                if (console?.Grpc is { } adapter && GameConsole.ActiveType == type && GameLoaded &&
                    (!request.StartPaused || console.DebuggerWindow?.Paused == true && !adapter.Running) &&
                    string.Equals(Path.GetFullPath(adapter.GamePath), path, StringComparison.OrdinalIgnoreCase))
                {
                    GrpcServer.NotifyChanged();
                    return new V1.LoadGameReply { Game = new V1.Game { Title = adapter.Title, Serial = adapter.Serial, Path = adapter.GamePath } };
                }
                if (Volatile.Read(ref CrossThreadCMD.UICompletions) != handled)
                {
                    if (request.StartPaused && CrossThreadCMD.GameCMD == (int)CrossThreadCMD.CMD.Pause)
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                    if (request.StartPaused) pendingReason = V1.PauseReason.Requested;
                    global::PX86.Settings.SetForGame(null, null);
                    string error = console?.ReadError() ?? "";
                    throw RpcError.Unavailable(error.Length != 0 ? error : "Unable to load the game");
                }
            }
            if (DateTime.UtcNow > deadline) throw RpcError.Unavailable("The game did not start");
        }
    }

    // A paused game resumes first: stopping is the running console's own command. Done once the
    // owner thread has finished both the command that ran the game and the console's "stop".
    private static async Task UnloadGame(CancellationToken cancel)
    {
        if (!GameLoaded) return;
        if (GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true) await ChangeRunState(pause: false, cancel);
        bool queued = false;
        int handled = 0;
        var deadline = DateTime.UtcNow + LaunchTimeout;
        while (true)
        {
            lock (UnifiedMemory.PageLock)
            {
                cancel.ThrowIfCancellationRequested();
                if (queued && !GameLoaded && !CrossThreadCMD.UI_MSG_READY && CrossThreadCMD.GameCMD == (int)CrossThreadCMD.CMD.None &&
                    Volatile.Read(ref CrossThreadCMD.UICompletions) - handled >= 2)
                {
                    GrpcServer.NotifyChanged();
                    return;
                }
                if (!queued && GameLoaded)
                {
                    handled = Volatile.Read(ref CrossThreadCMD.UICompletions);
                    queued = CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
                }
            }
            if (DateTime.UtcNow > deadline) throw RpcError.Unavailable("The game did not stop");
            await Task.Delay(10, cancel);
        }
    }
}
