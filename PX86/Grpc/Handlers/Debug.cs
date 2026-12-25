using System.Buffers.Binary;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Breakpoints, Memory, Registers, Code and the call stack: the console's own debugger view
// (IConsoleDebugger) and its gRPC adapter, under the page lock.
internal static partial class Cdp
{
    private static void RegisterDebug()
    {
        Handle<V1.SetBreakpointRequest, V1.SetBreakpointReply>("Breakpoints/Set", Locked<V1.SetBreakpointRequest, V1.SetBreakpointReply>(SetBreakpoint, game: false, changes: true));
        Handle<V1.RemoveBreakpointRequest, V1.RemoveBreakpointReply>("Breakpoints/Remove", Locked<V1.RemoveBreakpointRequest, V1.RemoveBreakpointReply>(RemoveBreakpoint, game: false, changes: true));
        Handle<V1.SetBreakpointEnabledRequest, V1.SetBreakpointEnabledReply>("Breakpoints/SetEnabled", Locked<V1.SetBreakpointEnabledRequest, V1.SetBreakpointEnabledReply>(SetBreakpointEnabled, game: false, changes: true));
        Handle<V1.ListBreakpointsRequest, V1.ListBreakpointsReply>("Breakpoints/List", Locked<V1.ListBreakpointsRequest, V1.ListBreakpointsReply>(ListBreakpoints, game: false));
        Handle<V1.ReadMemoryRequest, V1.ReadMemoryReply>("Memory/Read", Locked<V1.ReadMemoryRequest, V1.ReadMemoryReply>((c, r, cancel) => ReadMemory(c, r.Range, cancel)));
        Handle<V1.ReadManyRequest, V1.ReadManyReply>("Memory/ReadMany", Locked<V1.ReadManyRequest, V1.ReadManyReply>(ReadMany));
        Handle<V1.WriteMemoryRequest, V1.WriteMemoryReply>("Memory/Write", Locked<V1.WriteMemoryRequest, V1.WriteMemoryReply>((context, request, cancel) => context.Exclusive(() => WriteMemory(context, request, cancel)), changes: true));
        Handle<V1.ReadRegistersRequest, V1.ReadRegistersReply>("Registers/Read", Locked<V1.ReadRegistersRequest, V1.ReadRegistersReply>(ReadRegisters));
        Handle<V1.WriteRegisterRequest, V1.WriteRegisterReply>("Registers/Write", Locked<V1.WriteRegisterRequest, V1.WriteRegisterReply>((context, request, cancel) => context.Exclusive(() => WriteRegister(context, request, cancel)), changes: true));
        Handle<V1.DisassembleRequest, V1.DisassembleReply>("Code/Disassemble", Locked<V1.DisassembleRequest, V1.DisassembleReply>(Disassemble));
        Handle<V1.TranslateRequest, V1.TranslateReply>("Memory/Translate", Locked<V1.TranslateRequest, V1.TranslateReply>(Translate));
        Handle<V1.CallStackRequest, V1.CallStackReply>("Threads/CallStack", Locked<V1.CallStackRequest, V1.CallStackReply>(CallStack));
    }

    // A handler run under the page lock on the active target; `changes` tells the in-process
    // debugger window to refresh.
    private static Func<TRequest, CancellationToken, Task<TReply>> Locked<TRequest, TReply>(
        Func<CdpContext, TRequest, CancellationToken, TReply> work, bool game = true, bool changes = false) =>
        (request, cancel) =>
        {
            TReply reply = CdpContext.Locked(cancel, () => work(CdpContext.Active(game), request, cancel));
            if (changes) GrpcServer.NotifyChanged();
            return Task.FromResult(reply);
        };

    // The debugger owns the records: a breakpoint id is the CPU and the record's key (space and
    // address), stable and nonzero.
    internal static ulong BreakpointId(int cpu, ulong key) => ((ulong)(cpu + 1) << 40) | key;

    private static V1.Breakpoint BreakpointRecord(CdpContext context, int cpu, ulong key) => Described(context, new()
    {
        Id = BreakpointId(cpu, key), Kind = V1.BreakpointKind.Execute, Cpu = context.Target.Processors[cpu].Id,
        Address = new V1.Address
        {
            // A CPU address names the CPU's bus space, or the CPU when it has none.
            Space = (int)(key >> 32) is int space and > 0 ? context.Target.Spaces[space - 1].Id
                : context.Target.Spaces.FirstOrDefault(s => s.Cpu == cpu && s.Bus)?.Id ?? context.Target.Processors[cpu].Id,
            Address_ = (uint)key
        }
    });

