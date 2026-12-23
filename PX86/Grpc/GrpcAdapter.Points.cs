using System.Buffers.Binary;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// What CDP keeps with a breakpoint or watch beside the debugger's own record (where it is, and
// that it is there): its condition, hit count, log message and label. The CPUs mark these with
// BPFlags.RemoteCallback and ask here before they stop; a disabled one exists only here.
public abstract partial class GrpcAdapter
{
    internal sealed class Point
    {
        internal ulong Id, Key;      // Key: the breakpoint's record (BreakpointKey)
        internal int Cpu, Space;     // Space, Address, Length, Read, Write: a watch
        internal ulong Address, Length;
        internal bool Watch, Read, Write, Enabled = true, Temporary, Log;
        internal string Condition = "", Format = "", Label = "";
        internal Expression? When;
        internal LogFormat? Message;
        internal ulong Hits, HitTarget;
    }

    // Temporary stops of one CPU (run to, step over, step out). Floor: only with the stack pointer
    // at or above it, so a deeper call of the same function runs on. Installed: the addresses
    // that had no breakpoint of their own.
    internal sealed class RunTarget(int cpu, HashSet<ulong> addresses, ulong? floor, V1.PauseReason reason)
    {
        internal readonly int Cpu = cpu;
        internal readonly HashSet<ulong> Addresses = addresses, Installed = new();
        internal readonly ulong? Floor = floor;
        internal readonly V1.PauseReason Reason = reason;
        internal bool Reached;
    }

    // By id; also the lock over the target and the last stop.
    internal readonly Dictionary<ulong, Point> Points = new();
    internal RunTarget? RunTo;
    // The point that stopped the console, and why its condition could not be read.
    internal ulong StopPoint;
    internal string StopMessage = "";

    internal void ClearStop()
    {
        lock (Points) { StopPoint = 0; StopMessage = ""; }
    }

    // Emulation thread, on a breakpoint marked RemoteCallback with its CPU stopped before the
    // opcode: true runs it and goes on.
    public bool BreakpointPasses(int processor)
    {
        if (GameConsole.ActiveConsole?.DebuggerWindow is not { } debugger) return false;
        ulong pc = debugger.ExecutionPC(Processors[processor].DebugIndex);
        if (Cdp.CodeAddress(this, processor, pc) is not ulong code) return false;
        lock (Points)
        {
            bool here = RunTo is { } target && target.Cpu == processor && target.Addresses.Contains(code);
            if (here && (RunTo!.Floor is not ulong floor || StackPointer(processor) is not ulong sp || sp >= floor))
            {
                RunTo.Reached = true;
                return false;
            }
            // One no point of CDP's stands for (the debugger window's own) always stops.
            bool stop = false, known = here && RunTo!.Installed.Contains(code);
            var values = new PointValues(this, processor, null);
            foreach (ulong key in (ReadOnlySpan<ulong>)[code, PhysicalKey(processor, (uint)code)])
            {
                if (!Points.TryGetValue(Cdp.BreakpointId(processor, key), out var point) || !point.Enabled) continue;
                known = true;
                stop |= Stops(point, values, processor, pc, null);
            }
            return known && !stop;
        }
    }

    // Emulation thread, when a CPU stopped on a memory watch: true when every watch the access
    // touched lets the console run on. False too when the stop was not a watch's.
    public bool WatchPasses() => WatchPasses(device: false);
    // The same for a device's access, as it is recorded.
    public bool DeviceWatchPasses() => WatchPasses(device: true);

