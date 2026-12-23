using System.Buffers.Binary;
using System.Runtime.InteropServices;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Trace: starting and stopping records of execution or memory access, and reading them back.
internal static partial class Cdp
{
    // Records of a trace that names no limit, the most one may ask for, and the traces kept.
    private const int TraceRecords = 1_000_000, MostTraceRecords = 8_000_000, KeptTraces = 4;
    private static readonly List<(GrpcAdapter Target, string Game, GrpcAdapter.Trace Trace)> traces = new();
    private static ulong nextTraceId;

    private static void RegisterTrace()
    {
        Handle<V1.StartTraceRequest, V1.StartTraceReply>("Trace/Start", Locked<V1.StartTraceRequest, V1.StartTraceReply>(StartTrace));
        Handle<V1.StopTraceRequest, V1.StopTraceReply>("Trace/Stop", Locked<V1.StopTraceRequest, V1.StopTraceReply>(StopTrace, game: false));
        StreamBulk<V1.TraceRecordsRequest, V1.TraceRecord>("Trace/Records", ReadTrace);
        Handle<V1.CoverageRequest, V1.CoverageReply>("Trace/Coverage", (request, cancel) => Task.FromResult(Coverage(request, cancel)));
    }

    private static V1.StartTraceReply StartTrace(CdpContext context, V1.StartTraceRequest request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        bool access = request.Kind == V1.TraceKind.Access;
        if (!access && request.Kind != V1.TraceKind.Execution) throw RpcError.Invalid("Say what to trace: execution or access");
        bool[] cpus = new bool[target.Processors.Length];
        foreach (string id in request.Cpus)
        {
            int cpu = context.Cpu(id);
            if (!access && !target.SupportsTrace(cpu)) throw RpcError.Unsupported();
            cpus[cpu] = true;
        }
        if (request.Cpus.Count == 0)
            for (int i = 0; i < cpus.Length; i++) cpus[i] = access || target.SupportsTrace(i);
        if (access ? !target.SupportsWatches : Array.IndexOf(cpus, true) < 0) throw RpcError.Unsupported();
        if (access && request.Ranges.Count == 0) throw RpcError.Invalid("An access trace needs ranges");
        var ranges = request.Ranges.SelectMany(range =>
        {
            ulong length = Math.Max(1, range.Length);
            if (!target.Spaces.Any(s => s.Id == range.Space) && Array.FindIndex(target.Processors, p => p.Id == range.Space) is int cpu and >= 0)
                return Behind(context, cpu, range.Address, length);
            MemorySpace space = Space(context, range.Space);
            if (range.Address >= space.Size || length > space.Size - range.Address) throw RpcError.Invalid("Address outside memory space");
            return [(Array.IndexOf(target.Spaces, space), range.Address, range.Address + length)];
        }).ToArray();
        if (request.Limit > MostTraceRecords) throw RpcError.Invalid($"A trace holds at most {MostTraceRecords} records");
        var trace = new GrpcAdapter.Trace($"trace-{++nextTraceId}", access, cpus, ranges, request.Limit == 0 ? TraceRecords : (int)request.Limit);
        NoteModules(target, trace);
        lock (traces)
        {
            foreach (var old in traces) if (!old.Trace.Active) FinishTrace(old.Target, old.Trace);
            while (traces.Count >= KeptTraces)
            {
                int old = traces.FindIndex(t => !t.Trace.Active);
                if (old < 0) throw RpcError.Unavailable("Too many traces: stop one first");
                traces.RemoveAt(old);
            }
            if (!access)
            {
                if (!target.StartExecution(trace)) throw RpcError.Unavailable("An execution trace is running");
            }
            else
            {
                trace.Active = true;
                foreach (var (space, start, end) in ranges)
                {
                    ulong id = GrpcAdapter.WatchId(space, Interlocked.Increment(ref nextWatchId));
                    lock (target.TraceWatches) target.TraceWatches[id] = (trace, space, start, end - start);
                    trace.Watches.Add(id);
                    if (target.SetWatch(id, space, start, end - start, read: true, write: true)) continue;
                    lock (target.TraceWatches) target.TraceWatches.Remove(id);
                    trace.Watches.Remove(id);
                    FinishTrace(target, trace);
                    throw RpcError.Unavailable("Accesses to that range cannot be traced");
                }
            }
            traces.Add((target, target.GamePath, trace));
        }
        StartWatcher();
        return new V1.StartTraceReply { Id = trace.Id };
    }