    // The rest of a record: what CDP keeps with it, or the defaults for one the debugger window set.
    private static V1.Breakpoint Described(CdpContext context, V1.Breakpoint record)
    {
        record.Action = V1.BreakpointAction.Pause;
        record.Enabled = true;
        lock (context.Target.Points)
        {
            if (!context.Target.Points.TryGetValue(record.Id, out var point)) return record;
            record.Condition = point.Condition;
            if (point.Log) record.Action = V1.BreakpointAction.Log;
            record.LogFormat = point.Format;
            record.Enabled = point.Enabled;
            record.Temporary = point.Temporary;
            record.Hits = point.Hits;
            record.HitTarget = point.HitTarget;
            record.Label = point.Label;
        }
        return record;
    }

    // The options of a breakpoint to set, its expressions parsed and their names checked.
    private static GrpcAdapter.Point NewPoint(CdpContext context, V1.Breakpoint bp, int cpu)
    {
        if (bp.Action > V1.BreakpointAction.Log) throw RpcError.Unsupported();
        var point = new GrpcAdapter.Point
        {
            Cpu = cpu, Condition = bp.Condition.Trim(), Format = bp.LogFormat, Label = bp.Label, HitTarget = bp.HitTarget,
            Enabled = bp.Enabled, Temporary = bp.Temporary, Log = bp.Action == V1.BreakpointAction.Log
        };
        try
        {
            if (point.Condition.Length != 0) point.When = new Expression(point.Condition);
            if (point.Format.Length != 0) point.Message = new LogFormat(point.Format);
        }
        catch (FormatException error) { throw RpcError.Invalid("Bad expression: " + error.Message); }
        foreach (var expression in (point.Message?.Values ?? []).Concat(point.When != null ? [point.When] : []))
        {
            foreach (string name in expression.Names)
                if (!(cpu < 0 && name is "address" or "size" or "write") &&
                    !context.Target.Processors[Math.Max(cpu, 0)].Registers.Any(r => r.Id == name || r.Alias == name) &&
                    !(cpu < 0 && context.Target.Processors.Any(p => p.Registers.Any(r => r.Id == name || r.Alias == name))))
                    throw RpcError.Invalid($"No register '{name}'");
            foreach (string space in expression.Spaces)
                if (!context.Target.Spaces.Any(s => s.Id == space)) throw RpcError.Invalid($"No memory space '{space}'");
        }
        return point;
    }

    // Sets or clears the debugger's own record of a point.
    private static bool Install(GrpcAdapter target, GrpcAdapter.Point point, bool on) => point.Watch
        ? on ? target.SetWatch(point.Id, point.Space, point.Address, point.Length, point.Read, point.Write) : target.RemoveWatch(point.Id)
        : on ? target.SetBreakpoint(point.Cpu, point.Key) : target.RemoveBreakpoint(point.Cpu, point.Key);

    // Known before its record is installed: the CPU may stop on it at once.
    private static void AddPoint(GrpcAdapter target, GrpcAdapter.Point point)
    {
        GrpcAdapter.Point? replaced;
        lock (target.Points)
        {
            target.Points.TryGetValue(point.Id, out replaced);
            target.Points[point.Id] = point;
        }
        // A disabled point keeps no record of its own; setting one over an enabled one removes that.
        if (!point.Enabled)
        {
            if (replaced?.Enabled == true) Install(target, replaced, on: false);
        }
        else if (!Install(target, point, on: true))
        {
            lock (target.Points) { if (replaced != null) target.Points[point.Id] = replaced; else target.Points.Remove(point.Id); }
            throw RpcError.Unavailable(point.Watch ? "Watch rejected" : "Breakpoint rejected");
        }
        if (point.Temporary) StartWatcher(); // it removes the point after its hit
    }

