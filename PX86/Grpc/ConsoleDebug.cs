namespace PX86.Grpc;

internal sealed partial class ConsoleDebug(GrpcAdapter target, IConsoleBackend console, CancellationToken cancellation)
{
    private const string Prefix = "/consoledbg.v1.";
    private const string Extension = "px86.v1.Emulator";
    private static readonly HashSet<string> Routes =
    [
        Prefix + "Target/Hello", Prefix + "Target/Describe", Prefix + "Target/ListSystems",
        Prefix + "Session/Status", Prefix + "Execution/Pause", Prefix + "Execution/Resume",
        Prefix + "Execution/Step", Prefix + "Execution/Reset",
        Prefix + "Breakpoints/Set", Prefix + "Breakpoints/List", Prefix + "Breakpoints/Remove",
        Prefix + "Memory/Read", Prefix + "Memory/ReadMany", Prefix + "Memory/Write",
        Prefix + "Registers/Read", Prefix + "Registers/Write", Prefix + "Code/Disassemble",
        Prefix + "State/Save", Prefix + "State/Load", Prefix + "Threads/CallStack",
        Prefix + "Media/Screenshot", Prefix + "Input/Set", Prefix + "Input/Release",
        "/" + Extension + "/AudioState", "/" + Extension + "/SetAudioMuted",
        "/" + Extension + "/SetLimiter", "/" + Extension + "/Fps",
        "/" + Extension + "/PadState", "/" + Extension + "/ClearBreakpoints",
        "/" + Extension + "/DiscInfo", "/" + Extension + "/DecodeEthernet"
    ];

    internal static bool Supports(string path) => Routes.Contains(path);
    private static GrpcAdapter? previous;
    private static string lastGame = "";
    private static ulong revision;
    private bool Paused => console.DebuggerWindow?.Paused == true;
    private bool Loaded => target.Running || Paused;
    private IConsoleDebugger Debugger => console.DebuggerWindow ?? throw RpcError.Unsupported();

