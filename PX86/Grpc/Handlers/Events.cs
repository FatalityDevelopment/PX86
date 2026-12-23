using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Session.Events: what changed, numbered, kept in a ring so a client can resume after a number.
// A watcher started with the first subscriber turns run-state and description changes into events;
// console output arrives through ConsoleOutput.Line.
internal static partial class Cdp
{
    private const int EventCapacity = 1024;
    private static readonly V1.Event[] events = new V1.Event[EventCapacity];
    private static ulong eventSequence;
    private static readonly object eventLock = new();
    private static readonly SemaphoreSlim eventSignal = new(0, int.MaxValue);
    private static int eventWaiters, eventSubscribers;
    private static Task? watcher;
    private static CancellationTokenSource? watcherStop;

    // Why the next pause happens, when a debugger call asked for it; a pause nobody asked for over
    // CDP (the UI's pause button) is a requested one.
    private static V1.PauseReason pendingReason = V1.PauseReason.Requested;

    // The pause the console is in, until it runs on (it has, once more resumes have ended).
    private static V1.PauseInfo? stop;
    private static int stopResumes;

    // Why the paused console stopped. The first to ask (the watcher, or the call that waits for the
    // pause) also ends a run-to and removes a temporary breakpoint that was hit. Page lock held.
    private static V1.PauseInfo Stopped(CdpContext context)
    {
        int resumes = Volatile.Read(ref CrossThreadCMD.ResumeCompletions);
        if (stop != null && stopResumes == resumes) return stop;
        GrpcAdapter target = context.Target;
        var info = context.PauseInfo(pendingReason, 0);
        pendingReason = V1.PauseReason.Requested;
        if (EndRun(target) is { } run)
        {
            if (run.Reached)
            {
                info.Reason = run.Reason;
                info.Cpu = target.Processors[run.Cpu].Id;
                info.BreakpointId = null;
            }
            else if (info.Reason == run.Reason) info.Reason = V1.PauseReason.Requested;
        }
        if (info.BreakpointId is ulong id)
        {
            bool temporary;
            lock (target.Points) temporary = target.Points.TryGetValue(id, out var point) && point.Temporary;
            if (temporary) DropPoint(target, id);
        }
        stopResumes = resumes;
        return stop = info;
    }

    // Takes the temporary stops away (each breakpoint only when no other uses the address).
    private static GrpcAdapter.RunTarget? EndRun(GrpcAdapter target)
    {
        GrpcAdapter.RunTarget? run;
        lock (target.Points) { run = target.RunTo; target.RunTo = null; }
        if (run == null) return null;
        foreach (ulong address in run.Installed)
        {
            bool shared;
            lock (target.Points) shared = target.Points.TryGetValue(BreakpointId(run.Cpu, address), out var point) && point.Enabled;
            if (!shared) target.RemoveBreakpoint(run.Cpu, address);
        }
        return run;
    }

    private static bool IsRunTarget(GrpcAdapter target, int cpu, ulong key)
    {
        lock (target.Points)
            return target.RunTo is { } run && run.Cpu == cpu && run.Installed.Contains(key) &&
                !target.Points.ContainsKey(BreakpointId(cpu, key));
    }

    // Temporary stops at addresses of a CPU, with a stack pointer at or above `floor` when given.
    private static void SetRun(CdpContext context, int cpu, HashSet<ulong> addresses, ulong? floor, V1.PauseReason reason)
    {
        GrpcAdapter target = context.Target;
        EndRun(target);
        if (context.Paused) Stopped(context); // the stop it is in, before the next one is prepared
        var run = new GrpcAdapter.RunTarget(cpu, addresses, floor, reason);
        lock (target.Points) target.RunTo = run;
        foreach (ulong address in addresses)
        {
            ulong physical = target.PhysicalKey(cpu, (uint)address);
            lock (target.BreakpointLock)
                if (target.Breakpoints[cpu].ContainsKey(address) || physical != 0 && target.Breakpoints[cpu].ContainsKey(physical)) continue;
            lock (target.Points) run.Installed.Add(address);
            if (target.SetBreakpoint(cpu, address)) continue;
            lock (target.Points) run.Installed.Remove(address);
            if (addresses.Count > 1) continue; // some way out of a function that cannot be reached
            EndRun(target);
            throw RpcError.Unavailable("Breakpoint rejected");
        }
        pendingReason = reason;
        StartWatcher();
    }