    private bool WatchPasses(bool device)
    {
        lock (Points)
        {
            if (!WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu) || cpu < 0 != device) return false;
            if (id == 0) return true; // its watch has gone: only the page's mark was left
            // The first watch it touched: a trace's own, a point, or one just removed.
            int space;
            if (Points.TryGetValue(id, out var first)) space = first.Space;
            else if (id >> 63 != 0) space = (int)(id >> 56 & 127);
            else return false;
            int processor = Math.Max(cpu, 0);
            ulong pc = GameConsole.ActiveConsole?.DebuggerWindow?.ExecutionPC(Processors[processor].DebugIndex) ?? 0;
            var access = new V1.MemoryAccess
            {
                Address = new V1.Address { Space = Spaces[space].Id, Address_ = address }, Length = (uint)length, Write = write,
                Cpu = cpu >= 0 ? Processors[cpu].Id : "", Pc = cpu >= 0 ? pc : 0
            };
            RecordAccess(space, address, length, write, cpu, Cdp.CodeAddress(this, processor, pc) ?? pc);
            var values = new PointValues(this, processor, access);
            bool stop = false;
            foreach (var point in Points.Values)
                if (point == first || point.Watch && point.Enabled && (write ? point.Write : point.Read) &&
                    Touches(space, address, length, point.Space, point.Address, point.Length))
                    stop |= Stops(point, values, processor, pc, access);
            return !stop;
        }
    }

    // One hit of a point: whether it stops the console (a log point sends its message instead).
    private bool Stops(Point point, PointValues values, int processor, ulong pc, V1.MemoryAccess? access)
    {
        try
        {
            if (point.When != null && point.When.Evaluate(values) == 0) return false;
        }
        catch (FormatException error)
        {
            StopPoint = point.Id;
            StopMessage = $"Condition '{point.Condition}': {error.Message}";
            return true;
        }
        point.Hits++;
        if (point.HitTarget != 0 && point.Hits != point.HitTarget) return false;
        if (point.Log)
        {
            string message = point.Message?.Text(values) ?? (access == null ? $"hit at 0x{pc:X}"
                : $"{(access.Write ? "write" : "read")} of {access.Length} bytes at 0x{access.Address!.Address_:X}");
            Cdp.Publish(e => e.BreakpointLogged = new V1.BreakpointLogged
            {
                BreakpointId = point.Id, Cpu = access == null ? Processors[processor].Id : access.Cpu, Pc = access?.Pc ?? pc,
                Message = message, Access = access
            });
            return false;
        }
        StopPoint = point.Id;
        return true;
    }

    // The stack pointer of a processor that has one.
    internal ulong? StackPointer(int processor)
    {
        string name = Processors[processor].Isa switch
        {
            "sh2" or "sh4" => "r15", "ppc-750cl" => "r1", "m68000" => "a7", "65816" => "s", "arm-v3" => "r13", "gc-dsp" or "gsu" => "", _ => "sp"
        };
        return name.Length != 0 && RegisterValue(processor, name) is long value ? (ulong)value : null;
    }

    // A register by its id or alias, its low 64 bits; null when there is none.
    internal long? RegisterValue(int processor, string name)
    {
        var register = Array.Find(Processors[processor].Registers, r => r.Id == name || r.Alias == name);
        if (register == null) return null;
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        if (AccessRegister(processor, register, bytes, false)) return BinaryPrimitives.ReadInt64LittleEndian(bytes);
        ulong pc = register.Id == "pc" ? GameConsole.ActiveConsole?.DebuggerWindow?.ExecutionPC(Processors[processor].DebugIndex) ?? ulong.MaxValue : ulong.MaxValue;
        return pc == ulong.MaxValue ? null : (long)pc;
    }

    // A few bytes of a space, all of them or none.
    internal bool ReadSpace(int index, ulong address, Span<byte> data)
    {
        MemorySpace space = Spaces[index];
        if (address > space.Size || (ulong)data.Length > space.Size - address) return false;
        if (!space.Bus)
        {
            if (ReadPhysical(index, address, data)) return true;
            List<(int Start, int End)> holes = new();
            Cdp.CopyRange(this, index, address, data, holes, 0);
            return holes.Count == 0;
        }
        uint at = (uint)(space.Origin + address);
        if (TryReadBlock(at, data)) return true;
        for (int i = 0; i < data.Length; i++)
        {
            byte[] one = Read(at + (uint)i, 1);
            if (one.Length != 1) return false;
            data[i] = one[0];
        }
        return true;
    }

    // The bus a processor's plain addresses are on.
    internal int BusSpace(int processor)
    {
        int bus = Array.FindIndex(Spaces, s => s.Bus && s.Cpu == processor);
        return bus >= 0 ? bus : Array.FindIndex(Spaces, s => s.Id == Processors[processor].Id);
    }

    internal sealed class PointValues(GrpcAdapter target, int processor, V1.MemoryAccess? access) : Expression.IValues
    {
        public long Name(string name)
        {
            if (access != null)
                switch (name)
                {
                    case "address": return (long)access.Address!.Address_;
                    case "size": return access.Length;
                    case "write": return access.Write ? 1 : 0;
                }
            return target.RegisterValue(processor, name) ?? throw new FormatException($"no register '{name}'");
        }

        public ulong Load(string space, ulong address, int size)
        {
            int index = space.Length == 0 ? target.BusSpace(processor) : Array.FindIndex(target.Spaces, s => s.Id == space);
            if (index < 0) throw new FormatException($"no memory space '{space}'");
            Span<byte> data = stackalloc byte[8];
            data.Clear();
            if (!target.ReadSpace(index, address, data[..size])) throw new FormatException($"0x{address:X} cannot be read");
            if (target.Processors[processor].BigEndian) data[..size].Reverse();
            return BinaryPrimitives.ReadUInt64LittleEndian(data);
        }
    }
}
