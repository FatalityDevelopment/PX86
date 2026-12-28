using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        // Memory groups. The compiler finds operands of a section whose
        // addresses differ only by constants (JITx86_x86ia32.PlanMemoryGroups).
        // The first of them, the head, proves that the span of all lies in one
        // page, looks the page up once (write table if any stores) and keeps the
        // host address of its own operand in R13. Every later one is [R13+n].
        // R13 holds nothing else on a fast path: the checked paths load the RAM
        // base before they use it. An instruction of a group that leaves its
        // fast path continues in a checked copy of itself and of the rest of
        // the group, and comes back behind the last member.
        internal struct GroupOperand
        {
            internal int Base, Index, Scale, Displacement, Size, Align, Slot;
            internal bool Write;
        }
        internal struct GroupSlots
        {
            internal byte Role0, Role1; // 0 = own lookup, 1 = head, 2 = member
            internal int Delta0, Delta1; // from the head's operand
            internal int Low, High, Align; // head: span of the group, alignment of its operand
            internal bool Write;
        }
        internal GroupSlots Slots;
        private bool pinned;
        private int pinnedOffset;
        // Of the current instruction: what a checked copy runs after it.
        internal int GroupTailOffset, GroupTailCount;
        internal readonly List<byte> GroupTail = new(1024);
        private int groupFirst = -1;

        private int GroupRole(int slot) => slot == 0 ? Slots.Role0 : Slots.Role1;

        // Member: the operand is at [R13+n], nothing to translate.
        private bool GroupMember(int slot)
        {
            if (GroupRole(slot) != 2) return false;
            pinned = true;
            pinnedOffset = slot == 0 ? Slots.Delta0 : Slots.Delta1;
            return true;
        }

        // R9D = linear operand of the head. Only R13 and R15 are used.
        private void GroupHeadLookup(bool write)
        {
            if (FlagsLiveIn && !flagsInR11) { SaveFlags(!keepR10); flagsInR11 = true; }
            if (fastLookups.Count == firstLookup) fastLive = flagsInR11;
            int misalign = -1;
            if (Slots.Align > 1) { Emit(0x41, 0xF6, 0xC1, (byte)(Slots.Align - 1)); misalign = Jcc(5); } // TEST R9B,mask
            LeaR9(15, Slots.Low);
            LeaR9(13, Slots.High - 1);
            RR(0x31, 15, 13); ShiftI(13, 5, 12); int cross = Jcc(5); // first and last byte in one page
            ShiftI(15, 5, 12);
            Emit(0x4F, 0x8B, 0xAC, 0xFC); U32((uint)(Slots.Write ? CPU.FastWriteOffset : CPU.FastReadOffset)); // MOV R13,[R12+R15*8+table]
            RR(0x85, 13, 13, 64); int miss = Jcc(4);
            RR(0x01, 9, 13, 64);
            pinned = true; pinnedOffset = 0;
            if (misalign >= 0) fastLookups.Add((-1, misalign, false, false));
            fastLookups.Add((miss, cross, Slots.Write, write));
        }
        private void LeaR9(int destination, int offset)
        {
            if (offset == 0) { Mov(destination, 9); return; }
            byte modrm = (byte)(((destination & 7) << 3) | 1);
            if (offset is >= -128 and <= 127) Emit(0x45, 0x8D, (byte)(0x40 | modrm), unchecked((byte)offset));
            else { Emit(0x45, 0x8D, (byte)(0x80 | modrm)); U32(unchecked((uint)offset)); }
        }
        // ModR/M of [R13+n]; the prefixes carry REX.B.
        private void PinnedOperand(int reg)
        {
            byte modrm = (byte)(((reg & 7) << 3) | 5);
            if (pinnedOffset is >= -128 and <= 127) Emit((byte)(0x40 | modrm), unchecked((byte)pinnedOffset));
            else { Emit((byte)(0x80 | modrm)); U32(unchecked((uint)pinnedOffset)); }
        }

        internal void BeginGroup() => groupFirst = coldFast.Count;
        internal void EndGroup()
        {
            var operands = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(coldFast);
            for (int i = groupFirst; i < operands.Length; i++)
                operands[i] = operands[i] with { Resume = Position, Resave = flagsInR11 };
            groupFirst = -1;
            r11SyncedAt = -1;
        }

        private static bool GroupMemory(in Assembly.ICacheEntry op, int size, bool write, int align, out GroupOperand operand)
        {
            operand = default;
            if (op.AddressSize != 32 || CPU.SegmentIndex(op) >= 4) return false;
            operand.Base = operand.Index = -1;
            operand.Displacement = op.Displacement;
            operand.Size = size; operand.Write = write; operand.Align = align;
            if (op.HasModRM == 0) return true;
            int @base = op.HasSIB != 0 ? op.SIBBase : op.Rm;
            if (op.Mod != 0 || @base != 5) operand.Base = @base;
            if (op.HasSIB != 0 && op.SIBIndex != 4) { operand.Index = op.SIBIndex; operand.Scale = op.SIBScale; }
            return true;
        }

        // An instruction that may lie inside a group: its fast path leaves R13
        // alone and has no other way out of line than its lookups. Returns the
        // number of operands that can be shared, or -1.
        internal int GroupOperands(in Assembly.ICacheEntry op, Span<GroupOperand> operands)
        {
            int kind = EmitterKinds[op.Index], count = 0;
            if (op.Lock != 0 || op.Repeat != 0) return -1;
            if ((kind & KindFloatingPoint) != 0)
            {
                ref readonly Assembly.AssemblyForm form = ref Assembly.Instructions[op.Index].Syntaxes[op.Encoding];
                if (op.Index is Op.ASM_FXSAVE or Op.ASM_FXRSTOR or Op.ASM_MASKMOVQ) return -1;
                if (op.Memory == 0) return 0;
                if (!FastFloatingPoint(op, form, out _)) return -1;
                if (op.Index is Op.ASM_PREFETCHNTA or Op.ASM_PREFETCHT0 or Op.ASM_PREFETCHT1 or Op.ASM_PREFETCHT2) return 0;
                if (GroupMemory(op, form.MemoryBytes, op.WritesMemory != 0, form.Alignment >= form.MemoryBytes ? form.Alignment : 1, out operands[0])) count = 1;
                return count;
            }
            int size = MemoryWidth(op);
            switch (op.Index)
            {
                case Op.ASM_LEA or Op.ASM_NOP or Op.ASM_BSWAP or Op.ASM_JCC:
                    return 0;
                case Op.ASM_PUSH:
                    if (!FastEnabled(size) || op.Memory != 0 && !FastData(op, size)) return -1;
                    if (op.Memory != 0 && GroupMemory(op, size, false, 1, out operands[0])) count = 1;
                    operands[count++] = new() { Base = 4, Index = -1, Displacement = -size, Size = size, Align = 1, Write = true, Slot = 1 };
                    return count;
                case Op.ASM_POP:
                    if (!FastEnabled(size) || op.Memory != 0) return -1;
                    operands[0] = new() { Base = 4, Index = -1, Size = size, Align = 1 };
                    return 1;
                case Op.ASM_CALL:
                    if (!FastEnabled(4) || op.Memory != 0 && !FastData(op, 4)) return -1;
                    if (op.Memory != 0 && GroupMemory(op, 4, false, 1, out operands[0])) count = 1;
                    operands[count++] = new() { Base = 4, Index = -1, Displacement = -4, Size = 4, Align = 1, Write = true, Slot = 1 };
                    return count;
                case Op.ASM_RET:
                    if (!FastEnabled(4)) return -1;
                    operands[0] = new() { Base = 4, Index = -1, Size = 4, Align = 1 };
                    return 1;
                case Op.ASM_JMP:
                    if (op.Memory == 0) return op.HasModRM == 0 || op.OperandSize == 32 ? 0 : -1;
                    if (op.OperandSize != 32 || !FastData(op, 4)) return -1;
                    return GroupMemory(op, 4, false, 1, out operands[0]) ? 1 : 0;
                case Op.ASM_LEAVE:
                {
                    Assembly.ICacheEntry frame = op;
                    frame.Segment = 0x36;
                    if (!cpu!.Stack32 || !FastData(frame, size)) return -1;
                    operands[0] = new() { Base = 5, Index = -1, Size = size, Align = 1 };
                    return 1;
                }
            }
            if ((kind & KindEncoding) == 0) return -1;
            if (op.Memory == 0) return 0;
            if (op.Index is Op.ASM_DIV or Op.ASM_IDIV || !FastData(op, size)) return -1;
            if (op.Index is Op.ASM_XCHG or Op.ASM_XADD or Op.ASM_CMPXCHG) return 0;
            return GroupMemory(op, size, op.WritesMemory != 0, 1, out operands[0]) ? 1 : 0;
        }

        // Guest registers an instruction accepted by GroupOperands may change
        // (one bit each; more than it does is fine), ESP of stack operations
        // not included.
        internal static uint GroupWrites(in Assembly.ICacheEntry op)
        {
            int kind = EmitterKinds[op.Index];
            byte code = op.Opcode;
            bool register = op.Memory == 0;
            if ((kind & KindFloatingPoint) != 0)
            {
                ref readonly Assembly.AssemblyForm form = ref Assembly.Instructions[op.Index].Syntaxes[op.Encoding];
                if (form.NativeKind == 1) return register ? 1u : 0;
                return (form.RegKind == 0 ? 1u << op.Reg : 0) | (register && form.RmKind == 0 ? 1u << op.Rm : 0) | (register ? 1u : 0);
            }
            int bytes = op.Width == 8 ? 3 : 7;
            switch (op.Index)
            {
                case Op.ASM_CMP or Op.ASM_TEST or Op.ASM_SAHF or Op.ASM_CLC or Op.ASM_CMC or Op.ASM_STC or Op.ASM_NOP or
                    Op.ASM_JCC or Op.ASM_JMP or Op.ASM_PUSH or Op.ASM_CALL or Op.ASM_RET:
                    return 0;
                case Op.ASM_LEA or Op.ASM_MOVZX or Op.ASM_MOVSX or Op.ASM_BSF or Op.ASM_BSR or Op.ASM_CMOVCC:
                    return 1u << op.Reg;
                case Op.ASM_POP:
                    return 1u << (op.HasModRM != 0 ? op.Rm : code & 7);
                case Op.ASM_BSWAP:
                    return 1u << (code & 7);
                case Op.ASM_LEAVE:
                    return 1u << 5;
                case Op.ASM_SETCC:
                    return register ? 1u << (op.Rm & 3) : 0;
                case Op.ASM_IMUL:
                    return op.Extended != 0 || code is 0x69 or 0x6B ? 1u << op.Reg : 5;
                case Op.ASM_CBW or Op.ASM_CWD or Op.ASM_LAHF or Op.ASM_MUL or Op.ASM_DIV or Op.ASM_IDIV:
                    return 5;
            }
            if (op.Extended == 0)
            {
                if (op.HasModRM != 0 && (code < 0x40 && (code & 7) < 4 || code is >= 0x88 and <= 0x8B))
                    return (code & 2) != 0 ? 1u << (op.Reg & bytes) : register ? 1u << (op.Rm & bytes) : 0;
                if (op.HasModRM != 0 && Group(op)) return register ? 1u << (op.Rm & bytes) : 0;
                if (op.HasModRM == 0 && (code < 0x40 || code is 0xA0 or 0xA1)) return 1;
                if (op.HasModRM == 0 && code is 0xA2 or 0xA3) return 0;
                if (op.HasModRM == 0 && (code is >= 0x40 and <= 0x4F or >= 0xB0 and <= 0xBF)) return 1u << (code & bytes);
            }
            uint written = 1 | 1u << op.Reg | 1u << (op.Reg & 3) | 1u << (code & 7);
            return register ? written | 1u << op.Rm | 1u << (op.Rm & 3) : written;
        }
    }
}
