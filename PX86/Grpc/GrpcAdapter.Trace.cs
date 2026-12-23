namespace PX86.Grpc;

// Traces: the instructions a CPU runs, or the accesses to ranges of memory (by memory watches of
// their own, which never stop the console). Recorded on the emulation thread into an array made
// when the trace starts; read by offset while it goes on or after.
public abstract partial class GrpcAdapter
{
    internal struct TraceEntry
    {
        internal ulong Frame, Pc, Address, Low, High;
        internal int Generation; // of `Modules` at the time
        internal short Cpu, Space;
        internal byte Length, Flags;
        internal const byte Write = 1, HasValue = 2;
    }

    internal sealed class Trace(string id, bool access, bool[] cpus, (int Space, ulong Start, ulong End)[] ranges, int limit)
    {
        internal readonly string Id = id;
        internal readonly bool Access = access;
        internal readonly bool[] Cpus = cpus;
        internal readonly (int Space, ulong Start, ulong End)[] Ranges = ranges;
        internal readonly TraceEntry[] Entries = new TraceEntry[limit];
        internal readonly List<ulong> Watches = new();
        internal readonly List<ConsoleModule[]> Modules = new();
        internal int Count;
        internal volatile bool Active;
    }

    // The one execution trace, and every access trace, that is on.
    private volatile Trace? execution;
    internal readonly List<Trace> Accesses = new();
    // Trace watches by id: which trace, and where.
    // A CDP watch names its space in its id: a hit on its way when the watch goes stops nothing.
    internal static ulong WatchId(int space, ulong number) => 1UL << 63 | (ulong)space << 56 | number;

    internal readonly Dictionary<ulong, (Trace Trace, int Space, ulong Address, ulong Length)> TraceWatches = new();

    internal bool StartExecution(Trace trace)
    {
        if (execution != null) return false;
        trace.Active = true;
        execution = trace;
        for (int i = 0; i < trace.Cpus.Length; i++) if (trace.Cpus[i]) TraceExecution(i, true);
        return true;
    }

    internal void StopExecution(Trace trace)
    {
        if (Interlocked.CompareExchange(ref execution, null, trace) != trace) return;
        trace.Active = false;
        for (int i = 0; i < trace.Cpus.Length; i++) if (trace.Cpus[i]) TraceExecution(i, false);
    }

    // Emulation thread, before each instruction while TraceExecution is on. pc: what the debugger's
    // ExecutionPC returns for it.
    public void Executed(int processor, ulong pc)
    {
        if (execution is not { } trace || !trace.Cpus[processor]) return;
        ulong code = Cdp.CodeAddress(this, processor, pc) ?? pc;
        if (trace.Ranges.Length != 0 && !InRanges(trace, processor, code)) return;
        lock (trace)
        {
            if (trace.Count >= trace.Entries.Length) return;
            ref TraceEntry entry = ref trace.Entries[trace.Count];
            entry.Frame = VulkanCapture.Current?.Presented ?? 0;
            entry.Pc = code;
            entry.Cpu = (short)processor;
            entry.Generation = trace.Modules.Count - 1;
            Volatile.Write(ref trace.Count, trace.Count + 1);
        }
        if (trace.Count >= trace.Entries.Length) StopExecution(trace);
    }

    private bool InRanges(Trace trace, int processor, ulong code)
    {
        ulong physical = 0;
        foreach (var (space, start, end) in trace.Ranges)
        {
            ulong at = code;
            if (Spaces[space].Bus)
            {
                if (Spaces[space].Cpu != processor) continue;
            }
            else
            {
                if (physical == 0) physical = PhysicalKey(processor, (uint)code);
                if ((int)(physical >> 32) - 1 != space) continue;
                at = (uint)physical;
            }
            if (at >= start && at < end) return true;
        }
        return false;
    }

    // One address, whichever space names it: where it is mapped, or itself when that is not known.
    private ulong WatchKey(int space, ulong address)
    {
        ulong key = Spaces[space].Bus && Spaces[space].Cpu >= 0 ? PhysicalKey(Spaces[space].Cpu, (uint)address) : 0;
        return key != 0 ? key : ((ulong)(space + 1) << 32) | address;
    }

    private bool Touches(int hitSpace, ulong address, int length, int space, ulong start, ulong size)
    {
        if (hitSpace != space)
        {
            address = WatchKey(hitSpace, address);
            start = WatchKey(space, start);
        }
        return address < start + size && start < address + (uint)length;
    }

    // The access into every trace watching it.
    private void RecordAccess(int space, ulong address, int length, bool write, int cpu, ulong pc)
    {
        lock (TraceWatches)
        {
            if (TraceWatches.Count == 0) return;
            Trace? last = null; // a trace's ranges lie together: one record for an access across two
            foreach (var watch in TraceWatches.Values)
            {
                var trace = watch.Trace;
                if (trace == last || !trace.Active || cpu >= 0 && !trace.Cpus[cpu] || cpu < 0 && Array.IndexOf(trace.Cpus, false) >= 0 ||
                    !Touches(space, address, length, watch.Space, watch.Address, watch.Length)) continue;
                last = trace;
                lock (trace)
                {
                    if (trace.Count >= trace.Entries.Length) { trace.Active = false; continue; }
                    ref TraceEntry entry = ref trace.Entries[trace.Count];
                    entry.Frame = VulkanCapture.Current?.Presented ?? 0;
                    entry.Pc = cpu >= 0 ? pc : 0;
                    entry.Address = address;
                    entry.Cpu = (short)cpu;
                    entry.Space = (short)space;
                    entry.Length = (byte)Math.Min(length, 255);
                    entry.Flags = write ? TraceEntry.Write : (byte)0;
                    entry.Generation = trace.Modules.Count - 1;
                    if (length <= 16)
                    {
                        Span<byte> value = stackalloc byte[16];
                        value.Clear();
                        if (WatchValue(space, address, write, value[..length]))
                        {
                            entry.Flags |= TraceEntry.HasValue;
                            entry.Low = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(value);
                            entry.High = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(value[8..]);
                        }
                    }
                    Volatile.Write(ref trace.Count, trace.Count + 1);
                }
            }
        }
    }
}
