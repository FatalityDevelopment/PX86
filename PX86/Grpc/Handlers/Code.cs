using System.Text.RegularExpressions;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Code: finding instructions by their text or where they go.
internal static partial class Cdp
{
    private const ulong MostCodeBytes = 64UL << 20;
    private const uint DefaultCodeMatches = 10_000, MostCodeMatches = 1_000_000;
    // Bytes copied, or decoded where that needs the console, each time the page lock is taken.
    private const int CodePart = 256 << 10;
    // What an instruction that starts in the range may have past its end.
    private const int CodeTail = 16;

    private static void RegisterCode()
    {
        Handle<V1.AssembleRequest, V1.AssembleReply>("Code/Assemble", (request, cancel) => Task.FromResult(Assemble(request, cancel)));
        Handle<V1.CodeSearchRequest, V1.CodeSearchReply>("Code/Search", (request, cancel) => Task.FromResult(SearchCode(request, cancel)));
    }

    private static V1.CodeSearchReply SearchCode(V1.CodeSearchRequest request, CancellationToken cancel)
    {
        Regex? expression = null;
        if (request.Regex && request.Pattern.Length != 0)
            // Time linear in the text, whatever the expression.
            try { expression = new Regex(request.Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException) { throw RpcError.Invalid("Bad expression: " + error.Message); }
        var targets = request.Targets.Select(t => (t.Address, t.Length)).ToArray();
        var reply = new V1.CodeSearchReply();
        var range = request.Range ?? new V1.AddressRange();
        if (range.Length > MostCodeBytes) throw RpcError.Invalid($"At most {MostCodeBytes >> 20} MiB at a time");
        int limit = (int)Math.Min(request.Limit == 0 ? DefaultCodeMatches : request.Limit, MostCodeMatches);

        // The code: a copy, `lead` bytes into the buffer so that it is aligned there as in memory.
        var (owner, debugger, cpu, isa, space) = CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active();
            int index = context.Cpu(request.Cpu);
            if (context.Target.Processors[index].InstructionBytes == 0) throw RpcError.Unsupported();
            return (Owner.Of(context), context.Debugger, index, context.Target.Isa(index), CodeSpace(context, index, range.Space));
        });
        GrpcAdapter target = owner.Target;
        var processor = target.Processors[cpu];
        uint unit = (uint)Math.Max(1, debugger.AddressUnit(processor.DebugIndex));
        int stride = isa == "thumb" ? 2 : processor.InstructionBytes;
        ulong start = range.Address;
        int length = (int)range.Length, tail = CodeTail;
        // A CPU's range counts its addresses, a memory's its bytes.
        if (space < 0)
        {
            start = CodeAddress(target, cpu, start) ?? throw RpcError.Invalid("Address outside the CPU's space");
            ulong end = processor.Bits >= 64 ? ulong.MaxValue : 1UL << processor.Bits;
            if (range.Length > end - start) throw RpcError.Invalid("Address outside the CPU's space");
            if (range.Length * unit > MostCodeBytes) throw RpcError.Invalid($"At most {MostCodeBytes >> 20} MiB at a time");
            length *= (int)unit;
            tail = (int)Math.Min(CodeTail, Math.Min(end - start, uint.MaxValue) * unit - (ulong)length);
        }
        if (length == 0 || expression == null && request.Pattern.Length == 0 && targets.Length == 0) return reply;
        int lead = (int)(start * (space < 0 ? unit : 1) & 15);
        byte[] code;
        List<(int Start, int End)> pieces = new();
        if (space < 0)
        {
            code = new byte[lead + length + tail];
            ReadCode(owner, debugger, processor.DebugIndex, start, unit, code, lead, pieces, cancel);
        }
        else
        {
            ulong size = target.Spaces[space].Size;
            if (start >= size || range.Length > size - start) throw RpcError.Invalid("Address outside memory space");
            tail = (int)Math.Min(CodeTail, size - start - range.Length);
            var image = CopyMemory(owner, [new Region(space, start, length + tail)], cancel)[0];
            code = new byte[lead + length + tail];
            image.Data.AsSpan(0, length + tail).CopyTo(code.AsSpan(lead));
            foreach (var (from, to) in image.Pieces(0, length + tail)) pieces.Add((lead + from, lead + to));
        }
        int last = lead + length; // no instruction starts here or later

        ulong AddressAt(int offset) => start + (ulong)(offset - lead) / (space < 0 ? unit : 1);
        // One instruction: its width, and whether it matches.
        bool Matches(int offset, bool fixedWidth, ref char[] text, out int width)
        {
            ulong address = AddressAt(offset);
            // Where code of a memory goes is known as offsets in it too, as far as it is relative.
            ulong pc = space < 0 ? address : address / unit;
            string line = "";
            width = stride;
            if (!fixedWidth || request.Pattern.Length != 0)
                line = debugger.Disassemble(processor.DebugIndex, code, offset, (uint)pc, isa, out width).Trim();
            if (width <= 0 || line.Length == 0) width = stride;
            if (targets.Length != 0 && offset + width <= code.Length && CodeFlow.Of(isa, code.AsSpan(offset), width, pc, line).Target is ulong to)
                foreach (var (at, count) in targets)
                    if (to - at < count) return true;
            if (request.Pattern.Length == 0 || line.Length == 0) return false;
            if (text.Length < line.Length + 24) text = new char[line.Length + 256];
            address.TryFormat(text, out int written, "x8");
            text[written++] = ' ';
            int split = line.AsSpan().IndexOfAny(' ', '\t');
            if (split < 0) split = line.Length;
            line.AsSpan(0, split).CopyTo(text.AsSpan(written));
            written += split;
            var operands = line.AsSpan(split).TrimStart();
            if (operands.Length != 0)
            {
                text[written++] = ' ';
                operands.CopyTo(text.AsSpan(written));
                written += operands.Length;
            }
            ReadOnlySpan<char> all = text.AsSpan(0, written);
            return expression?.IsMatch(all) ?? all.Contains(request.Pattern, StringComparison.OrdinalIgnoreCase);
        }