    private static void RegisterSession()
    {
        Handle<V1.StatusRequest, V1.StatusReply>("Session/Status", (_, cancel) => Task.FromResult(Status(cancel)));
        Stream<V1.EventsRequest, V1.Event>("Session/Events", Events);
        Handle<V1.PauseRequest, V1.PauseReply>("Execution/Pause", async (_, cancel) =>
            new V1.PauseReply { Pause = await ChangeRunState(pause: true, cancel) });
        Handle<V1.ResumeRequest, V1.ResumeReply>("Execution/Resume", async (_, cancel) =>
        {
            await ChangeRunState(pause: false, cancel);
            return new V1.ResumeReply();
        });
        Handle<V1.StepRequest, V1.StepReply>("Execution/Step", Step);
        Handle<V1.RunToRequest, V1.RunToReply>("Execution/RunTo", RunTo);
        Handle<V1.FrameAdvanceRequest, V1.FrameAdvanceReply>("Execution/FrameAdvance", FrameAdvance);
        Handle<V1.ResetRequest, V1.ResetReply>("Execution/Reset", (request, cancel) => Task.FromResult(Reset(request, cancel)));
    }

    private static V1.StatusReply Status(CancellationToken cancel) => CdpContext.Locked(cancel, () =>
    {
        if (GameConsole.ActiveConsole?.Grpc == null) return new V1.StatusReply { State = V1.RunState.NoGame };
        var context = CdpContext.Active(game: false);
        var reply = new V1.StatusReply
        {
            State = context.Paused ? V1.RunState.Paused : context.Loaded ? V1.RunState.Running : V1.RunState.NoGame,
            GameLoaded = context.Loaded, DescriptionRevision = Revision(context),
            Frame = VulkanCapture.Current?.Presented ?? 0
        };
        if (context.Paused) reply.Pause = context.Target.Running ? context.PauseInfo(V1.PauseReason.Unspecified, 0) : Stopped(context);
        return reply;
    });

