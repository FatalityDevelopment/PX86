using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        // Fast translated memory operands. With a flat segment and paging on,
        // the operand's linear address in R9 indexes the per-page host-bias
        // table; a hit addresses guest memory as [R15+R9] with no further
        // physical classification or code-page probe. A miss, a page boundary
        // or alignment exception, MMIO, flash writes, compiled-code and
        // watched pages run the instruction's complete checked sequence out of
        // line, after the hot sections, and rejoin the hot path.
        private int memBase = 13;
        private bool emittingSlow;
        // Set by the compiler per instruction: guest arithmetic flags are read
        // before being overwritten (or reach the section end). When clear, the
        // lookup may clobber host flags without saving them.
        internal bool FlagsLiveIn = true;
        // Guest flags are held only in R11 (host RFLAGS stale) since a fast
        // lookup packed them. Flag-transparent instructions keep running in
        // this state; anything that reads, partially writes or does not know
        // this state gets them back in host RFLAGS first.
        private bool flagsInR11;
        private void FlagsToHost() { if (flagsInR11) { RestoreFlags(); flagsInR11 = false; } }
        // Code position right after a save or restore: host RFLAGS and R11
        // hold the same guest flags there. Address arithmetic (LEA/MOV) keeps
        // it; any other code or a label (a jump target) ends it.
        private int r11SyncedAt = -1;
        private void PackFlags() { if (!flagsInR11) SaveFlags(); }
        private static bool FlagTransparent(int index) =>
            Emitters[index] == (NativeEmitter)Emitx86_Encoding || Emitters[index] == (NativeEmitter)Emitx86_PUSH ||
            Emitters[index] == (NativeEmitter)Emitx86_POP || Emitters[index] == (NativeEmitter)Emitx86_LEA ||
            Emitters[index] == (NativeEmitter)Emitx86_NOP || Emitters[index] == (NativeEmitter)Emitx86_BSWAP ||
            Emitters[index] == (NativeEmitter)Emitx86_CALL || Emitters[index] == (NativeEmitter)Emitx86_RET ||
            Emitters[index] == (NativeEmitter)Emitx86_JMP || Emitters[index] == (NativeEmitter)Emitx86_LEAVE ||
            (FloatingPointOperation(index) && index is not (Op.ASM_FXSAVE or Op.ASM_FXRSTOR));

        // Instruction boundary bookkeeping for the R11 state.
        private void FlagsBefore(in Assembly.ICacheEntry op)
        {
            if (!flagsInR11) return;
            JITx86_x86ia32.FlagEffect(op, out uint read, out uint write);
            if (read != 0 || write != 0 && write != JITx86_x86ia32.AllFlags || !FlagTransparent(op.Index)) FlagsToHost();
        }
        // After a fast lookup: an operation that reads or partially writes
        // flags needs them in host RFLAGS (R11 stays valid as well).
        private void HostFlagsFor(in Assembly.ICacheEntry op)
        {
            if (!flagsInR11) return;
            JITx86_x86ia32.FlagEffect(op, out uint read, out uint write);
            if (read != 0 || write != 0 && write != JITx86_x86ia32.AllFlags) RestoreFlags();
        }
        private void FlagsAfter(in Assembly.ICacheEntry op)
        {
            if (!flagsInR11) return;
            JITx86_x86ia32.FlagEffect(op, out _, out uint write);
            if (write != 0) flagsInR11 = false; // the native operation rewrote host RFLAGS
        }

        private readonly record struct EmitterContext(bool HasSuccessor, bool InlineFallthrough,
            int FPChecked, bool FPActivation, bool FlagsLive);
        private EmitterContext CaptureContext() =>
            new(HasSectionSuccessor, InlineConditionalFallthrough, fpChecked, fpActivationEmitted, FlagsLiveIn);
        private void RestoreContext(in EmitterContext context)
        {
            HasSectionSuccessor = context.HasSuccessor; InlineConditionalFallthrough = context.InlineFallthrough;
            fpChecked = context.FPChecked; fpActivationEmitted = context.FPActivation; FlagsLiveIn = context.FlagsLive;
        }

        // One instruction may translate several operands (all before any
        // store); every miss shares that instruction's out-of-line copy.
        private readonly record struct FastOperand((int Miss, int Misalign, bool Write)[] Lookups, int Resume, bool Live, bool Resave,
            Assembly.ICacheEntry Op, uint PC, int Retired, EmitterContext Context);
        private readonly List<FastOperand> coldFast = new();
        private readonly List<(int Miss, int Misalign, bool Write)> fastLookups = new();
        private bool fastLive;

        private bool FastEnabled(int width) =>
            !emittingSlow && !tailBlock && !splitBlock && cpu!.Paging && width is 1 or 2 or 4 or 8 or 16;

        // Data operand through a segment register: only a usable flat segment
        // (base 0, 4 GiB limit) is translated without its limit check.
        private bool FastData(in Assembly.ICacheEntry op, int width)
        {
            if (!FastEnabled(width)) return false;
            if (!cpu!.FirmwareMode) return true;
            int segment = CPU.SegmentIndex(op);
            if (segment >= 4 || !cpu.SegmentUsable(op) || cpu.SegmentLimit(op) != uint.MaxValue || cpu.SegmentBase(op) != 0)
                return false;
            SegmentDependencies |= 1 << segment;
            return true;
        }

        // String operands: the destination is always ES, the MOVS source the
        // instruction's data segment. Both must be flat for host REP MOVS/STOS.
        internal bool FastString(in Assembly.ICacheEntry op, int width)
        {
            Assembly.ICacheEntry destination = op;
            destination.Segment = 0x26;
            return FastData(destination, width) && (op.Index != Assembly.OpIndexes.ASM_MOVS || FastData(op, width));
        }

        // R9D = linear operand. On return the operand is [R15+R9]. A
        // misaligned operand (alignMask) or one crossing its page (checked in
        // crossScratch when given, else by natural alignment) takes the slow path.
        // Absolute operand (no base or index register, flat 32-bit addressing).
        private static bool ConstantAddress(in Assembly.ICacheEntry op, out uint address)
        {
            address = unchecked((uint)op.Displacement);
            return op.Memory != 0 && op.AddressSize == 32 &&
                (op.HasModRM == 0 || op.HasSIB == 0 && op.Mod == 0 && op.Rm == 5);
        }

        private void FastLookup(int width, bool write, int alignMask = -1, int crossScratch = -1, uint? constant = null)
        {
            if (FlagsLiveIn && !flagsInR11) { SaveFlags(); flagsInR11 = true; }
            if (fastLookups.Count == 0) fastLive = flagsInR11;
            if (constant is uint address && (address & 0xFFF) <= 4096u - (uint)width &&
                (alignMask <= 0 || (address & (uint)alignMask) == 0))
            {
                // Page and alignment are known: R9D already holds the address.
                Emit(0x4D, 0x8B, 0xBC, 0x24); U32((uint)((write ? CPU.FastWriteOffset : CPU.FastReadOffset) + (address >> 12) * 8)); // MOV R15,[R12+entry]
                RR(0x85, 15, 15, 64);
                memBase = 15;
                fastLookups.Add((Jcc(4), -1, write));
                return;
            }
            Mov(15, 9); ShiftI(15, 5, 12);
            Emit(0x4F, 0x8B, 0xBC, 0xFC); U32((uint)(write ? CPU.FastWriteOffset : CPU.FastReadOffset)); // MOV R15,[R12+R15*8+table]
            RR(0x85, 15, 15, 64); int miss = Jcc(4);
            int misalign = -1;
            if (alignMask > 0) { Emit(0x41, 0xF6, 0xC1, (byte)alignMask); misalign = Jcc(5); } // TEST R9B,mask
            else if (crossScratch >= 0 && width > 1)
            {
                Mov(crossScratch, 9); GroupI(4, crossScratch, 0xFFF);
                GroupI(7, crossScratch, (uint)(4096 - width)); misalign = Jcc(7); // JA: crosses the page
            }
            else if (width > 1) { Emit(0x41, 0xF6, 0xC1, (byte)(width - 1)); misalign = Jcc(5); } // TEST R9B,width-1
            memBase = 15;
            fastLookups.Add((miss, misalign, write));
        }

        // Ends the fast operand: the hot path continues here, and the full
        // original instruction is emitted out of line for every other case.
        private void FastJoin(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            r11SyncedAt = -1; // the out-of-line copy resumes here
            memBase = 13;
            // After the operation the hot path keeps flags in R11 unless the
            // operation itself rewrote them.
            JITx86_x86ia32.FlagEffect(op, out _, out uint written);
            coldFast.Add(new(fastLookups.ToArray(), Position, fastLive, fastLive && written == 0, op, pc, retired, CaptureContext()));
            fastLookups.Clear();
        }

        // REP MOVS/STOS section entry (ECX != 0, flat 32-bit, forward): of
        // the n = min(ECX, quota, elements left in the source and destination
        // pages) elements this slice would still move, move n-1 with one host
        // REP MOVS/STOS when both pages are fast-mapped RAM (a fast write
        // entry excludes code, watched and GPU pages). Each of them would
        // charge one clock and retire nothing without reaching the quota; the
        // last one runs the per-element sequence, which ends the instruction
        // or the slice exactly as before. Guest flags are untouched.
        internal void RepeatBulk(bool movs, int size)
        {
            SaveFlags();
            var skip = new List<int>();
            RR(0x85, 14, 14); skip.Add(Jcc(0xE)); // no quota left
            TestState(408, 0x400); int backward = Jcc(5);
            RepeatBulkDirection(movs, size, false, skip);
            int done = Jump();
            Patch(backward, Position);
            RepeatBulkDirection(movs, size, true, skip);
            Patch(done, Position);
            foreach (int branch in skip) Patch(branch, Position);
            RestoreFlags();
        }
        private void RepeatBulkDirection(bool movs, int size, bool backward, List<int> skip)
        {
            Mov(10, 14); RR(0x3B, 10, 1); RR(0x47, 10, 1, 32, true); // R10D = min(quota, ECX)
            int shift = size == 4 ? 2 : size == 2 ? 1 : 0;
            foreach (int index in movs ? new[] { 7, 6 } : new[] { 7 })
            {
                // Whole elements left in this page in the copy direction.
                Mov(15, index); GroupI(4, 15, 0xFFF);
                if (backward)
                {
                    if (size > 1) { GroupI(7, 15, (uint)(4096 - size)); skip.Add(Jcc(7)); } // element crosses the page
                    Mov(9, 15); if (shift != 0) ShiftI(9, 5, (byte)shift); GroupI(0, 9, 1);
                }
                else { MovI(9, 4096); RR(0x29, 15, 9); if (shift != 0) ShiftI(9, 5, (byte)shift); }
                RR(0x3B, 10, 9); RR(0x47, 10, 9, 32, true);
            }
            GroupI(5, 10, 1); skip.Add(Jcc(0xE)); // n - 1 elements, at least one
            Mov(15, 7); ShiftI(15, 5, 12);
            Emit(0x4F, 0x8B, 0xBC, 0xFC); U32((uint)CPU.FastWriteOffset); // MOV R15,[R12+R15*8+write]
            RR(0x85, 15, 15, 64); skip.Add(Jcc(4));
            if (movs)
            {
                Mov(9, 6); ShiftI(9, 5, 12);
                Emit(0x4F, 0x8B, 0x8C, 0xCC); U32((uint)CPU.FastReadOffset); // MOV R9,[R12+R9*8+read]
                RR(0x85, 9, 9, 64); skip.Add(Jcc(4));
                RR(0x01, 6, 9, 64); // R9 = host source
            }
            RR(0x01, 7, 15, 64); // R15 = host destination
            Mov(13, 10);
            RR(0x87, 7, 15, 64); if (movs) RR(0x87, 6, 9, 64); RR(0x87, 1, 10, 64);
            if (backward) Emit(0xFD); // STD
            if (size == 2) Emit(0x66);
            Emit(0xF3, (byte)((movs ? 0xA4 : 0xAA) + (size == 1 ? 0 : 1))); // REP MOVS/STOS (STOS stores guest AL/AX/EAX)
            if (backward) Emit(0xFC); // CLD
            RR(0x87, 1, 10, 64); if (movs) RR(0x87, 6, 9, 64); RR(0x87, 7, 15, 64);
            RR(0x29, 13, 1); // ECX -= moved
            if (backward)
            {
                Mov(9, 13); if (shift != 0) ShiftI(9, 4, (byte)shift); // SHL
                RR(0x29, 9, 7); if (movs) RR(0x29, 9, 6);
            }
            else
            {
                Emit(0x42, 0x8D, 0x3C, (byte)((shift << 6) | (5 << 3) | 7)); // LEA EDI,[RDI+R13*size]
                if (movs) Emit(0x42, 0x8D, 0x34, (byte)((shift << 6) | (5 << 3) | 6)); // LEA ESI,[RSI+R13*size]
            }
            RR(0x29, 13, 14); // one clock each, nothing retired
            StateMem(0x8B, 13, 48, true);
        }

        private void EmitColdFast(in FastOperand operand)
        {
            List<int> join = new();
            foreach (var (miss, misalign, write) in operand.Lookups)
            {
                Patch(miss, Position);
                Emit(0x4C, 0x8D, 0x15); int resume = Position; U32(0); // LEA R10,[RIP+resume]
                Jump(service![write ? CPU.FastFillWrite : CPU.FastFillRead]);
                Patch(resume, Position, relax: false);
                join.Add(Jump());
                if (misalign >= 0) join.Add(misalign);
            }
            foreach (int branch in join) Patch(branch, Position);
            if (operand.Live) RestoreFlags();
            EmitterContext current = CaptureContext();
            bool r11 = flagsInR11;
            RestoreContext(operand.Context);
            emittingSlow = true; flagsInR11 = false;
            Instruction(operand.Op, operand.PC, operand.Retired);
            emittingSlow = false;
            if (operand.Resave) SaveFlags();
            RestoreContext(current); flagsInR11 = r11;
            if (!Terminal(operand.Op)) Jump(operand.Resume);
        }
    }
}