    // A Pause reply includes the PCs at the stop. Wait on the requesting
    // client task only, outside the page lock and the emulation thread.
    internal static async Task<Reply> ChangeRunState(bool pause, CancellationToken cancel)
    {
        var backend = GameConsole.ActiveConsole;
        if (backend?.Grpc is not { SupportsStep: true } adapter) throw RpcError.Unavailable();
        var session = new ConsoleDebug(adapter, backend, cancel);
        bool queued = false;
        int resumes = Volatile.Read(ref CrossThreadCMD.ResumeCompletions);
        while (true)
        {
            lock (UnifiedMemory.PageLock)
            {
                cancel.ThrowIfCancellationRequested();
                if (backend != GameConsole.ActiveConsole || (!queued && !session.Loaded)) throw RpcError.Unavailable();
                if (!pause && queued && resumes != Volatile.Read(ref CrossThreadCMD.ResumeCompletions))
                {
                    if (!session.Loaded) throw RpcError.Unavailable();
                    return new();
                }
                if (pause ? session.Paused && !adapter.Running : !session.Paused && adapter.Running)
                {
                    if (!pause) return new();
                    UnifiedMemory.Commit();
                    return new Reply().Message(1, session.PauseInfo(1, 0));
                }
                if (!queued)
                {
                    Accepted(pause ? CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause) : CrossThreadCMD.SendUI("resume"));
                    queued = true;
                }
            }
            await Task.Delay(5, cancel);
        }
    }

    internal static Reply Dispatch(string path, Request request, out bool changed, CancellationToken cancel)
    {
        changed = false;
        var backend = GameConsole.ActiveConsole;
        var adapter = backend?.Grpc;
        if (path == Prefix + "Target/Hello")
        {
            string[] versions = request.Strings(2).ToArray();
            if (versions.Length != 0 && !versions.Any(v => v.Split('.')[0] == "1"))
                throw RpcError.Unavailable("PX86 speaks CDP 1.0");
            var hello = new Reply().Text(1, "1.0").Text(2, "PX86")
                .Text(3, typeof(GameConsole).Assembly.GetName().Version?.ToString() ?? "")
                .Number(4, (uint)Array.MaxLength);
            foreach (var service in Routes.Select(route => route.Split('/')[1]).Distinct())
                hello.Text(5, service);
            return hello;
        }
        if (path == Prefix + "Target/ListSystems")
        {
            Reply list = new();
            foreach (var item in GameConsole.GrpcAdapters)
                list.Message(1, new Reply().Message(1, SystemInfo(item)).Flag(2, true));
            return list.Text(2, adapter?.SystemId ?? "");
        }
        if (adapter == null || backend == null)
        {
            if (path == Prefix + "Session/Status") return new Reply().Number(1, 1);
            throw RpcError.Unavailable("No active debug target");
        }

        var session = new ConsoleDebug(adapter, backend, cancel);
        string game = session.Loaded ? adapter.GamePath : "";
        if (previous != adapter || lastGame != game)
        {
            previous = adapter;
            lastGame = game;
            revision++;
        }
        string call = path.StartsWith(Prefix, StringComparison.Ordinal) ? path[Prefix.Length..] : path[(Extension.Length + 2)..];
        if (call == "Target/Describe") return session.Describe();
        if (call == "Session/Status")
        {
            var reply = new Reply().Number(1, session.Paused ? 3UL : session.Loaded ? 2UL : 1UL)
                .Flag(5, session.Loaded).Number(6, revision);
            if (session.Paused)
            {
                UnifiedMemory.Commit();
                reply.Message(2, session.PauseInfo(0, 0));
            }
            return reply;
        }
        if (call is "SetAudioMuted" or "AudioState")
        {
            if (call == "SetAudioMuted") GameConsole.Audio.Muted = request.Flag(1);
            return new Reply().Flag(1, GameConsole.Audio.Muted);
        }
        if (!session.Loaded && call is not ("Breakpoints/List" or "Breakpoints/Set" or "Breakpoints/Remove" or "ClearBreakpoints"))
            throw RpcError.Unavailable();
        UnifiedMemory.Commit();
        var result = session.Invoke(call, request);
        changed = call is "Breakpoints/Set" or "Breakpoints/Remove" or "ClearBreakpoints" or
            "Execution/Step" or "Execution/Reset" or "Registers/Write" or "Memory/Write";
        return result;
    }

    private Reply Invoke(string call, Request r)
    {
        switch (call)
        {
            case "Execution/Step":
                int cpu = Cpu(r.Text(1));
                ulong kind = r.Number(2);
                if (!target.SupportsStep || kind > 2 || (kind == 2 && !target.SupportsStepOver))
                    throw RpcError.Unsupported();
                uint count = Math.Max(1u, checked((uint)r.Number(3)));
                RequirePaused();
                for (uint i = 0; i < count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (GameConsole.ActiveConsole != console || !Paused || Pc(cpu) == ulong.MaxValue || !target.Step(cpu, kind == 2))
                        throw RpcError.Unavailable("CPU cannot step");
                }
                return new Reply().Message(1, PauseInfo(4, cpu));
            case "Execution/Reset":
                if (!target.SupportsGameplayControls || r.Flag(1)) throw RpcError.Unsupported();
                Accepted(Paused ? CrossThreadCMD.SendUI("restart") : CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart));
                return new();
            case "Breakpoints/Set": case "Breakpoints/Remove": case "Breakpoints/List": case "ClearBreakpoints":
                return Breakpoint(call, r);
            case "Memory/Read": case "Memory/ReadMany": case "Memory/Write": return Memory(call, r);
            case "Registers/Read": case "Registers/Write": return Registers(r, call == "Registers/Write");
            case "Code/Disassemble": return Disassemble(r);
            case "Input/Set": case "Input/Release": case "PadState": return Input(call, r);
            case "Media/Screenshot": return Screenshot(r);
            case "Threads/CallStack":
                if (!target.SupportsStack || r.Text(2).Length > 0) throw RpcError.Unsupported();
                RequirePaused();
                List<(uint Entry, uint PC, uint SP, uint Size)> frames = [];
                if (!target.Stack(Cpu(r.Text(1)), frames)) throw RpcError.Unavailable("No stack");
                Reply stack = new();
                foreach (var f in frames)
                    stack.Message(1, new Reply().Number(1, f.PC).Number(2, f.SP).Number(3, f.Entry).Number(5, f.Size));
                return stack;
            case "SetLimiter" when target.SupportsGameplayControls:
                console.SetFpsLimit(r.Flag(1));
                return new();
            case "Fps" when target.Fps is float fps: return new Reply().Double(1, fps);
            case "DiscInfo" when target.GameVersion() is string version:
                return new Reply().Text(1, version).Text(2, target.ExecutableId() ?? "");
            case "DecodeEthernet" when target.SupportsDiscInfo:
                return new Reply().Text(1, target.DecodeFrame(r.Bytes(1).ToArray()) ?? throw RpcError.Invalid());
            default: throw RpcError.Unsupported();
        }
    }

    private static void Accepted(bool success)
    {
        if (!success) throw RpcError.Unavailable("Console command queue is busy");
    }

    private void RequirePaused()
    {
        if (!Paused || CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
            throw RpcError.Unavailable("Pause the console and wait until it is idle");
    }

    private int Cpu(string id)
    {
        if (id.Length == 0) return 0;
        int index = Array.FindIndex(target.Processors, p => p.Id == id);
        return index >= 0 ? index : throw RpcError.Invalid("Unknown CPU");
    }

    private ulong Pc(int cpu) => Debugger.ExecutionPC(target.Processors[cpu].DebugIndex);

    private Reply PauseInfo(ulong reason, int cpu)
    {
        int hit = reason is 0 or 1 ? target.BreakpointCpu : -1;
        if (hit >= 0)
        {
            reason = 2;
            cpu = hit;
        }
        Reply pause = new Reply().Number(1, reason).Text(2, target.Processors[cpu].Id);
        for (int i = 0; i < target.Processors.Length; i++)
        {
            ulong pc = Pc(i);
            if (i == hit && pc <= uint.MaxValue)
            {
                lock (target.BreakpointLock)
                    if (target.Breakpoints[i].ContainsKey((uint)pc))
                        pause.Number(4, ((ulong)(i + 1) << 32) | pc);
            }
            if (pc != ulong.MaxValue)
                pause.Message(3, new Reply().Text(1, target.Processors[i].Id).Number(2, pc));
        }
        return pause;
    }
}