    // The record key of an address: the CPU's own (its id, a bus space of it, or none named), or
    // the offset in one of its physical spaces.
    internal static ulong BreakpointKey(CdpContext context, int cpu, V1.Address location)
    {
        GrpcAdapter target = context.Target;
        int space = Array.FindIndex(target.Spaces, s => s.Id == location.Space);
        if (space >= 0 && !target.Spaces[space].Bus)
        {
            if (!target.ExecutesFrom(cpu, space)) throw RpcError.Invalid("That CPU does not execute from this space");
            if (location.Address_ >= target.Spaces[space].Size) throw RpcError.Invalid("Address outside memory space");
            return ((ulong)(space + 1) << 32) | location.Address_;
        }
        if (location.Space != "" && location.Space != target.Processors[cpu].Id && (space < 0 || target.Spaces[space].Cpu != cpu))
            throw RpcError.Invalid("Wrong code space");
        return CodeAddress(target, cpu, location.Address_) ?? throw RpcError.Invalid("Invalid PC");
    }

    // A CPU address as its Bits-wide value: as given, or sign-extended to 64 bits (a MIPS PC in
    // its 32-bit compatibility space). Null when it is neither.
    internal static ulong? CodeAddress(GrpcAdapter target, int cpu, ulong address)
    {
        int bits = target.Processors[cpu].Bits;
        if (bits >= 64) return address;
        ulong low = address & ((1UL << bits) - 1);
        ulong extended = (ulong)((long)(low << (64 - bits)) >> (64 - bits));
        return address == low || address == extended ? low : null;
    }

    // Watch ids: the top bit set (breakpoint ids never reach it), then a counter.
    private static ulong nextWatchId;
    internal static bool IsWatchId(ulong id) => (id >> 63) != 0;

    private static V1.Breakpoint WatchRecord(CdpContext context, (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write) watch) => Described(context, new()
    {
        Id = watch.Id, Kind = watch.Read && watch.Write ? V1.BreakpointKind.Access : watch.Write ? V1.BreakpointKind.Write : V1.BreakpointKind.Read,
        Address = new V1.Address { Space = context.Target.Spaces[watch.Space].Id, Address_ = watch.Address },
        Length = watch.Length
    });

    // A read/write/access breakpoint: a memory watch on the bytes, for every CPU and device.
    private static V1.SetBreakpointReply SetWatch(CdpContext context, V1.Breakpoint bp)
    {
        GrpcAdapter target = context.Target;
        if (!target.SupportsWatches) throw RpcError.Unsupported();
        var location = bp.Address ?? throw RpcError.Invalid("Missing address");
        int space = location.Space.Length == 0 ? Array.FindIndex(target.Spaces, s => s.Bus) : Array.FindIndex(target.Spaces, s => s.Id == location.Space);
        if (space < 0) throw RpcError.Invalid("Unknown memory space");
        ulong length = Math.Max(1UL, bp.Length);
        if (location.Address_ >= target.Spaces[space].Size || length > target.Spaces[space].Size - location.Address_)
            throw RpcError.Invalid("Address outside memory space");
        var point = NewPoint(context, bp, -1);
        point.Watch = true;
        point.Id = GrpcAdapter.WatchId(space, Interlocked.Increment(ref nextWatchId));
        point.Space = space;
        point.Address = location.Address_;
        point.Length = length;
        point.Read = bp.Kind is V1.BreakpointKind.Read or V1.BreakpointKind.Access;
        point.Write = bp.Kind is V1.BreakpointKind.Write or V1.BreakpointKind.Access;
        AddPoint(target, point);
        return new V1.SetBreakpointReply { Breakpoint = WatchRecord(context, (point.Id, space, point.Address, length, point.Read, point.Write)) };
    }

    private static V1.SetBreakpointReply SetBreakpoint(CdpContext context, V1.SetBreakpointRequest request, CancellationToken cancel)
    {
        var bp = request.Breakpoint ?? throw RpcError.Invalid("Missing breakpoint");
        if (bp.Kind is V1.BreakpointKind.Read or V1.BreakpointKind.Write or V1.BreakpointKind.Access)
            return SetWatch(context, bp);
        if (bp.Kind > V1.BreakpointKind.Execute) throw RpcError.Unsupported();
        int index = context.Cpu(bp.Cpu);
        if (!context.Target.CanBreak(index)) throw RpcError.Unsupported();
        ulong key = BreakpointKey(context, index, bp.Address ?? throw RpcError.Invalid("Missing address"));
        var point = NewPoint(context, bp, index);
        point.Id = BreakpointId(index, key);
        point.Key = key;
        AddPoint(context.Target, point);
        return new V1.SetBreakpointReply { Breakpoint = BreakpointRecord(context, index, key) };
    }