    // The memory behind a CPU's own addresses, where no space is its bus: pieces in the spaces it
    // translates to. What it maps nothing at is left out.
    private static List<(int Space, ulong Start, ulong End)> Behind(CdpContext context, int cpu, ulong address, ulong length)
    {
        const ulong Page = 256, Most = 64 << 20;
        GrpcAdapter target = context.Target;
        ulong size = 1UL << target.Processors[cpu].Bits;
        if (address >= size || length > size - address) throw RpcError.Invalid("Address outside memory space");
        if (length > Most) throw RpcError.Invalid($"At most {Most >> 20} MiB of a CPU's addresses at a time");
        // A DSP's address counts words of a memory that takes no watches.
        if (context.Debugger.AddressUnit(target.Processors[cpu].DebugIndex) > 1) throw RpcError.Unavailable("Accesses to that range cannot be traced");
        List<(int Space, ulong Start, ulong End)> pieces = new();
        for (ulong at = address, end = address + length; at < end; )
        {
            ulong part = Math.Min(end - at, Page - at % Page);
            if (target.Translate(cpu, (uint)at, false, out int space, out ulong offset))
            {
                if (pieces.Count != 0 && pieces[^1].Space == space && pieces[^1].End == offset) pieces[^1] = (space, pieces[^1].Start, offset + part);
                else pieces.Add((space, offset, offset + part));
            }
            at += part;
        }
        return pieces.Count != 0 ? pieces : throw RpcError.Invalid("Nothing is mapped there");
    }

    // Takes what a trace set in the console away; its records stay.
    private static void FinishTrace(GrpcAdapter target, GrpcAdapter.Trace trace)
    {
        if (!trace.Access) { target.StopExecution(trace); return; }
        trace.Active = false;
        foreach (ulong id in trace.Watches)
        {
            target.RemoveWatch(id);
            lock (target.TraceWatches) target.TraceWatches.Remove(id);
        }
        trace.Watches.Clear();
    }

    // The watcher's: a full trace, or one whose game has gone, ends; the others note the modules.
    private static void WatchTraces(GrpcAdapter target, bool modules)
    {
        lock (traces)
            foreach (var (owner, game, trace) in traces)
            {
                if (!trace.Active ? trace.Watches.Count != 0 : owner != target || game != target.GamePath) FinishTrace(owner, trace);
                else if (trace.Active && modules) NoteModules(target, trace);
            }
    }

    private static void NoteModules(GrpcAdapter target, GrpcAdapter.Trace trace)
    {
        if (!target.SupportsModules) return;
        var now = target.Modules().ToArray();
        lock (trace)
            if (trace.Modules.Count == 0 || !trace.Modules[^1].Select(m => m.Id).SequenceEqual(now.Select(m => m.Id))) trace.Modules.Add(now);
    }

    private static (GrpcAdapter Target, GrpcAdapter.Trace Trace) FindTrace(string id)
    {
        lock (traces)
        {
            var found = traces.Find(t => t.Trace.Id == id);
            return found.Trace == null ? throw new RpcError(5, "Unknown trace") : (found.Target, found.Trace);
        }
    }

    private static V1.StopTraceReply StopTrace(CdpContext context, V1.StopTraceRequest request, CancellationToken cancel)
    {
        var (target, trace) = FindTrace(request.Id);
        FinishTrace(target, trace);
        return new V1.StopTraceReply { Records = (uint)Volatile.Read(ref trace.Count) };
    }

