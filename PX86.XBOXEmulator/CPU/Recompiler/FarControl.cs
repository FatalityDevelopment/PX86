using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        // The operand is a complete m16:16/m16:32 pointer. Stage both halves
        // before updating a selector, stack, general register or instruction PC.
        private void FarPointer(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Memory == 0) { StateI(176, op.Immediate); StateI(612, op.Selector); return; }
            int size = op.OperandSize / 8;
            EffectiveAddress(op); CheckData(op, pc, size + 2, retired);
            if (size == 2) MemoryOp(0xB7, 10, 32, true); else MemoryOp(0x8B, 10, 32, false);
            StateMem(0x89, 10, 176);
            Emit(0x45, 0x8D, 0x49, (byte)size);
            MemoryOp(0xB7, 10, 32, true); StateMem(0x89, 10, 612);
        }
        private static void Emitx86_FarLoad(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.FarPointer(op, pc, retired);
            int index = op.Index switch { Op.ASM_LES => 0, Op.ASM_LSS => 2, Op.ASM_LDS => 3, Op.ASM_LFS => 4, _ => 5 };
            x.LoadDescriptor(op, pc, retired, index);
        }
        private static void Emitx86_CALLF(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.FarPointer(op, pc, retired);
            int size = op.OperandSize / 8;
            Assembly.ICacheEntry ss = op; ss.Segment = 0x36;
            bool split = x.splitBlock; x.splitBlock = false;
            for (int slot = 0; slot < 2; slot++)
            {
                x.StackAddress((slot + 1) * size);
                if (!x.cpu!.Stack32) x.Emit(0x45, 0x0F, 0xB7, 0xC9);
                x.SegmentAddress(ss, pc, size, retired); x.StateMem(0x89, 9, 336);
                for (int b = 0; b < size; b++)
                {
                    x.StateMem(0x8B, 9, 336); if (b != 0) x.Emit(0x45, 0x8D, 0x49, (byte)b);
                    x.CheckMemory(pc, 1, retired, write: true); x.StateMem(0x89, 9, 208 + (slot * size + b) * 4);
                }
            }
            x.splitBlock = split;
            x.LoadDescriptor(op, pc, retired, 1);
        }
        // Emit the rare split path as a compact native loop. No managed
        // translation, helper call, or per-byte copy of the translation code.
        // Guest flags have already been captured in R11; the byte offset is
        // kept in a dedicated state slot across native TLB refill sections.
        private void ReadStagedBytes(uint pc, int retired, int address, int destination, int bytes, bool allowROM = false)
        {
            StateI(348, 0);
            int loop = Position;
            StateMem(0x8B, 9, address);
            StateMem(0x03, 9, 348);
            RestoreFlags();
            if (allowROM) CheckData(default, pc, 1, retired, linear: true);
            else CheckMemory(pc, 1, retired);
            MemoryOp(0x8A, 10, 8, false);
            StateMem(0x8B, 15, 348);
            Emit(0x47, 0x88, 0x94, 0x3C); U32((uint)destination); // [R12+R15+disp32] = R10B
            GroupI(0, 15, 1); StateMem(0x89, 15, 348);
            GroupI(7, 15, (uint)bytes); Patch(Jcc(2), loop);
            RestoreFlags();
        }

        // Compiler-only emission shared by IRET and RETF. No runtime helper.
        // Stage all words before modifying any architectural register or SP.
        private void ReadReturnFrame(in Assembly.ICacheEntry op, uint pc, int retired, int slots)
        {
            int bytes = op.OperandSize / 8;
            Assembly.ICacheEntry ss = op; ss.Segment = 0x36;
            bool split = splitBlock; splitBlock = false;
            int done = -1;
            if (cpu!.StackFlat32 && cpu.SegmentUsable(ss))
            {
                StackAddress(0);
                SaveFlags();
                Mov(15, 9); GroupI(4, 15, 0xFFF); GroupI(7, 15, (uint)(4096 - bytes * slots));
                int crosses = Jcc(7);
                RestoreFlags();
                CheckMemory(pc, bytes * slots, retired);
                for (int slot = 0; slot < slots; slot++)
                {
                    if (slot != 0) Emit(0x45, 0x8D, 0x49, (byte)bytes);
                    if (bytes == 2) MemoryOp(0xB7, 10, 32, true);
                    else MemoryOp(0x8B, 10, 32, false);
                    StateMem(0x89, 10, 176 + slot * 4);
                }
                done = Jump();
                Patch(crosses, Position); RestoreFlags();
            }
            for (int slot = 0; slot < slots; slot++)
            {
                StateI(176 + slot * 4, 0);
                StackAddress(-slot * bytes);
                if (!cpu.Stack32) Emit(0x45, 0x0F, 0xB7, 0xC9);
                SegmentAddress(ss, pc, bytes, retired); StateMem(0x89, 9, 336);
                SaveFlags();
                ReadStagedBytes(pc, retired, 336, 176 + slot * 4, bytes);
            }
            if (done >= 0) Patch(done, Position);
            splitBlock = split;
        }
        private static void Emitx86_RETF(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.ReadReturnFrame(op, pc, retired, 2);
            x.StateMem(0x8B, 10, 180); x.SaveFlags(); x.GroupI(4, 10, 0xFFFF); x.StateMem(0x89, 10, 612); x.RestoreFlags();
            x.LoadDescriptor(op, pc, retired, 1);
        }
    }
}
