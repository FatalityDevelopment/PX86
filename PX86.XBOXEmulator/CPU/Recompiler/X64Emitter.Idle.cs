using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        // X86 compiler: idle loops of this block, by back edge PC
        // (JITx86_x86ia32.FindIdleLoops).
        internal Dictionary<uint, JITx86_x86ia32.IdleLoop>? IdleLoops;

        // Back edge of an idle loop, after its charge (flags = remaining
        // quota). Evaluate one whole iteration from the head natively: the
        // same loads (fast-mapped RAM only), register moves and branch
        // conditions, with no interrupt pending and no trap when the loop
        // enables interrupts. Its register results are the ones the real
        // iteration computes again. If that iteration would come back here,
        // every iteration up to the end of the slice is identical: charge
        // floor((quota - 1) / count) of them at once and leave IF as one
        // iteration does. The rest of the slice then runs normally and ends
        // exactly where and as it would have. Otherwise loop normally.
        private bool IdleSkip(uint next)
        {
            if (IdleLoops == null || !IdleLoops.TryGetValue(currentPC, out JITx86_x86ia32.IdleLoop? loop) ||
                loop.Head != next || loop.Count is < 2 or > 64 || !FastEnabled(4))
                return false;
            foreach (Assembly.ICacheEntry op in loop.Ops)
                if (op.Memory != 0 && !FastData(op, MemoryWidth(op))) return false;
            coldBudget.Add((Jcc(0xE), next)); // JLE: quota spent this iteration
            var normal = new List<int>();
            if (loop.EnablesInterrupts)
            {
                TestState(12724, uint.MaxValue); normal.Add(Jcc(5)); // interrupt pending
                TestState(12772, uint.MaxValue); normal.Add(Jcc(5)); // trace pending
                TestState(408, 0x100); normal.Add(Jcc(5));           // TF
            }
            int savedBase = memBase;
            for (int i = 0; i < loop.Ops.Length; i++)
            {
                Assembly.ICacheEntry op = loop.Ops[i];
                switch (op.Index)
                {
                    case Op.ASM_JCC:
                        // Leave the probe by the edge that leaves the loop. The
                        // back edge stays when taken.
                        normal.Add(Jcc(i == loop.Ops.Length - 1 || loop.StayTaken[i] ? (op.Opcode & 15) ^ 1 : op.Opcode & 15));
                        continue;
                    case Op.ASM_JMP or Op.ASM_STI or Op.ASM_CLI or Op.ASM_NOP:
                        continue;
                }
                bool movzx = op.Index == Op.ASM_MOVZX;
                int width = movzx ? 32 : op.Width;
                bool extended = op.Extended != 0;
                if (op.HasModRM == 0)
                {
                    if (op.Opcode is >= 0xB0 and <= 0xBF) MovI(Map(op.Opcode < 0xB8 ? op.Opcode & 3 : op.Opcode & 7, width), op.Immediate, width);
                    else { Prefix(width); Emit(op.Opcode); Imm(op.Immediate, op.ImmediateSize); } // CMP/TEST AL/AX/EAX,imm
                    continue;
                }
                bool grouped = Group(op);
                int reg = grouped ? op.Reg : Map(op.Reg, width);
                if (op.Memory == 0)
                {
                    int rmWidth = movzx ? MemoryWidth(op) * 8 : width;
                    if (movzx && rmWidth == 8 && op.Rm >= 4) return Abandon(normal, savedBase);
                    RR(op.Opcode, reg, Map(op.Rm, rmWidth), width, extended);
                    Imm(op.Immediate, op.ImmediateSize);
                    continue;
                }
                int size = MemoryWidth(op);
                EffectiveAddress(op, 9);
                if (size > 1) { Emit(0x41, 0xF6, 0xC1, (byte)(size - 1)); normal.Add(Jcc(5)); } // TEST R9B,size-1
                Mov(15, 9); ShiftI(15, 5, 12);
                Emit(0x4F, 0x8B, 0xBC, 0xFC); U32((uint)CPU.FastReadOffset); // MOV R15,[R12+R15*8+read]
                RR(0x85, 15, 15, 64); normal.Add(Jcc(4));
                memBase = 15;
                MemoryOp(op.Opcode, reg, width, extended, highByte: width == 8 && !grouped && !movzx && op.Reg >= 4);
                Imm(op.Immediate, op.ImmediateSize);
            }
            memBase = savedBase;
            int count = loop.Count;
            Emit(0x45, 0x8D, 0x7E, 0xFF); // LEA R15D,[R14-1]
            Mov(10, 15);
            Emit(0x41, 0xB9); U32((uint)((1UL << 32) / (ulong)count + 1)); // MOV R9D,2^32/count+1
            Emit(0x4D, 0x0F, 0xAF, 0xD1); // IMUL R10,R9
            Emit(0x49, 0xC1, 0xEA, 0x20); // SHR R10,32: at most one above floor((quota-1)/count)
            Emit(0x45, 0x69, 0xCA); U32((uint)count); // IMUL R9D,R10D,count
            RR(0x39, 15, 9); int exact = Jcc(6); // CMP R9D,R15D / JBE
            GroupI(5, 9, (uint)count);
            Patch(exact, Position);
            Emit(0x4D, 0x01, 0x4C, 0x24, 96); // ADD [R12+96],R9 (retired)
            RR(0x29, 9, 14); // SUB R14D,R9D
            if (loop.InterruptFlag == 1) StateGroupI(1, 408, 0x200);
            else if (loop.InterruptFlag == 0) StateGroupI(4, 408, ~0x200u);
            foreach (int branch in normal) Patch(branch, Position);
            r11SyncedAt = -1;
            return true;
        }

        // An operand the probe cannot encode: nothing was emitted that the
        // normal loop does not do again, so leave every probe exit at the
        // normal loop.
        private bool Abandon(List<int> normal, int savedBase)
        {
            memBase = savedBase;
            foreach (int branch in normal) Patch(branch, Position);
            r11SyncedAt = -1;
            return true;
        }
    }
}