    // Pause or resume through the console's own command queue; a pause reply holds the PCs.
    internal static async Task<V1.PauseInfo?> ChangeRunState(bool pause, CancellationToken cancel, V1.PauseReason reason = V1.PauseReason.Requested)
    {
        var backend = GameConsole.ActiveConsole;
        if (backend?.Grpc == null) throw RpcError.Unavailable();
        bool queued = false;
        int resumes = Volatile.Read(ref CrossThreadCMD.ResumeCompletions);
        while (true)
        {
            var result = CdpContext.Locked(cancel, () =>
            {
                if (backend != GameConsole.ActiveConsole) throw RpcError.Unavailable();
                var context = CdpContext.Active(game: false);
                if (!queued && !context.Loaded) throw RpcError.Unavailable();
                if (!pause && queued && resumes != Volatile.Read(ref CrossThreadCMD.ResumeCompletions))
                    return context.Loaded ? (Done: true, Info: (V1.PauseInfo?)null) : throw RpcError.Unavailable();
                if (pause ? context.Paused && !context.Target.Running : !context.Paused && context.Target.Running)
                {
                    // It stopped by itself before it saw the command: that would pause the next run.
                    if (pause && queued) Interlocked.CompareExchange(ref CrossThreadCMD.GameCMD, (int)CrossThreadCMD.CMD.None, (int)CrossThreadCMD.CMD.Pause);
                    return (Done: true, Info: pause ? Stopped(context) : null);
                }
                if (!queued)
                {
                    if (pause) pendingReason = reason;
                    else
                    {
                        // What stopped it stays known until it has run on: the console is paused
                        // for a moment yet, and a look at it must not take this for the next stop.
                        if (context.Paused) Stopped(context);
                        context.Target.ClearStop();
                    }
                    CdpContext.Accepted(pause ? CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause) : CrossThreadCMD.SendUI("resume"));
                    queued = true;
                }
                return (Done: false, Info: null);
            });
            if (result.Done) return result.Info;
            await Task.Delay(5, cancel);
        }
    }

    // Into: one instruction at a time while paused. Over: the same, but a call runs until it has
    // returned. Out: runs until the current function has.
    private static async Task<V1.StepReply> Step(V1.StepRequest request, CancellationToken cancel)
    {
        V1.PauseInfo? pause = null;
        for (uint i = 0; i < Math.Max(1u, request.Count); i++)
        {
            if (request.Kind == V1.StepKind.Out) pause = await StepOut(request.Cpu, cancel);
            else
            {
                bool runs = CdpContext.Locked(cancel, () =>
                {
                    var (context, cpu) = Stepping(request.Cpu, request.Kind == V1.StepKind.Over);
                    ulong? floor = context.Target.StackPointer(cpu);
                    ulong? after = null;
                    if (request.Kind == V1.StepKind.Over && CodeAddress(context.Target, cpu, context.Pc(cpu)) is ulong pc &&
                        Decode(context, cpu, pc) is { Flow.Flow: V1.InstructionFlow.Call } call)
                        after = call.Next;
                    pause = StepOne(context, cpu);
                    if (after is not ulong to || CodeAddress(context.Target, cpu, context.Pc(cpu)) == to) return false;
                    SetRun(context, cpu, [to], floor, V1.PauseReason.Step);
                    return true;
                });
                if (runs) pause = await RunToStop(cancel);
            }
            if (pause!.Reason != V1.PauseReason.Step) break; // something else stopped it first
        }
        GrpcServer.NotifyChanged();
        return new V1.StepReply { Pause = pause };
    }

    private static (CdpContext, int) Stepping(string processor, bool runs)
    {
        var context = CdpContext.Active();
        int cpu = context.Cpu(processor);
        if (!context.Target.SupportsStep || runs && !CanRunSteps(context.Target, cpu)) throw RpcError.Unsupported();
        context.RequirePaused();
        return (context, cpu);
    }

    private static V1.PauseInfo StepOne(CdpContext context, int cpu)
    {
        context.Target.ClearStop();
        if (context.Pc(cpu) == ulong.MaxValue || !context.Target.Step(cpu)) throw RpcError.Unavailable("CPU cannot step");
        stopResumes = Volatile.Read(ref CrossThreadCMD.ResumeCompletions);
        return stop = context.PauseInfo(V1.PauseReason.Step, cpu);
    }

    // Runs to the ways out of the current function, found by following its code from here: its
    // return instructions, and jumps whose target only running them tells (followed on from there).
    private static async Task<V1.PauseInfo> StepOut(string processor, CancellationToken cancel)
    {
        ulong? floor = null;
        for (bool first = true; ; first = false)
        {
            V1.PauseInfo? pause = null;
            bool done = CdpContext.Locked(cancel, () =>
            {
                var (context, cpu) = Stepping(processor, runs: true);
                GrpcAdapter target = context.Target;
                if (first) floor = target.StackPointer(cpu);
                if (CodeAddress(target, cpu, context.Pc(cpu)) is not ulong pc || Decode(context, cpu, pc) is not { } here)
                    throw RpcError.Unavailable("No code at the PC");
                var (code, exits) = Function(context, cpu, pc);
                bool leaves = here.Flow.Flow == V1.InstructionFlow.Return;
                pause = StepOne(context, cpu);
                ulong? now = CodeAddress(target, cpu, context.Pc(cpu));
                if (exits.Contains(pc))
                {
                    if (here.Flow.DelaySlot && now == here.Slot)
                    {
                        pause = StepOne(context, cpu);
                        now = CodeAddress(target, cpu, context.Pc(cpu));
                    }
                    // A jump to what follows a call returns to it (pop {r1}; bx r1).
                    leaves |= here.Flow is { Flow: V1.InstructionFlow.Jump, Target: null } && now is ulong landed && FollowsCall(context, cpu, landed);
                    // Back in this function with its stack as it was: a call it made to itself.
                    return leaves && now != here.Next && !(now is ulong at && code.Contains(at) && floor != null && target.StackPointer(cpu) == floor);
                }
                if (exits.Count == 0) throw RpcError.Unavailable("No way out of this function was found");
                if (now is not ulong next || !exits.Contains(next)) SetRun(context, cpu, exits, floor, V1.PauseReason.Step);
                return false;
            });
            if (done) return pause!;
            bool runs = CdpContext.Locked(cancel, () => { var target = CdpContext.Active().Target; lock (target.Points) return target.RunTo != null; });
            if (!runs) continue;
            pause = await RunToStop(cancel);
            if (pause.Reason != V1.PauseReason.Step) return pause;
        }
    }

    // The instruction at a code address: where it goes, the address after it (and its delay slot).
    private static (CodeFlow.Result Flow, ulong Slot, ulong Next)? Decode(CdpContext context, int cpu, ulong pc)
    {
        var processor = context.Target.Processors[cpu];
        string isa = context.Target.Isa(cpu);
        byte[] code = context.Debugger.ReadExecution(processor.DebugIndex, pc, 16);
        if (code.Length < (isa == "thumb" ? 2 : processor.InstructionBytes)) return null;
        string text = "";
        int width = isa == "thumb" ? 2 : processor.InstructionBytes;
        if (!CodeFlow.FixedWidth(isa))
            text = context.Debugger.Disassemble(processor.DebugIndex, code, 0, (uint)pc, isa, out width).Trim();
        if (width <= 0 || width > code.Length) return null;
        var flow = CodeFlow.Of(isa, code, width, pc, text);
        // ARM without BLX: a jump after the return address was put in LR (MOV or ADD from PC) is a call.
        if (isa.StartsWith("arm") && flow is { Flow: V1.InstructionFlow.Jump, Target: null } && pc >= 4 &&
            context.Debugger.ReadExecution(processor.DebugIndex, pc - 4, 4) is { Length: 4 } before)
        {
            uint link = BitConverter.ToUInt32(before);
            if (link == 0xE1A0E00F || link >> 12 == 0xE28FE)
            {
                int rotate = (int)(link >> 8 & 15) * 2;
                return (flow with { Flow = V1.InstructionFlow.Call }, pc + 4,
                    pc + 4 + (link == 0xE1A0E00F ? 0 : System.Numerics.BitOperations.RotateRight(link & 0xFF, rotate)));
            }
        }
        // A thumb BL pair is one call.
        if (isa == "thumb" && flow.Flow == V1.InstructionFlow.Call && (code[1] & 0xF8) == 0xF0) width = 4;
        ulong unit = (ulong)Math.Max(1, context.Debugger.AddressUnit(processor.DebugIndex));
        ulong slot = pc + (ulong)width / unit;
        ulong next = slot;
        if (flow.DelaySlot)
            next += !CodeFlow.FixedWidth(isa) && Decode(context, cpu, slot) is { } delayed ? delayed.Next - slot : (ulong)width / unit;
        return (flow, slot, next);
    }

    private static bool FollowsCall(CdpContext context, int cpu, ulong pc)
    {
        for (ulong back = 1; back <= 8 && back <= pc; back++)
            if (Decode(context, cpu, pc - back) is { Flow.Flow: V1.InstructionFlow.Call } call && call.Next == pc) return true;
        return false;
    }

    // The code reachable from an address without leaving its function, and the instructions that
    // leave it (or may: jumps with no static target).
    private static (HashSet<ulong> Code, HashSet<ulong> Exits) Function(CdpContext context, int cpu, ulong from)
    {
        HashSet<ulong> code = new(), exits = new();
        Stack<ulong> open = new([from]);
        while (code.Count < 8192 && open.TryPop(out ulong pc))
        {
            if (!code.Add(pc) || Decode(context, cpu, pc) is not { } at) continue;
            bool falls = true;
            switch (at.Flow.Flow)
            {
                case V1.InstructionFlow.Invalid: falls = false; break;
                case V1.InstructionFlow.Return: exits.Add(pc); falls = at.Flow.Conditional; break;
                case V1.InstructionFlow.Jump or V1.InstructionFlow.Branch:
                    falls = at.Flow.Flow == V1.InstructionFlow.Branch || at.Flow.Conditional;
                    if (at.Flow.Target is not ulong target) exits.Add(pc);
                    else if (CodeAddress(context.Target, cpu, target) is ulong to) open.Push(to);
                    break;
            }
            if (falls) open.Push(at.Next);
        }
        return (code, exits);
    }

    // Resumes with a temporary stop set and waits for the pause. A client that gives up leaves the
    // console running, without the stop.
    private static async Task<V1.PauseInfo> RunToStop(CancellationToken cancel)
    {
        GrpcAdapter? target = GameConsole.ActiveConsole?.Grpc;
        try
        {
            await ChangeRunState(pause: false, cancel);
            while (true)
            {
                var info = CdpContext.Locked(cancel, () =>
                {
                    var context = CdpContext.Active();
                    return context.Paused && !context.Target.Running ? Stopped(context) : null;
                });
                if (info != null) return info;
                await Task.Delay(2, cancel);
            }
        }
        catch when (target != null)
        {
            CdpContext.Locked(CancellationToken.None, () => EndRun(target));
            throw;
        }
    }

    // Step over and step out: temporary breakpoints, and the instructions decoded.
    internal static bool CanRunSteps(GrpcAdapter target, int cpu) =>
        target.SupportsStep && target.CanBreak(cpu) && target.Processors[cpu].InstructionBytes > 0;

    // A temporary stop at the address, then resume. The pause arrives as an event.
    private static async Task<V1.RunToReply> RunTo(V1.RunToRequest request, CancellationToken cancel)
    {
        CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active();
            int cpu = context.Cpu(request.Cpu);
            if (!context.Target.CanBreak(cpu)) throw RpcError.Unsupported();
            SetRun(context, cpu, [CodeAddress(context.Target, cpu, request.Address) ?? throw RpcError.Invalid("Invalid PC")], null, V1.PauseReason.RunTo);
            return 0;
        });
        await ChangeRunState(pause: false, cancel);
        return new V1.RunToReply();
    }

    // Runs `count` presented frames, then pauses (the renderer queues the pause after the last one).
    private static async Task<V1.FrameAdvanceReply> FrameAdvance(V1.FrameAdvanceRequest request, CancellationToken cancel)
    {
        VulkanCapture capture = CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active();
            context.RequirePaused();
            var current = VulkanCapture.Current ?? throw RpcError.Unavailable("No game is being presented");
            Stopped(context);
            pendingReason = V1.PauseReason.FrameAdvance;
            return current;
        });
        capture.PauseAfter((int)Math.Max(1u, request.Count));
        try
        {
            await ChangeRunState(pause: false, cancel);
            while (true)
            {
                var info = CdpContext.Locked(cancel, () =>
                {
                    var context = CdpContext.Active();
                    return context.Paused && !context.Target.Running ? Stopped(context) : null;
                });
                if (info != null) return new V1.FrameAdvanceReply { Pause = info };
                await Task.Delay(2, cancel);
            }
        }
        finally { capture.PauseAfter(0); }
    }

    private static V1.ResetReply Reset(V1.ResetRequest request, CancellationToken cancel) => CdpContext.Locked(cancel, () =>
    {
        var context = CdpContext.Active();
        // A restart here is a power cycle: what a hard reset asks for, and the nearest to the button.
        if (!context.Target.SupportsGameplayControls) throw RpcError.Unsupported();
        CdpContext.Accepted(context.Paused ? CrossThreadCMD.SendUI("restart") : CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart));
        GrpcServer.NotifyChanged();
        return new V1.ResetReply();
    });

    private static async Task Events(V1.EventsRequest request, Func<V1.Event, Task> send, CancellationToken cancel)
    {
        Interlocked.Increment(ref eventSubscribers);
        StartWatcher();
        try
        {
            ulong next;
            lock (eventLock) next = request.After != 0 ? request.After + 1 : eventSequence + 1;
            while (!cancel.IsCancellationRequested)
            {
                var pending = new List<V1.Event>();
                ulong dropped = 0;
                lock (eventLock)
                {
                    ulong oldest = eventSequence >= EventCapacity ? eventSequence - EventCapacity + 1 : 1;
                    if (next < oldest) { dropped = oldest - next; next = oldest; }
                    for (; next <= eventSequence; next++) pending.Add(events[next % EventCapacity]);
                }
                if (dropped != 0 && pending.Count > 0) pending[0] = Copy(pending[0], dropped);
                foreach (var item in pending) await send(item);
                if (pending.Count == 0)
                {
                    Interlocked.Increment(ref eventWaiters);
                    try { await eventSignal.WaitAsync(250, cancel); }
                    finally { Interlocked.Decrement(ref eventWaiters); }
                }
            }
        }
        finally { Interlocked.Decrement(ref eventSubscribers); }
    }

    private static V1.Event Copy(V1.Event item, ulong dropped)
    {
        var copy = V1.Event.Decode(new ProtoReader(ProtoWriter.Serialize(item)));
        copy.Dropped = dropped;
        return copy;
    }

    internal static void Publish(Action<V1.Event> fill)
    {
        var item = new V1.Event { Frame = VulkanCapture.Current?.Presented ?? 0 };
        fill(item);
        lock (eventLock)
        {
            item.Sequence = ++eventSequence;
            events[item.Sequence % EventCapacity] = item;
        }
        if (Volatile.Read(ref eventWaiters) != 0) eventSignal.Release();
    }

    private static void StartWatcher()
    {
        lock (eventLock)
        {
            if (watcher != null) return;
            watcherStop = new CancellationTokenSource();
            ConsoleOutput.Line += ConsoleLine;
            watcher = Task.Run(() => Watch(watcherStop.Token));
        }
    }

    private static void ConsoleLine(string text, ConsoleColor? color)
    {
        if (Volatile.Read(ref eventSubscribers) == 0) return;
        var level = color switch
        {
            ConsoleColor.Red or ConsoleColor.DarkRed => V1.ConsoleLevel.Error,
            ConsoleColor.Yellow or ConsoleColor.DarkYellow => V1.ConsoleLevel.Warning,
            _ => V1.ConsoleLevel.Info
        };
        Publish(e => e.Console = new V1.ConsoleOutput { Source = "px86", Text = text, Level = level });
    }

    // Run-state and description changes, seen every few milliseconds.
    private static async Task Watch(CancellationToken stop)
    {
        bool paused = false;
        ulong revision = 0;
        long looked = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                CdpContext.Locked(stop, () =>
                {
                    if (GameConsole.ActiveConsole?.Grpc == null) return 0;
                    var context = CdpContext.Active(game: false);
                    ulong now = Revision(context);
                    if (now != revision)
                    {
                        revision = now;
                        Publish(e => e.DescriptionChanged = new V1.DescriptionChanged { Revision = now });
                    }
                    // What changes less often, and costs more to see.
                    bool modules = Environment.TickCount64 - looked >= 250;
                    if (modules)
                    {
                        looked = Environment.TickCount64;
                        WatchModules(context);
                    }
                    WatchTraces(context.Target, modules);
                    bool stopped = context.Paused && !context.Target.Running;
                    if (stopped != paused)
                    {
                        paused = stopped;
                        if (stopped)
                        {
                            var info = Stopped(context);
                            Publish(e => e.Paused = info);
                        }
                        else
                        {
                            Cdp.stop = null;
                            Publish(e => e.Resumed = new V1.Resumed());
                        }
                    }
                    return 0;
                });
            }
            catch (RpcError) { }
            await Task.Delay(10, stop);
        }
    }
}
