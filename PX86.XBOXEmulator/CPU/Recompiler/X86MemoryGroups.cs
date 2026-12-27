using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private const int GroupSpan = 1024, GroupLength = 48, GroupReach = 24;
        private struct GroupAccess
        {
            internal ulong Key, Class;
            internal uint Offset;
            internal int Since; // the instruction that related its registers to another one
            internal int Instruction, Slot, Size, Align, Branches, Next;
            internal bool Write, Constant;
        }
        private static readonly GroupAccess[] groupAccesses = new GroupAccess[DefaultLinearScanLimit * 2];
        private static readonly int[] groupBest = new int[DefaultLinearScanLimit + 1], groupHead = new int[DefaultLinearScanLimit],
            groupLast = new int[DefaultLinearScanLimit], firstAccess = new int[DefaultLinearScanLimit + 1];
        private static readonly X64Emitter.GroupSlots[] groupSlots = new X64Emitter.GroupSlots[DefaultLinearScanLimit];
        // The last instruction of the group an instruction belongs to, or -1.
        private static readonly int[] groupEnd = new int[DefaultLinearScanLimit];
        // Between relating two registers and using that in a group: not an entry.
        private static readonly bool[] groupNoEntry = new bool[DefaultLinearScanLimit];

        // Every register is a symbol plus a constant. Operands with the same
        // symbols differ only by a constant; the runs of them that save the
        // most lookups, without overlapping, become the groups of the section.
        private static void PlanMemoryGroups(X64Emitter emitter, int start, int stop)
        {
            Array.Fill(groupEnd, -1, start, stop - start);
            Array.Clear(groupNoEntry, start, stop - start);
            Span<uint> symbol = stackalloc uint[8], offset = stackalloc uint[8], copy = stackalloc uint[8];
            Span<int> since = stackalloc int[8];
            Span<X64Emitter.GroupOperand> operands = stackalloc X64Emitter.GroupOperand[2];
            uint symbols = 1, zero = 1; // zero: the constant 0
            for (int r = 0; r < 8; r++) { symbol[r] = copy[r] = ++symbols; offset[r] = 0; since[r] = int.MaxValue; }
            int count = 0, branches = 0;
            bool pairs = false;
            for (int i = start; i < stop; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
                firstAccess[i] = count;
                int found = emitter.GroupOperands(op, operands);
                if (found < 0)
                {
                    zero = ++symbols;
                    for (int r = 0; r < 8; r++) { symbol[r] = copy[r] = ++symbols; offset[r] = 0; since[r] = int.MaxValue; }
                    continue;
                }
                for (int n = 0; n < found; n++)
                {
                    ref readonly X64Emitter.GroupOperand operand = ref operands[n];
                    ref GroupAccess access = ref groupAccesses[count];
                    uint baseSymbol = operand.Base < 0 ? zero : symbol[operand.Base], indexSymbol = 0;
                    uint baseCopy = operand.Base < 0 ? 0 : copy[operand.Base], indexCopy = 0;
                    access.Since = operand.Base < 0 ? int.MaxValue : since[operand.Base];
                    uint at = unchecked((uint)operand.Displacement + (operand.Base < 0 ? 0 : offset[operand.Base]));
                    if (operand.Index >= 0)
                    {
                        indexSymbol = symbol[operand.Index]; indexCopy = copy[operand.Index];
                        access.Since = Math.Min(access.Since, since[operand.Index]);
                        at = unchecked(at + (offset[operand.Index] << operand.Scale));
                    }
                    access.Key = (ulong)baseSymbol << 32 | indexSymbol << 2 | (uint)operand.Scale;
                    access.Class = (ulong)baseCopy << 32 | indexCopy;
                    access.Offset = at;
                    access.Instruction = i; access.Slot = operand.Slot; access.Size = operand.Size; access.Align = operand.Align;
                    access.Write = operand.Write; access.Branches = branches; access.Next = -1;
                    access.Constant = operand.Base < 0 && operand.Index < 0;
                    for (int b = count - 1; b >= 0 && b >= count - GroupReach; b--)
                        if (groupAccesses[b].Key == access.Key) { groupAccesses[b].Next = count; pairs = true; break; }
                    count++;
                }
                if (op.Index == Op.ASM_JCC) branches++;
                Follow(op, i, symbol, offset, copy, since, ref symbols, zero);
            }
            firstAccess[stop] = count;
            if (!pairs) return;
            groupBest[stop] = 0;
            for (int i = stop - 1; i >= start; i--)
            {
                int best = groupBest[i + 1], head = -1, last = -1;
                for (int h = firstAccess[i]; h < firstAccess[i + 1]; h++)
                {
                    ref readonly GroupAccess first = ref groupAccesses[h];
                    int low = 0, high = first.Size, saved = -4;
                    bool write = first.Write;
                    for (int n = first.Next; n >= 0; n = groupAccesses[n].Next)
                    {
                        ref readonly GroupAccess access = ref groupAccesses[n];
                        int delta = unchecked((int)(access.Offset - first.Offset));
                        if (access.Instruction - i >= GroupLength || delta is < -GroupSpan or > GroupSpan) break;
                        // A store behind a branch may never come: the page may not be writable yet.
                        if (access.Write && !write && access.Branches != first.Branches) break;
                        if (access.Align > 1 && (first.Align < access.Align || (delta & (access.Align - 1)) != 0)) break;
                        low = Math.Min(low, delta); high = Math.Max(high, delta + access.Size);
                        if (high - low > GroupSpan) break;
                        write |= access.Write;
                        saved += access.Constant ? 3 : 8;
                        int total = saved + groupBest[access.Instruction + 1];
                        if (total > best) { best = total; head = h; last = n; }
                    }
                }
                groupBest[i] = best; groupHead[i] = head; groupLast[i] = last;
            }
            for (int i = start; i < stop;)
            {
                if (groupHead[i] < 0) { i++; continue; }
                ref readonly GroupAccess first = ref groupAccesses[groupHead[i]];
                int from = i, last = groupLast[i], end = groupAccesses[last].Instruction, low = 0, high = first.Size;
                bool write = first.Write;
                for (int k = i; k <= end; k++) { groupEnd[k] = end; groupSlots[k] = default; }
                for (int n = first.Next; ; n = groupAccesses[n].Next)
                {
                    ref readonly GroupAccess access = ref groupAccesses[n];
                    int delta = unchecked((int)(access.Offset - first.Offset));
                    low = Math.Min(low, delta); high = Math.Max(high, delta + access.Size);
                    write |= access.Write;
                    if (access.Class != first.Class) from = Math.Min(from, Math.Min(access.Since, first.Since));
                    ref X64Emitter.GroupSlots slots = ref groupSlots[access.Instruction];
                    if (access.Slot == 0) { slots.Role0 = 2; slots.Delta0 = delta; }
                    else { slots.Role1 = 2; slots.Delta1 = delta; }
                    if (n == last) break;
                }
                ref X64Emitter.GroupSlots own = ref groupSlots[i];
                if (first.Slot == 0) own.Role0 = 1; else own.Role1 = 1;
                own.Low = low; own.High = high; own.Write = write; own.Align = first.Align;
                for (int k = from + 1; k <= i; k++) groupNoEntry[k] = true;
                i = end + 1;
            }
        }

        private static void Follow(in Assembly.ICacheEntry op, int at, Span<uint> symbol, Span<uint> offset, Span<uint> copy, Span<int> since, ref uint symbols, uint zero)
        {
            byte code = op.Opcode;
            bool register = op.Memory == 0, wide = op.Width == 32;
            switch (op.Index)
            {
                case Op.ASM_PUSH: offset[4] -= (uint)op.Width / 8; return;
                case Op.ASM_CALL: offset[4] -= 4; return;
                case Op.ASM_POP: offset[4] += (uint)op.Width / 8; break;
                case Op.ASM_LEAVE when wide: symbol[4] = symbol[5]; offset[4] = offset[5] + 4; copy[4] = ++symbols; since[4] = Math.Min(at, since[5]); break;
                case Op.ASM_LEAVE: symbol[4] = copy[4] = ++symbols; since[4] = int.MaxValue; break;
                case Op.ASM_MOV when wide && register && op.HasModRM != 0 && code is 0x89 or 0x8B:
                {
                    int to = code == 0x8B ? op.Reg : op.Rm, from = code == 0x8B ? op.Rm : op.Reg;
                    symbol[to] = symbol[from]; offset[to] = offset[from]; since[to] = Math.Min(at, since[from]); copy[to] = ++symbols;
                    return;
                }
                case Op.ASM_MOV when wide && register && (op.HasModRM == 0 && code is >= 0xB8 and <= 0xBF || code == 0xC7):
                {
                    int to = code == 0xC7 ? op.Rm : code & 7;
                    symbol[to] = zero; offset[to] = op.Immediate; since[to] = at; copy[to] = ++symbols;
                    return;
                }
                case Op.ASM_LEA when wide && op.AddressSize == 32 && (op.HasSIB == 0 || op.SIBIndex == 4):
                {
                    int from = op.HasSIB != 0 ? op.SIBBase : op.Rm;
                    if (op.Mod == 0 && from == 5) { symbol[op.Reg] = zero; offset[op.Reg] = unchecked((uint)op.Displacement); since[op.Reg] = at; }
                    else { uint s = symbol[from], o = offset[from]; symbol[op.Reg] = s; offset[op.Reg] = unchecked(o + (uint)op.Displacement); if (from != op.Reg) since[op.Reg] = Math.Min(at, since[from]); else return; }
                    copy[op.Reg] = ++symbols;
                    return;
                }
                case Op.ASM_ADD or Op.ASM_SUB when wide && register && (op.HasModRM != 0 ? code is 0x81 or 0x83 : code is 0x05 or 0x2D):
                {
                    int to = op.HasModRM != 0 ? op.Rm : 0;
                    uint value = op.ImmediateSize == 1 ? unchecked((uint)(sbyte)op.Immediate) : op.Immediate;
                    offset[to] = unchecked(op.Index == Op.ASM_ADD ? offset[to] + value : offset[to] - value);
                    return;
                }
                case Op.ASM_INC or Op.ASM_DEC when wide && register:
                {
                    int to = op.HasModRM != 0 ? op.Rm : code & 7;
                    offset[to] = unchecked(op.Index == Op.ASM_INC ? offset[to] + 1 : offset[to] - 1);
                    return;
                }
            }
            for (uint written = X64Emitter.GroupWrites(op); written != 0; written &= written - 1)
            {
                int r = System.Numerics.BitOperations.TrailingZeroCount(written) & 7;
                symbol[r] = copy[r] = ++symbols; offset[r] = 0; since[r] = int.MaxValue;
            }
        }

        // What a checked copy of a group's instruction needs of those behind it.
        private static void RecordGroupTail(X64Emitter emitter, int first, int end, int stop)
        {
            for (int i = first + 1; i <= end; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
                uint physical = decoded[i].Physical;
                byte* code = physical >= RAM.FLASH_BASE ? (byte*)state->FlashBacking + (physical - RAM.FLASH_BASE) : (byte*)state->MainRAM + physical;
                emitter.GroupTail.Add((byte)(op.Length | (flagsLiveIn[i] != 0 ? 0x10 : 0) | (i + 1 < stop ? 0x20 : 0) |
                    (i + 1 < stop && ConditionalBranch(op) ? 0x40 : 0)));
                for (int b = 0; b < op.Length; b++) emitter.GroupTail.Add(code[b]);
            }
        }
    }
}
