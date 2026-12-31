using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    // Compiler metadata only: which guest arithmetic flags an instruction
    // reads and which it always overwrites. Anything not listed is treated
    // as reading every flag. A flag that is overwritten before any read is
    // dead, so a fast memory lookup ahead of it need not preserve it.
    internal static unsafe partial class JITx86_x86ia32
    {
        internal const uint AllFlags = CPU.ArithmeticFlags;
        private const uint CarryFlag = 1, ZeroFlag = 0x40, OverflowFlag = 0x800;

        internal static void FlagEffect(in Assembly.ICacheEntry op, out uint read, out uint write)
        {
            read = 0; write = 0;
            switch (op.Index)
            {
                case Op.ASM_ADD: case Op.ASM_OR: case Op.ASM_AND: case Op.ASM_SUB: case Op.ASM_XOR:
                case Op.ASM_CMP: case Op.ASM_TEST: case Op.ASM_NEG: case Op.ASM_CMPXCHG: case Op.ASM_XADD:
                    write = AllFlags; return;
                case Op.ASM_MUL: case Op.ASM_IMUL: // SF/ZF/AF/PF undefined
                    write = AllFlags; return;
                case Op.ASM_ADC: case Op.ASM_SBB:
                    read = CarryFlag; write = AllFlags; return;
                case Op.ASM_INC: case Op.ASM_DEC:
                    write = AllFlags & ~CarryFlag; return;
                case Op.ASM_MOV: case Op.ASM_MOVZX: case Op.ASM_MOVSX: case Op.ASM_LEA: case Op.ASM_PUSH:
                case Op.ASM_POP: case Op.ASM_NOP: case Op.ASM_NOT: case Op.ASM_BSWAP: case Op.ASM_CBW:
                case Op.ASM_CWD: case Op.ASM_XCHG: case Op.ASM_LEAVE: case Op.ASM_CLD: case Op.ASM_STD:
                    return;
                case Op.ASM_MOVS: case Op.ASM_STOS: case Op.ASM_LODS:
                    if (op.Repeat == 0) return;
                    break;
                case Op.ASM_CMPS: case Op.ASM_SCAS:
                    if (op.Repeat == 0) { write = AllFlags; return; }
                    break;
                case Op.ASM_JCC: case Op.ASM_SETCC: case Op.ASM_CMOVCC:
                    read = ConditionFlags(op.Opcode & 15); return;
                case Op.ASM_LOOP:
                    read = op.Opcode is 0xE0 or 0xE1 ? ZeroFlag : 0; return; // LOOPNE/LOOPE read ZF
                case Op.ASM_CLC: case Op.ASM_STC:
                    write = CarryFlag; return;
                case Op.ASM_CMC:
                    read = CarryFlag; write = CarryFlag; return;
                case Op.ASM_SAHF:
                    write = AllFlags & ~OverflowFlag; return;
                case Op.ASM_BT: case Op.ASM_BTS: case Op.ASM_BTR: case Op.ASM_BTC:
                    write = CarryFlag; return;
                case Op.ASM_BSF: case Op.ASM_BSR:
                    write = ZeroFlag; return;
                case Op.ASM_FCOMI: case Op.ASM_FCOMIP: case Op.ASM_FUCOMI: case Op.ASM_FUCOMIP:
                case Op.ASM_COMISS: case Op.ASM_UCOMISS:
                    write = AllFlags; return; // ZF/PF/CF set, OF/SF/AF cleared
                case Op.ASM_FCMOVB: case Op.ASM_FCMOVE: case Op.ASM_FCMOVBE: case Op.ASM_FCMOVU:
                case Op.ASM_FCMOVNB: case Op.ASM_FCMOVNE: case Op.ASM_FCMOVNBE: case Op.ASM_FCMOVNU:
                    read = AllFlags; return;
                case Op.ASM_FXSAVE: case Op.ASM_FXRSTOR:
                    break;
                case Op.ASM_SHL: case Op.ASM_SHR: case Op.ASM_SAR:
                case Op.ASM_ROL: case Op.ASM_ROR:
                {
                    // Count 1 or a masked immediate. A CL count may be zero
                    // (no flag change) and is treated as an unknown reader.
                    int count = op.Opcode is 0xD0 or 0xD1 ? 1 : op.Opcode is 0xC0 or 0xC1 ? (int)(op.Immediate & 31) : -1;
                    if (count < 0) break;
                    if (count == 0) return;
                    write = op.Index is Op.ASM_ROL or Op.ASM_ROR ? CarryFlag | (count == 1 ? OverflowFlag : 0) : AllFlags;
                    return;
                }
            }
            // Other x87/MMX/SSE operations never touch EFLAGS; their emitter
            // preserves host flags around its own permission checks.
            if (op.Index is not (Op.ASM_FXSAVE or Op.ASM_FXRSTOR) && X64Emitter.FloatingPointOperation(op.Index)) return;
            read = AllFlags;
        }

        // Counts in CL may be zero, so FlagEffect cannot call these writers.
        internal static bool WritesFlags(in Assembly.ICacheEntry op)
        {
            if (op.Index is Op.ASM_SHL or Op.ASM_SHR or Op.ASM_SAR or Op.ASM_ROL or Op.ASM_ROR or Op.ASM_RCL or Op.ASM_RCR or Op.ASM_SHLD or Op.ASM_SHRD)
                return op.ImmediateSize == 0 || (op.Immediate & 31) != 0;
            FlagEffect(op, out _, out uint write);
            return write != 0;
        }

        private static uint ConditionFlags(int condition) => (condition >> 1) switch
        {
            0 => OverflowFlag, 1 => CarryFlag, 2 => ZeroFlag, 3 => CarryFlag | ZeroFlag,
            4 => 0x80, 5 => 0x04, 6 => 0x80 | OverflowFlag, _ => ZeroFlag | 0x80 | OverflowFlag,
        };

        // Backward dataflow over the whole compiled graph. A section's live
        // flags at its end are the union of its in-graph successors' live-in
        // flags; any edge leaving the graph (dispatcher, link, return,
        // indirect target, interrupt) counts as reading every flag.
        private static readonly uint[] flagsLiveIn = new uint[DefaultLinearScanLimit];
        private static readonly int[] sectionEnd = new int[DefaultLinearScanLimit];

        private static uint LiveAt(uint pc)
        {
            int index = IndexOf(pc);
            return index >= 0 && sectionStarts[index] ? flagsLiveIn[index] : AllFlags;
        }

        private static uint SectionLiveOut(int last)
        {
            ref readonly Assembly.ICacheEntry op = ref decoded[last].Instruction;
            uint next = cpu.NextPC(instructionPC[last], op.Length);
            if (!X64Emitter.Terminal(op)) return LiveAt(next);
            if (ConditionalBranch(op)) return LiveAt(cpu.BranchPC(instructionPC[last], op)) | LiveAt(next);
            if (DirectBranch(op) || DirectCall(op)) return LiveAt(cpu.BranchPC(instructionPC[last], op));
            if (HasContinuation(op)) return LiveAt(next) | (op.Repeat != 0 ? LiveAt(instructionPC[last]) : 0);
            return AllFlags;
        }

        private static void ComputeGraphLiveness(bool tail)
        {
            Array.Clear(flagsLiveIn, 0, retainedCount);
            for (int start = 0; start < retainedCount;)
            {
                int stop = start + 1;
                while (stop < retainedCount && !sectionStarts[stop]) stop++;
                sectionEnd[start] = stop;
                start = stop;
            }
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int start = 0; start < retainedCount; start = sectionEnd[start])
                {
                    int stop = sectionEnd[start];
                    uint live = tail ? AllFlags : SectionLiveOut(stop - 1);
                    for (int i = stop - 1; i >= start; i--)
                    {
                        ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
                        // A conditional branch inside a section also leaves it.
                        if (i != stop - 1 && ConditionalBranch(op))
                            live |= tail ? AllFlags : LiveAt(cpu.BranchPC(instructionPC[i], op));
                        FlagEffect(op, out uint read, out uint write);
                        live = read | (live & ~write);
                        if (i == start && flagsLiveIn[i] != live) changed = true;
                        flagsLiveIn[i] = live;
                    }
                }
            }
        }
    }
}
