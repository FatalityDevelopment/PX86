using System.Buffers.Binary;

namespace PX86.Grpc;

internal sealed partial class ConsoleDebug
{
    private Reply Registers(Request r, bool write)
    {
        int cpu = Cpu(r.Text(1));
        var registers = target.Processors[cpu].Registers;
        if (registers.Length == 0) throw RpcError.Unsupported();
        Span<byte> bytes = stackalloc byte[16];
        if (write)
        {
            RequirePaused();
            string id = r.Text(2);
            var reg = Array.Find(registers, entry => entry.Id == id || entry.Alias == id)
                ?? throw RpcError.Invalid("Unknown register");
            if (!reg.Writable) throw new RpcError(7, "Read-only register");
            var value = r.Message(3);
            int width = (reg.Bits + 7) / 8;
            bytes.Clear();
            if (!value.Bytes(1).IsEmpty)
            {
                if (value.Bytes(1).Length != width) throw RpcError.Invalid("Incorrect register width");
                value.Bytes(1).Span.CopyTo(bytes);
            }
            else if (value.Has(2)) BinaryPrimitives.WriteUInt64LittleEndian(bytes, value.Number(2));
            else throw RpcError.Invalid("Missing register value");
            if (reg.Bits < 64 && BinaryPrimitives.ReadUInt64LittleEndian(bytes) >> reg.Bits != 0)
                throw RpcError.Invalid("Value exceeds register width");
            if (!target.AccessRegister(cpu, reg, bytes, true)) throw RpcError.Invalid("Register write rejected");
            return new();
        }

        var groups = r.Strings(2).ToHashSet();
        Reply reply = new Reply().Text(2, target.Isa(cpu));
        foreach (var reg in registers)
        {
            if (groups.Count > 0 && !groups.Contains(reg.Group)) continue;
            bytes.Clear();
            if (!target.AccessRegister(cpu, reg, bytes, false))
            {
                if (reg.Id != "pc") continue;
                ulong pc = Pc(cpu);
                if (pc == ulong.MaxValue) continue;
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, pc);
            }
            Reply value = new Reply().Bytes(1, bytes[..((reg.Bits + 7) / 8)]);
            if (reg.Bits <= 64) value.Number(2, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            reply.Message(1, new Reply().Text(1, reg.Id).Message(2, value));
        }
        return reply;
    }