        // Whether there is room for more.
        bool Add(IEnumerable<ulong> found)
        {
            foreach (ulong address in found)
            {
                if (reply.Addresses.Count == limit)
                {
                    reply.Truncated = true;
                    return false;
                }
                reply.Addresses.Add(address);
            }
            return true;
        }

        if (CodeFlow.FixedWidth(isa))
        {
            // Decoded from the bytes alone, so away from the console and on several threads, half of
            // them: the game runs on.
            int threads = Math.Max(1, Environment.ProcessorCount / 2);
            List<(int From, int To)> parts = new();
            foreach (var (from, to) in pieces)
                for (int at = (from + stride - 1) / stride * stride; at < Math.Min(to, last); at += CodePart) parts.Add((at, Math.Min(at + CodePart, to)));
            var found = new List<ulong>[threads * 4];
            for (int first = 0; first < parts.Count; first += found.Length)
            {
                int count = Math.Min(found.Length, parts.Count - first);
                try
                {
                    Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancel }, i =>
                    {
                        List<ulong> matches = found[i] = new();
                        char[] text = new char[256];
                        var (from, to) = parts[first + i];
                        for (int at = from; at + stride <= to && at < last && matches.Count <= limit; at += stride)
                        {
                            if ((at & 0xFFFF) < stride) cancel.ThrowIfCancellationRequested();
                            if (Matches(at, true, ref text, out _)) matches.Add(AddressAt(at));
                        }
                    });
                }
                catch (AggregateException errors) when (errors.InnerException is OperationCanceledException canceled) { throw canceled; }
                for (int i = 0; i < count; i++)
                    if (!Add(found[i])) return reply;
            }
            return reply;
        }

        // Of varying width: one after the other from where the range (or what can be read of it)
        // starts. Some of these disassemblers look at the processor's mode, so with the console held.
        char[] buffer = new char[256];
        List<ulong> some = new();
        foreach (var (from, to) in pieces)
            for (int at = from; at < Math.Min(to, last); )
            {
                some.Clear();
                at = CdpContext.Locked(cancel, () =>
                {
                    RequireOwner(owner);
                    int here = at, until = Math.Min(Math.Min(to, last), at + CodePart / 4);
                    while (here < until)
                    {
                        if (Matches(here, false, ref buffer, out int width) && here + width <= to) some.Add(AddressAt(here));
                        here += width;
                    }
                    return here;
                });
                if (!Add(some)) return reply;
            }
        return reply;
    }

    // -1 for the CPU's own addresses; otherwise a memory, by its offsets.
    private static int CodeSpace(CdpContext context, int cpu, string id)
    {
        MemorySpace[] spaces = context.Target.Spaces;
        if (id.Length == 0 || id == context.Target.Processors[cpu].Id) return -1;
        int index = Array.FindIndex(spaces, s => s.Id == id);
        if (index < 0) throw RpcError.Invalid("Unknown memory space");
        if (!spaces[index].Bus) return index;
        return spaces[index].Cpu == cpu ? -1 : throw RpcError.Invalid("Wrong code space");
    }

    // Copies what the CPU would run from `start` on into `code`, `lead` bytes in, and lists what
    // there is of it (pieces next to each other joined).
    private static void ReadCode(Owner owner, IConsoleDebugger debugger, int processor, ulong start, uint unit, byte[] code, int lead, List<(int Start, int End)> pieces, CancellationToken cancel)
    {
        const int Page = 4096;
        for (int at = lead; at < code.Length; )
            at = CdpContext.Locked(cancel, () =>
            {
                RequireOwner(owner);
                int here = at;
                for (int until = Math.Min(code.Length, at + CodePart); here < until; )
                {
                    ulong address = start + (ulong)(here - lead) / unit;
                    // To the end of its page: the next one may be missing.
                    int size = Math.Min(code.Length - here, Page - (int)(address * unit % Page));
                    byte[] bytes = debugger.ReadExecution(processor, address, size);
                    int read = Math.Min(bytes.Length, size);
                    bytes.AsSpan(0, read).CopyTo(code.AsSpan(here));
                    if (read != 0)
                    {
                        if (pieces.Count != 0 && pieces[^1].End == here) pieces[^1] = (pieces[^1].Start, here + read);
                        else pieces.Add((here, here + read));
                    }
                    here += size;
                }
                return here;
            });
    }
}