    private static V1.RemoveBreakpointReply RemoveBreakpoint(CdpContext context, V1.RemoveBreakpointRequest request, CancellationToken cancel)
    {
        if (!DropPoint(context.Target, request.Id)) throw new RpcError(5, "Unknown breakpoint");
        return new V1.RemoveBreakpointReply();
    }

    // Removes a breakpoint or watch by id: the debugger's record and what CDP keeps with it.
    internal static bool DropPoint(GrpcAdapter target, ulong id)
    {
        GrpcAdapter.Point? point;
        lock (target.Points) target.Points.TryGetValue(id, out point);
        // Out of the console first: an arrival meanwhile still finds its condition and count.
        int cpu = (int)(id >> 40) - 1;
        bool removed = point is { Enabled: false } || (IsWatchId(id) ? target.RemoveWatch(id) :
            (uint)cpu < target.Processors.Length && target.RemoveBreakpoint(cpu, id & 0xFF_FFFF_FFFFUL));
        lock (target.Points) target.Points.Remove(id);
        return removed;
    }

    private static V1.SetBreakpointEnabledReply SetBreakpointEnabled(CdpContext context, V1.SetBreakpointEnabledRequest request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        GrpcAdapter.Point? point;
        lock (target.Points) target.Points.TryGetValue(request.Id, out point);
        if (point == null)
        {
            // One the debugger window set: CDP keeps it from here on.
            ulong key = request.Id & 0xFF_FFFF_FFFFUL;
            int cpu = (int)(request.Id >> 40) - 1;
            bool known = false;
            if (!IsWatchId(request.Id) && (uint)cpu < target.Breakpoints.Length)
                lock (target.BreakpointLock) known = target.Breakpoints[cpu].ContainsKey(key);
            if (!known) throw new RpcError(5, "Unknown breakpoint");
            if (request.Enabled) return new V1.SetBreakpointEnabledReply();
            point = new GrpcAdapter.Point { Id = request.Id, Cpu = cpu, Key = key };
            lock (target.Points) target.Points[request.Id] = point;
        }
        if (point.Enabled == request.Enabled) return new V1.SetBreakpointEnabledReply();
        lock (target.Points) point.Enabled = request.Enabled;
        if (!Install(target, point, request.Enabled) && request.Enabled)
        {
            lock (target.Points) point.Enabled = false;
            throw RpcError.Unavailable("Breakpoint rejected");
        }
        return new V1.SetBreakpointEnabledReply();
    }

    private static V1.ListBreakpointsReply ListBreakpoints(CdpContext context, V1.ListBreakpointsRequest request, CancellationToken cancel)
    {
        var list = new V1.ListBreakpointsReply();
        lock (context.Target.BreakpointLock)
            for (int i = 0; i < context.Target.Breakpoints.Length; i++)
                foreach (ulong key in context.Target.Breakpoints[i].Keys)
                    if (!IsRunTarget(context.Target, i, key)) list.Breakpoints.Add(BreakpointRecord(context, i, key));
        foreach (var watch in context.Target.Watches())
        {
            lock (context.Target.TraceWatches) if (context.Target.TraceWatches.ContainsKey(watch.Id)) continue;
            list.Breakpoints.Add(WatchRecord(context, watch));
        }
        GrpcAdapter.Point[] disabled;
        lock (context.Target.Points) disabled = context.Target.Points.Values.Where(p => !p.Enabled).ToArray();
        foreach (var point in disabled)
            list.Breakpoints.Add(point.Watch
                ? WatchRecord(context, (point.Id, point.Space, point.Address, point.Length, point.Read, point.Write))
                : BreakpointRecord(context, point.Cpu, point.Key));
        return list;
    }

    private static MemorySpace Space(CdpContext context, string id)
    {
        if (context.Target.Spaces.Length == 0) throw RpcError.Unsupported();
        return id.Length == 0 ? context.Target.Spaces[0] : Array.Find(context.Target.Spaces, s => s.Id == id)
            ?? throw RpcError.Invalid("Unknown memory space");
    }

