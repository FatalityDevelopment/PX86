using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// What every typed handler works on: the active console, its gRPC adapter and debugger view,
// all reached under the page lock that keeps console memory committed while it is read.
internal sealed class CdpContext
{
    internal readonly GrpcAdapter Target;
    internal readonly IConsoleBackend Console;
    private CdpContext(GrpcAdapter target, IConsoleBackend console) { Target = target; Console = console; }

    internal bool Paused => Console.DebuggerWindow?.Paused == true && !Resuming;
    // Paused no longer, and for a moment not running yet either: its game is loaded all the same.
    private static bool Resuming => Volatile.Read(ref CrossThreadCMD.ResumeStarts) != Volatile.Read(ref CrossThreadCMD.ResumeCompletions);
    internal bool Loaded => Target.Running || Console.DebuggerWindow?.Paused == true || Resuming;
    internal IConsoleDebugger Debugger => Console.DebuggerWindow ?? throw RpcError.Unsupported();

    // The active console; a game must be loaded unless `game` is false.
    internal static CdpContext Active(bool game = true)
    {
        var backend = GameConsole.ActiveConsole;
        if (backend?.Grpc is not { } adapter) throw RpcError.Unavailable("No active debug target");
        var context = new CdpContext(adapter, backend);
        if (game && !context.Loaded) throw RpcError.Unavailable();
        return context;
    }

    // Runs `work` under the page lock with console memory committed.
    internal static T Locked<T>(CancellationToken cancel, Func<T> work)
    {
        lock (UnifiedMemory.PageLock)
        {
            cancel.ThrowIfCancellationRequested();
            UnifiedMemory.Commit();
            return work();
        }
    }

    internal int Cpu(string id)
    {
        if (id.Length == 0) return 0;
        int index = Array.FindIndex(Target.Processors, p => p.Id == id);
        return index >= 0 ? index : throw RpcError.Invalid("Unknown CPU");
    }

    internal ulong Pc(int cpu) => Debugger.ExecutionPC(Target.Processors[cpu].DebugIndex);

    internal void RequirePaused()
    {
        if (!Paused || CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
            throw RpcError.Unavailable("Pause the console and wait until it is idle");
    }

    // Work that needs the machine to itself: here while paused, otherwise on the emulation thread
    // between two slices. Done when this returns, however the console runs.
    internal T Exclusive<T>(Func<T> work)
    {
        T result = default!;
        EmulationThread.Run(() => !Loaded || Paused && !Target.Running, () =>
        {
            if (!Loaded) throw RpcError.Unavailable();
            UnifiedMemory.Commit();
            result = work();
        });
        return result;
    }

    internal static void Accepted(bool success)
    {
        if (!success) throw RpcError.Unavailable("Console command queue is busy");
    }

    // Where every CPU is, and why the console stopped (a breakpoint when one was hit).
    internal V1.PauseInfo PauseInfo(V1.PauseReason reason, int cpu)
    {
        int hit = reason is V1.PauseReason.Unspecified or V1.PauseReason.Requested ? Target.BreakpointCpu : -1;
        if (hit >= 0)
        {
            reason = V1.PauseReason.Breakpoint;
            cpu = hit;
        }
        // A memory watch that stopped it: the watch and the access (its CPU when one made it).
        V1.MemoryAccess? access = null;
        ulong watchId = 0;
        if (reason is V1.PauseReason.Unspecified or V1.PauseReason.Requested &&
            Target.WatchHit(out watchId, out ulong address, out int length, out bool write, out int accessCpu))
        {
            reason = V1.PauseReason.Watchpoint;
            var watched = Target.Watches().FirstOrDefault(w => w.Id == watchId);
            access = new V1.MemoryAccess
            {
                Address = new V1.Address { Space = Target.Spaces[watched.Space].Id, Address_ = address },
                Length = (uint)length, Write = write
            };
            if (accessCpu >= 0)
            {
                cpu = accessCpu;
                access.Cpu = Target.Processors[accessCpu].Id;
                access.Pc = Pc(accessCpu);
            }
        }
        var pause = new V1.PauseInfo { Reason = reason, Cpu = Target.Processors[cpu].Id };
        if (reason is V1.PauseReason.Breakpoint or V1.PauseReason.Watchpoint)
            lock (Target.Points) pause.Message = Target.StopMessage;
        if (access != null)
        {
            pause.BreakpointId = watchId;
            pause.Access = access;
        }
        for (int i = 0; i < Target.Processors.Length; i++)
        {
            ulong pc = Pc(i);
            if (i == hit && Cdp.CodeAddress(Target, i, pc) is ulong code && code <= uint.MaxValue)
                lock (Target.BreakpointLock)
                {
                    // The record that stopped it: by the CPU address, or by where that is mapped.
                    ulong physical = Target.PhysicalKey(i, (uint)code);
                    if (Target.Breakpoints[i].ContainsKey(code)) pause.BreakpointId = Cdp.BreakpointId(i, code);
                    else if (physical != 0 && Target.Breakpoints[i].ContainsKey(physical)) pause.BreakpointId = Cdp.BreakpointId(i, physical);
                }
            if (pc != ulong.MaxValue) pause.Pcs[Target.Processors[i].Id] = Target.Processors[i].Bits == 32 ? (uint)pc : pc;
        }
        return pause;
    }

    // The space a CPU's own addresses (its pc) are in: its bus, or its own id where no listed
    // space is one. That space only reads what the CPU would run.
    internal static string CodeSpace(GrpcAdapter target, int cpu)
    {
        for (int i = 0; i < target.Spaces.Length; i++)
            if (target.Spaces[i].Bus && (target.Spaces[i].Cpu == cpu || target.ExecutesFrom(cpu, i))) return target.Spaces[i].Id;
        return target.Processors[cpu].Id;
    }
}