    private Reply Memory(string call, Request r)
    {
        if (target.Spaces.Length == 0) throw RpcError.Unsupported();
        bool write = call == "Memory/Write";
        bool many = call == "Memory/ReadMany";
        Reply reply = new();
        foreach (var range in many ? r.Messages(1) : [r.Message(1)])
        {
            string id = range.Text(1);
            var space = id.Length == 0 ? target.Spaces[0] : Array.Find(target.Spaces, s => s.Id == id)
                ?? throw RpcError.Invalid("Unknown memory space");
            ulong start = range.Number(2);
            ulong length = write ? (ulong)r.Bytes(2).Length : range.Number(3);
            if (start > space.Size || length > space.Size - start)
                throw RpcError.Invalid("Address outside memory space");
            if (length > (uint)Array.MaxLength) throw RpcError.BufferSize();
            if (write && !space.Writable) throw new RpcError(7, "Read-only memory space");
            byte[] data = write ? r.Bytes(2).ToArray() : new byte[(int)length];
            Reply read = new();
            int offset = 0, unreadable = -1;
            if (!write && data.Length != 0 && target.TryReadBlock(checked((uint)(space.Origin + start)), data))
                offset = data.Length;
            while (offset < data.Length)
            {
                cancellation.ThrowIfCancellationRequested();
                uint at = checked((uint)(space.Origin + start + (uint)offset));
                int left = data.Length - offset;
                byte size = (byte)(left >= 8 ? 8 : left >= 4 ? 4 : left >= 2 ? 2 : 1);
                if (write)
                {
                    while (!target.Write(at, data.AsSpan(offset, size).ToArray()))
                    {
                        if (size == 1) return reply.Number(1, (uint)offset);
                        size >>= 1;
                    }
                }
                else
                {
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
                            read.Message(2, SpanInfo(unreadable, offset));
                            unreadable = -1;
                        }
                        block.CopyTo(data, offset);
                    }
                }
                offset += size;
            }
            if (write) return reply.Number(1, (uint)offset);
            if (unreadable >= 0) read.Message(2, SpanInfo(unreadable, offset));
            read.Bytes(1, data);
            if (!many) return read;
            reply.Message(1, read);
        }
        return reply;

        static Reply SpanInfo(int start, int end) => new Reply().Number(1, (uint)start).Number(2, (uint)(end - start));
    }

    private Reply Disassemble(Request request)
    {
        int cpu = Cpu(request.Text(1));
        var processor = target.Processors[cpu];
        string isa = request.Text(4);
        if (processor.InstructionBytes == 0 || (isa.Length != 0 && isa != target.Isa(cpu)))
            throw RpcError.Unsupported();
        var address = request.Message(2);
        string space = address.Text(1);
        if (space.Length > 0 && space != processor.Id && space != target.Spaces.FirstOrDefault(s => s.Cpu == cpu)?.Id &&
            !target.Spaces.Any(s => s.Id == space && s.Cpu == cpu && s.Origin == 0))
            throw RpcError.Invalid("Wrong code space");
        ulong pc = address.Number(2);
        int stride = target.Isa(cpu) == "thumb" ? 2 : processor.InstructionBytes;
        if (pc >= 1UL << processor.Bits || pc % (uint)stride != 0)
            throw RpcError.Invalid("Invalid instruction address");
        var inline = request.Bytes(7);
        ulong count = checked((uint)request.Number(3));
        if (!inline.IsEmpty) count = (ulong)inline.Length / (uint)stride;
        ulong before = stride == 1 || !inline.IsEmpty ? 0 : Math.Min(checked((uint)request.Number(5)), pc / (uint)stride);
        pc -= before * (uint)stride;
        ulong remaining = count + before;
        ulong end = 1UL << processor.Bits;
        Reply result = new();
        // The local execution reader works one page at a time. Resume at the
        // first undecoded instruction, including any partial one at the edge.
        while (remaining > 0 && pc < end)
        {
            cancellation.ThrowIfCancellationRequested();
            ulong needed = remaining * (stride == 1 ? 3u : (uint)stride);
            int size = (int)Math.Min(4096UL, Math.Min(end - pc, needed));
            var bytes = inline.IsEmpty ? Debugger.ReadExecution(processor.DebugIndex, pc, size) : inline.ToArray();
            int offset = 0;
            while (remaining > 0 && offset < bytes.Length && pc < end)
            {
                string line = Debugger.Disassemble(processor.DebugIndex, bytes, offset, (uint)pc, out int width).Trim();
                if (width <= 0 || line.Length == 0) return result;
                if (width > bytes.Length - offset || (uint)width > end - pc) break;
                int split = line.IndexOfAny([' ', '\t']);
                result.Message(1, new Reply().Number(1, pc).Bytes(2, bytes.AsSpan(offset, width))
                    .Text(3, split < 0 ? line : line[..split]).Text(4, split < 0 ? "" : line[split..].TrimStart()).Text(5, line));
                pc += (uint)width;
                offset += width;
                remaining--;
            }
            if (!inline.IsEmpty || offset == 0) break;
        }
        return result;
    }

    // The debugger owns the records. Encode the CPU and address in a stable,
    // nonzero id so local changes are visible without a second breakpoint table.
    private Reply Breakpoint(string call, Request request)
    {
        Reply Point(int cpu, uint address)
        {
            string id = target.Processors[cpu].Id;
            var space = target.Spaces.FirstOrDefault(s => s.Cpu == cpu)?.Id ?? id;
            return new Reply().Number(1, ((ulong)(cpu + 1) << 32) | address).Number(2, 1).Text(3, id)
                .Message(4, new Reply().Text(1, space).Number(2, address)).Number(7, 1).Flag(9, true);
        }

        if (call == "Breakpoints/List")
        {
            Reply list = new();
            lock (target.BreakpointLock)
                for (int i = 0; i < target.Breakpoints.Length; i++)
                    foreach (uint address in target.Breakpoints[i].Keys)
                        list.Message(1, Point(i, address));
            return list;
        }
        if (call == "ClearBreakpoints")
        {
            string id = request.Text(1);
            for (int i = 0; i < target.Processors.Length; i++)
                if (id.Length == 0 || i == Cpu(id)) Accepted(target.ClearBreakpoints(i));
            return new();
        }
        if (call == "Breakpoints/Remove")
        {
            ulong id = request.Number(1);
            int cpu = (int)(id >> 32) - 1;
            if ((uint)cpu >= target.Processors.Length || !target.RemoveBreakpoint(cpu, (uint)id))
                throw new RpcError(5, "Unknown breakpoint");
            return new();
        }
        var bp = request.Message(1);
        if (bp.Number(2) > 1 || bp.Number(7) > 1 || bp.Text(6).Length != 0 || bp.Text(8).Length != 0 ||
            !bp.Flag(9) || bp.Flag(10) || bp.Number(12) != 0 || bp.Text(13).Length != 0)
            throw RpcError.Unsupported();
        int index = Cpu(bp.Text(3));
        var location = bp.Message(4);
        string source = location.Text(1);
        if (source != "" && source != target.Processors[index].Id &&
            source != target.Spaces.FirstOrDefault(s => s.Cpu == index)?.Id)
            throw RpcError.Invalid("Wrong code space");
        if (location.Number(2) >= 1UL << target.Processors[index].Bits) throw RpcError.Invalid("Invalid PC");
        uint pc = (uint)location.Number(2);
        if (!target.SetBreakpoint(index, pc)) throw RpcError.Unavailable("Breakpoint rejected");
        return new Reply().Message(1, Point(index, pc));
    }
}