    private static V1.ReadMemoryReply ReadMemory(CdpContext context, V1.AddressRange? range, CancellationToken cancel)
    {
        range ??= new V1.AddressRange();
        GrpcAdapter target = context.Target;
        if (!target.Spaces.Any(s => s.Id == range.Space) && Array.FindIndex(target.Processors, p => p.Id == range.Space) is int runner and >= 0)
            return ReadCodeSpace(context, runner, range, cancel);
        MemorySpace space = Space(context, range.Space);
        if (range.Address > space.Size || range.Length > space.Size - range.Address) throw RpcError.Invalid("Address outside memory space");
        if (range.Length > (uint)Array.MaxLength) throw RpcError.BufferSize();
        byte[] data = new byte[(int)range.Length];
        var reply = new V1.ReadMemoryReply();
        if (!space.Bus)
        {
            // Never past the memory there is (a small cartridge's RAM): the bus has other bytes there.
            List<(int Start, int End)> holes = new();
            CopyRange(target, Array.IndexOf(target.Spaces, space), range.Address, data, holes, 0);
            foreach (var (start, end) in holes) reply.Unreadable.Add(new V1.ByteSpan { Offset = (uint)start, Length = (uint)(end - start) });
            reply.Data = data;
            return reply;
        }
        int offset = 0, unreadable = -1;
        if (data.Length != 0 && target.TryReadBlock(checked((uint)(space.Origin + range.Address)), data)) offset = data.Length;
        while (offset < data.Length)
        {
            cancel.ThrowIfCancellationRequested();
            uint at = checked((uint)(space.Origin + range.Address + (uint)offset));
            int left = data.Length - offset;
            byte size = (byte)(left >= 8 ? 8 : left >= 4 ? 4 : left >= 2 ? 2 : 1);
            byte[] block = target.Read(at, size);
            while (block.Length != size && size > 1)
            {
                size >>= 1;
                block = target.Read(at, size);
            }
            if (block.Length == 0)
            {
                if (unreadable < 0) unreadable = offset;
            }
            else
            {
                if (unreadable >= 0)
                {
                    reply.Unreadable.Add(new V1.ByteSpan { Offset = (uint)unreadable, Length = (uint)(offset - unreadable) });
                    unreadable = -1;
                }
                block.CopyTo(data, offset);
            }
            offset += size;
        }
        if (unreadable >= 0) reply.Unreadable.Add(new V1.ByteSpan { Offset = (uint)unreadable, Length = (uint)(offset - unreadable) });
        reply.Data = data;
        return reply;
    }

    private static V1.TranslateReply Translate(CdpContext context, V1.TranslateRequest request, CancellationToken cancel)
    {
        int cpu = context.Cpu(request.Cpu);
        if (CodeAddress(context.Target, cpu, request.Address) is not ulong address || address > uint.MaxValue) throw RpcError.Invalid("Invalid address");
        if (!context.Target.Translate(cpu, (uint)address, request.Write, out int space, out ulong offset)) return new V1.TranslateReply();
        return new V1.TranslateReply { Mapped = true, Physical = new V1.Address { Space = context.Target.Spaces[space].Id, Address_ = offset } };
    }

    private static V1.ReadManyReply ReadMany(CdpContext context, V1.ReadManyRequest request, CancellationToken cancel)
    {
        var reply = new V1.ReadManyReply();
        foreach (var range in request.Ranges) reply.Results.Add(ReadMemory(context, range, cancel));
        return reply;
    }