    private static async Task ReadTrace(V1.TraceRecordsRequest request, Func<V1.TraceRecord, Task> send, CancellationToken cancel)
    {
        var (target, trace) = FindTrace(request.Id);
        ulong count = (uint)Volatile.Read(ref trace.Count);
        ulong end = request.Limit == 0 || request.Offset >= count ? count : request.Offset + Math.Min(request.Limit, count - request.Offset);
        for (ulong i = request.Offset; i < end; i++)
        {
            cancel.ThrowIfCancellationRequested();
            await send(TraceRecordOf(target, trace, i));
        }
    }

    private static V1.TraceRecord TraceRecordOf(GrpcAdapter target, GrpcAdapter.Trace trace, ulong index)
    {
        var entry = trace.Entries[index];
        var record = new V1.TraceRecord { Index = index, Frame = entry.Frame, Pc = entry.Pc, Cpu = entry.Cpu >= 0 ? target.Processors[entry.Cpu].Id : "" };
        if (trace.Access)
        {
            record.Access = new V1.AccessRecord
            {
                Address = new V1.Address { Space = target.Spaces[entry.Space].Id, Address_ = entry.Address },
                Length = entry.Length, Write = (entry.Flags & GrpcAdapter.TraceEntry.Write) != 0
            };
            if ((entry.Flags & GrpcAdapter.TraceEntry.HasValue) != 0)
            {
                // Protocol values are little-endian whatever the console is.
                byte[] value = new byte[16];
                BinaryPrimitives.WriteUInt64LittleEndian(value, entry.Low);
                BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), entry.High);
                value = value[..entry.Length];
                int owner = entry.Cpu >= 0 ? entry.Cpu : Math.Max(0, target.Spaces[entry.Space].Cpu);
                if (target.Processors[owner].BigEndian) Array.Reverse(value);
                record.Access.Value = new V1.Value { Bytes = value };
                if (value.Length <= 8)
                {
                    byte[] wide = new byte[8];
                    value.CopyTo(wide, 0);
                    record.Access.Value.U64 = BinaryPrimitives.ReadUInt64LittleEndian(wide);
                }
            }
        }
        if (entry.Cpu < 0 || (uint)entry.Generation >= (uint)trace.Modules.Count) return record;
        foreach (var module in trace.Modules[entry.Generation])
            if (module.Cpu == entry.Cpu && Array.Find(module.Sections, s => s.Name == "text") is { } text &&
                target.Spaces[text.Space] is var space && Offset(space, text) is ulong offset && offset < text.Length)
            {
                record.Module = module.Id;
                record.ModuleOffset = offset;
                break;
            }
        return record;

        // A module in RAM of its own space is found at the address its CPU runs it from.
        ulong? Offset(MemorySpace space, ConsoleModuleSection text)
        {
            if (space.Bus) return entry.Pc - text.Address;
            ulong key = target.PhysicalKey(entry.Cpu, (uint)entry.Pc);
            return (int)(key >> 32) - 1 == text.Space ? (uint)key - text.Address : null;
        }
    }

    private static V1.CoverageReply Coverage(V1.CoverageRequest request, CancellationToken cancel)
    {
        var (target, trace) = FindTrace(request.Id);
        if (trace.Access) throw RpcError.Invalid("Coverage is of an execution trace");
        Dictionary<(int Cpu, ulong Pc), ulong> counts = new();
        int count = Volatile.Read(ref trace.Count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) cancel.ThrowIfCancellationRequested();
            CollectionsMarshal.GetValueRefOrAddDefault(counts, (trace.Entries[i].Cpu, trace.Entries[i].Pc), out _)++;
        }
        var reply = new V1.CoverageReply();
        foreach (var ((cpu, pc), hits) in counts.OrderBy(c => c.Key))
            reply.Entries.Add(new V1.CoverageEntry { Cpu = target.Processors[cpu].Id, Address = pc, Count = hits });
        return reply;
    }
}
