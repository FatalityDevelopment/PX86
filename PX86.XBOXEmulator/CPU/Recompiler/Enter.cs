using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        private void EnterStackAddress(int displacement, bool frame)
        {
            if (frame) Emit(0x44, 0x8D, 0x8D); // R9D = EBP+disp32
            else Emit(0x45, 0x8D, 0x88); // R9D = ESP+disp32
            U32(unchecked((uint)displacement));
            if (!cpu!.Stack32) Emit(0x45, 0x0F, 0xB7, 0xC9);
        }
        private void EnterFrameTemp(int size)
        {
            Mov(10, 8);
            if (!cpu!.Stack32) Emit(0x66);
            Emit(0x45, 0x8D, 0x50, unchecked((byte)-size)); // R10D/R10W = ESP/SP-size
        }
        private static void Emitx86_ENTER(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int width = op.OperandSize, size = width / 8, nesting = (int)(op.Immediate >> 16) & 31;
            int slots = nesting + 1, allocation = (int)(op.Immediate & 0xFFFF);
            Assembly.ICacheEntry ss = op; ss.Segment = 0x36;
            // All stack accesses use SS.B. Stage every written byte before
            // committing: a page fault must not partially build a stack frame.
            // A nested frame may alias earlier pushes, including through paging.
            bool split = x.splitBlock; x.splitBlock = false;
            for (int slot = 0; slot < slots; slot++)
            {
                int baseByte = slot * size;
                if (slot == 0) { x.Mov(10, 5); x.StateMem(0x89, 10, 10152 + baseByte); }
                else if (slot == nesting) { x.EnterFrameTemp(size); x.StateMem(0x89, 10, 10152 + baseByte); }
                else
                {
                    x.EnterStackAddress(-slot * size, true); x.SegmentAddress(ss, pc, size, retired); x.StateMem(0x89, 9, 336);
                    for (int b = 0; b < size; b++)
                    {
                        x.StateMem(0x8B, 9, 336); if (b != 0) x.Emit(0x45, 0x8D, 0x49, (byte)b);
                        x.CheckMemory(pc, 1, retired); x.MemoryOp(0x8A, 10, 8, false);
                        x.SaveFlags(); x.MovI(15, (uint)(baseByte - 1));
                        int loop = x.Position;
                        // CMP R9D,[R12+R15*4+WidePhysical]
                        x.Emit(0x47, 0x3B, 0x8C, 0xBC); x.U32(10664); int alias = x.Jcc(4);
                        x.GroupI(5, 15, 1); int more = x.Jcc(3); x.Patch(more, loop); int done = x.Jump();
                        x.Patch(alias, x.Position);
                        // MOV R10B,[R12+R15+WideSplit] (most recent staged byte)
                        x.Emit(0x47, 0x8A, 0x94, 0x3C); x.U32(10152);
                        x.Patch(done, x.Position); x.RestoreFlags(); x.StateMem(0x88, 10, 10152 + baseByte + b);
                    }
                }
                x.EnterStackAddress(-(slot + 1) * size, false); x.SegmentAddress(ss, pc, size, retired); x.StateMem(0x89, 9, 336);
                for (int b = 0; b < size; b++)
                {
                    x.StateMem(0x8B, 9, 336); if (b != 0) x.Emit(0x45, 0x8D, 0x49, (byte)b);
                    x.CheckMemory(pc, 1, retired, write: true); x.StateMem(0x89, 9, 10664 + (baseByte + b) * 4);
                }
            }
            int consumed = slots * size + allocation;
            // ENTER also verifies that the final stack pointer is writable.
            x.EnterStackAddress(-consumed, false); x.SegmentAddress(ss, pc, 1, retired); x.CheckMemory(pc, 1, retired, write: true);
            x.SaveFlags(); x.StateMem(0x8B, 13, 48, true);
            for (int b = 0; b < slots * size; b++)
            {
                x.StateMem(0x8B, 9, 10664 + b * 4); x.StateMem(0x8A, 10, 10152 + b); x.MemoryOp(0x88, 10, 8, false);
            }
            x.EnterFrameTemp(size); x.Mov(5, 10, width); x.AdvanceSystemStack(-consumed);
            x.StateI(68, (uint)(slots * size)); x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.SplitWrite);
            x.splitBlock = split;
        }
    }
}