    // A CPU's own addresses where no space is its bus: what it would run there. A DSP's address
    // counts its words, the length bytes.
    private static V1.ReadMemoryReply ReadCodeSpace(CdpContext context, int cpu, V1.AddressRange range, CancellationToken cancel)
    {
        Processor processor = context.Target.Processors[cpu];
        uint unit = (uint)Math.Max(1, context.Debugger.AddressUnit(processor.DebugIndex));
        ulong size = 1UL << processor.Bits;
        if (processor.InstructionBytes == 0) throw RpcError.Unsupported();
        if (range.Address > size || range.Length > (size - range.Address) * unit) throw RpcError.Invalid("Address outside memory space");
        if (range.Length > MostCodeBytes) throw RpcError.Invalid($"At most {MostCodeBytes >> 20} MiB at a time");
        byte[] data = new byte[(int)range.Length];
        List<(int Start, int End)> pieces = new();
        ReadCode(Owner.Of(context), context.Debugger, processor.DebugIndex, range.Address, unit, data, 0, pieces, cancel);
        var reply = new V1.ReadMemoryReply { Data = data };
        int reached = 0;
        foreach (var (start, end) in pieces)
        {
            if (start > reached) reply.Unreadable.Add(new V1.ByteSpan { Offset = (uint)reached, Length = (uint)(start - reached) });
            reached = end;
        }
        if (reached < data.Length) reply.Unreadable.Add(new V1.ByteSpan { Offset = (uint)reached, Length = (uint)(data.Length - reached) });
        return reply;
    }

    private static V1.WriteMemoryReply WriteMemory(CdpContext context, V1.WriteMemoryRequest request, CancellationToken cancel)
    {
        var address = request.Address ?? new V1.Address();
        MemorySpace space = Space(context, address.Space);
        byte[] data = request.Data;
        if (address.Address_ > space.Size || (ulong)data.Length > space.Size - address.Address_) throw RpcError.Invalid("Address outside memory space");
        if (!space.Writable) throw new RpcError(7, "Read-only memory space");
        int offset = 0;
        if (!space.Bus && context.Target.WriteRegion(Array.IndexOf(context.Target.Spaces, space), (uint)address.Address_).Region >= 0)
        {
            // The memory itself, through the debugger window's own edit (compiled code of it goes).
            while (offset < data.Length)
            {
                cancel.ThrowIfCancellationRequested();
                var (region, at) = context.Target.WriteRegion(Array.IndexOf(context.Target.Spaces, space), (uint)address.Address_ + (uint)offset);
                int size = Math.Min(4096 - (int)(at & 4095), data.Length - offset); // no region starts inside a page
                if (region < 0 || !context.Debugger.WriteMemory(region, at, data.AsSpan(offset, size).ToArray())) break;
                offset += size;
            }
            return new V1.WriteMemoryReply { Written = (uint)offset };
        }
        while (offset < data.Length)
        {
            cancel.ThrowIfCancellationRequested();
            uint at = checked((uint)(space.Origin + address.Address_ + (uint)offset));
            int left = data.Length - offset;
            byte size = (byte)(left >= 8 ? 8 : left >= 4 ? 4 : left >= 2 ? 2 : 1);
            while (!context.Target.Write(at, data.AsSpan(offset, size).ToArray()))
            {
                if (size == 1) return new V1.WriteMemoryReply { Written = (uint)offset };
                size >>= 1;
            }
            offset += size;
        }
        return new V1.WriteMemoryReply { Written = (uint)offset };
    }

    private static V1.ReadRegistersReply ReadRegisters(CdpContext context, V1.ReadRegistersRequest request, CancellationToken cancel)
    {
        int cpu = context.Cpu(request.Cpu);
        var registers = context.Target.Processors[cpu].Registers;
        if (registers.Length == 0) throw RpcError.Unsupported();
        var groups = request.Groups.ToHashSet();
        var reply = new V1.ReadRegistersReply { Isa = context.Target.Isa(cpu) };
        Span<byte> bytes = stackalloc byte[16];
        foreach (var reg in registers)
        {
            if (groups.Count > 0 && !groups.Contains(reg.Group)) continue;
            bytes.Clear();
            if (!context.Target.AccessRegister(cpu, reg, bytes, false))
            {
                if (reg.Id != "pc") continue;
                ulong pc = context.Pc(cpu);
                if (pc == ulong.MaxValue) continue;
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, pc);
            }
            var value = new V1.Value { Bytes = bytes[..((reg.Bits + 7) / 8)].ToArray() };
            if (reg.Bits <= 64) value.U64 = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            reply.Values[reg.Id] = value;
        }
        return reply;
    }

    private static V1.WriteRegisterReply WriteRegister(CdpContext context, V1.WriteRegisterRequest request, CancellationToken cancel)
    {
        int cpu = context.Cpu(request.Cpu);
        var registers = context.Target.Processors[cpu].Registers;
        if (registers.Length == 0) throw RpcError.Unsupported();
        var reg = Array.Find(registers, entry => entry.Id == request.Register || entry.Alias == request.Register)
            ?? throw RpcError.Invalid("Unknown register");
        if (!reg.Writable) throw new RpcError(7, "Read-only register");
        var value = request.Value ?? throw RpcError.Invalid("Missing register value");
        int width = (reg.Bits + 7) / 8;
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        if (value.Bytes.Length != 0)
        {
            if (value.Bytes.Length != width) throw RpcError.Invalid("Incorrect register width");
            value.Bytes.CopyTo(bytes);
        }
        else if (value.U64 is ulong number) BinaryPrimitives.WriteUInt64LittleEndian(bytes, number);
        else throw RpcError.Invalid("Missing register value");
        if (reg.Bits < 64 && BinaryPrimitives.ReadUInt64LittleEndian(bytes) >> reg.Bits != 0)
            throw RpcError.Invalid("Value exceeds register width");
        if (!context.Target.AccessRegister(cpu, reg, bytes, true)) throw RpcError.Invalid("Register write rejected");
        return new V1.WriteRegisterReply();
    }

    private static V1.DisassembleReply Disassemble(CdpContext context, V1.DisassembleRequest request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        int cpu = context.Cpu(request.Cpu);
        var processor = target.Processors[cpu];
        // The CPU's instruction set now, or another it switches to (thumb).
        string isa = request.Isa.Length != 0 ? request.Isa : target.Isa(cpu);
        if (processor.InstructionBytes == 0 || isa != target.Isa(cpu) && isa != processor.Isa && !(isa == "thumb" && processor.Isa.EndsWith('t') | processor.Isa.EndsWith("te")))
            throw RpcError.Unsupported();
        var address = request.Address ?? new V1.Address();
        string space = address.Space;
        // A memory it runs from (by offset there), or the CPU's own addresses.
        int memory = CodeSpace(context, cpu, space);
        if (memory >= 0 && !target.ExecutesFrom(cpu, memory)) throw RpcError.Invalid("Wrong code space");
        ulong pc = address.Address_;
        // A 64-bit CPU's own pc is the 32-bit address sign-extended.
        if (processor.Bits == 32 && pc >> 31 == 0x1FFFFFFFF) pc = (uint)pc;
        int stride = isa == "thumb" ? 2 : processor.InstructionBytes;
        bool fixedWidth = CodeFlow.FixedWidth(isa);
        // Addresses count the processor's address units (bytes, or a DSP's 16-bit words).
        uint unit = (uint)Math.Max(1, context.Debugger.AddressUnit(processor.DebugIndex));
        if (pc >= 1UL << processor.Bits || pc * unit % (uint)stride != 0) throw RpcError.Invalid("Invalid instruction address");
        byte[] inline = request.Data;
        ulong count = request.Count;
        if (inline.Length != 0) count = (ulong)inline.Length / (uint)stride;
        else if (memory >= 0)
        {
            if (unit != 1) throw RpcError.Invalid("Disassemble it by the CPU's addresses");
            ulong size = target.Spaces[memory].Size;
            if (pc >= size) throw RpcError.Invalid("Address outside memory space");
            inline = new byte[(int)Math.Min(size - pc, Math.Min(count * (fixedWidth ? (uint)stride : 16u), MostCodeBytes))];
            CopyRange(target, memory, pc, inline, new(), 0);
            if (inline.Length == 0) return new V1.DisassembleReply();
        }
        ulong before = !fixedWidth || inline.Length != 0 ? 0 : Math.Min(request.Before, pc * unit / (uint)stride);
        pc -= before * (uint)stride / unit;
        ulong remaining = count + before;
        ulong end = 1UL << processor.Bits;
        var result = new V1.DisassembleReply();
        ulong here = context.Paused ? context.Pc(cpu) : ulong.MaxValue;
        // Whether the first instruction is itself a delay slot: from the one before it.
        bool slot = false;
        if (fixedWidth && inline.Length == 0 && pc >= (ulong)stride &&
            context.Debugger.ReadExecution(processor.DebugIndex, pc - (ulong)stride, stride) is { } prior && prior.Length >= stride)
            slot = CodeFlow.Of(isa, prior, stride, pc - (ulong)stride, "").DelaySlot;
        // The execution reader works one page at a time. Resume at the first undecoded
        // instruction, including any partial one at the edge.
        while (remaining > 0 && pc < end)
        {
            cancel.ThrowIfCancellationRequested();
            ulong needed = remaining * (uint)stride + (fixedWidth ? 0u : 16u);
            int size = (int)Math.Min(4096UL, Math.Min((end - pc) * unit, needed));
            var bytes = inline.Length == 0 ? context.Debugger.ReadExecution(processor.DebugIndex, pc, size) : inline;
            int offset = 0;
            while (remaining > 0 && offset < bytes.Length && pc < end)
            {
                string line = context.Debugger.Disassemble(processor.DebugIndex, bytes, offset, (uint)pc, isa, out int width).Trim();
                if (width <= 0 || line.Length == 0) return result;
                if (offset != 0 && line.StartsWith("truncated", StringComparison.OrdinalIgnoreCase)) break;
                if (width > bytes.Length - offset || (uint)width > (end - pc) * unit) break;
                int split = line.IndexOfAny([' ', '\t']);
                var flow = CodeFlow.Of(isa, bytes.AsSpan(offset), width, pc, line);
                var instruction = new V1.Instruction
                {
                    Address = pc, Bytes = bytes.AsSpan(offset, width).ToArray(),
                    Mnemonic = split < 0 ? line : line[..split], Operands = split < 0 ? "" : line[split..].TrimStart(), Text = line,
                    Flow = flow.Flow, Target = flow.Target, InDelaySlot = slot
                };
                if (inline.Length == 0 && request.Hints != V1.HintLevel.None)
                    instruction.Hint = Hint(context, cpu, instruction, request.Hints, pc == (CodeAddress(target, cpu, here) ?? ulong.MaxValue));
                result.Instructions.Add(instruction);
                slot = flow.DelaySlot;
                pc += (uint)width / unit;
                offset += width;
                remaining--;
            }
            if (inline.Length != 0 || offset == 0) break;
        }
        return result;
    }

    // What an instruction refers to: its target; and at the CPU's PC the memory its operands reach
    // and (in full) the registers they name, with their values now.
    private static string Hint(CdpContext context, int cpu, V1.Instruction instruction, V1.HintLevel level, bool current)
    {
        List<string> parts = new();
        int digits = (context.Target.Processors[cpu].Bits + 3) / 4;
        if (instruction.Target is ulong target) parts.Add("-> 0x" + target.ToString("X" + digits));
        if (!current) return string.Join("; ", parts);
        string operands = instruction.Operands.ToLowerInvariant();
        // Base plus displacement: $10(sp), -4(r31), 0x10(a0).
        var memory = System.Text.RegularExpressions.Regex.Match(operands, @"(-?)(?:\$|0x)?([0-9a-f]*)\(\$?([a-z0-9]+)\)");
        if (memory.Success && context.Target.RegisterValue(cpu, memory.Groups[3].Value) is long from)
        {
            uint.TryParse(memory.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out uint distance);
            uint at = (uint)from + (uint)(memory.Groups[1].Length != 0 ? -(int)distance : (short)distance);
            Span<byte> word = stackalloc byte[4];
            int bus = context.Target.BusSpace(cpu);
            string value = "";
            // The RSP's bus is its instruction memory: its loads are from the other one.
            if (bus >= 0 && context.Target.Processors[cpu].Isa != "rsp" && context.Target.ReadSpace(bus, at, word))
                value = $" = 0x{(context.Target.Processors[cpu].BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(word) : BinaryPrimitives.ReadUInt32LittleEndian(word)):X8}";
            parts.Add("[0x" + at.ToString("X" + digits) + "]" + value);
        }
        if (level == V1.HintLevel.Full)
        {
            HashSet<string> named = new();
            foreach (System.Text.RegularExpressions.Match word in System.Text.RegularExpressions.Regex.Matches(operands, @"(?<![\w$])\$?[a-z][a-z0-9]*(?!\w)"))
            {
                string name = word.Value.TrimStart('$');
                if (named.Add(name) && context.Target.RegisterValue(cpu, name) is long value) parts.Add($"{name} = 0x{value:X}");
            }
        }
        return string.Join("; ", parts);
    }
}
