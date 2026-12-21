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
        // R11 = OF in bit 0, LAHF image in bits 8-15 (CF 8, PF 10, ZF 14, SF 15).
        // Conditions on one flag (or CF|ZF) test those bits; the signed
        // comparisons (SF != OF) return 0 and go through host RFLAGS.
        private static uint R11ConditionMask(int condition) => (condition >> 1) switch
        {
            0 => 0x1, 1 => 0x100, 2 => 0x4000, 3 => 0x4100, 4 => 0x8000, 5 => 0x400, _ => 0
        };
        // Jcc on guest flags held in R11: TEST R11D,mask; JNZ (even condition) / JZ (odd).
        private int R11Jcc(int condition)
        {
            uint mask = R11ConditionMask(condition);
            if (mask <= 0xFF) Emit(0x41, 0xF6, 0xC3, (byte)mask);
            else { Emit(0x41, 0xF7, 0xC3); U32(mask); }
            return Jcc((condition & 1) != 0 ? 4 : 5); // TEST leaves R11 the only guest flag copy
        }
        internal int GuestJcc(int condition) => flagsInR11 && R11ConditionMask(condition) != 0 ? R11Jcc(condition) : Jcc(condition);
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
            if (op.Index == Op.ASM_JCC && R11ConditionMask(op.Opcode & 15) != 0) return; // tests R11 directly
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
        // store). A miss refills the page's entry in the chain and restarts
        // the instruction at Start; only an operand that cannot be fast-mapped
        // (device, page crossing, code, watched or GPU page, fault) needs the
        // complete checked copy, which is emitted on its first use.
        private readonly record struct FastOperand((int Miss, int Misalign, bool Write)[] Lookups, int Start, int Resume, bool Live, bool Resave,
            Assembly.ICacheEntry Op, uint PC, int Retired, EmitterContext Context, int Role);
        // Position of the current instruction's first native byte.
        private int instructionStart;
        // Per fast instruction, in the block's cold data (rel32 fields are
        // relative to their own end). Slow holds CPU.SlowEmit until the checked
        // copy exists.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 72)]
        internal struct SlowDescriptor
        {
            [System.Runtime.InteropServices.FieldOffset(0)] internal nint Slow;
            [System.Runtime.InteropServices.FieldOffset(8)] internal int Start;
            [System.Runtime.InteropServices.FieldOffset(12)] internal int Resume;
            [System.Runtime.InteropServices.FieldOffset(16)] internal uint PC;
            [System.Runtime.InteropServices.FieldOffset(20)] internal int Retired;
            [System.Runtime.InteropServices.FieldOffset(24)] internal uint Flags;
            [System.Runtime.InteropServices.FieldOffset(28)] internal int FPChecked;
            [System.Runtime.InteropServices.FieldOffset(32)] internal fixed byte Op[40];
        }
        private const uint SlowLive = 1, SlowResave = 2, SlowClearsBase = 4, SlowSuccessor = 8, SlowInlineFallthrough = 16,
            SlowFPActive = 32, SlowFlagsLive = 64;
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

        // Memory group (set by the compiler per instruction): consecutive plain
        // integer operands with one base register and no index in a section.
        // 1 = head: proves the group's whole displacement span lies in the
        // page of its own operand, then looks the page up once (write table
        // if any member stores). 2 = member: reuses that host bias in R15.
        // Every slow path of a group instruction leaves R15 = 0, so later
        // members take their own complete checked path. Members are never
        // interior CFG entries (the compiler records no label for them).
        internal int GroupRole;
        internal int GroupRelMin, GroupRelMax;
        internal bool GroupWrite;

        // A memory-group candidate: Emitx86_Encoding's fast path on a plain
        // [base+disp] operand (no index, flat segment), simple integer op.
        // writtenRegister: the guest register the instruction writes, or -1.
        internal bool GroupCandidate(in Assembly.ICacheEntry op, out int baseRegister, out int displacement, out int size, out int writtenRegister)
        {
            baseRegister = -1; displacement = 0; size = 0; writtenRegister = -1;
            if (op.Memory == 0 || op.HasModRM == 0 || op.AddressSize != 32 || op.Lock != 0 || op.Repeat != 0) return false;
            if (op.Index is not (Op.ASM_MOV or Op.ASM_MOVZX or Op.ASM_MOVSX or Op.ASM_ADD or Op.ASM_OR or Op.ASM_ADC or Op.ASM_SBB or
                Op.ASM_AND or Op.ASM_SUB or Op.ASM_XOR or Op.ASM_CMP or Op.ASM_TEST or Op.ASM_INC or Op.ASM_DEC)) return false;
            if (Emitters[op.Index] != (NativeEmitter)Emitx86_Encoding) return false;
            size = MemoryWidth(op);
            if (size is not (1 or 2 or 4)) return false;
            if (op.HasSIB != 0)
            {
                if (op.SIBIndex != 4 || op.Mod == 0 && op.SIBBase == 5) return false;
                baseRegister = op.SIBBase;
            }
            else
            {
                if (op.Mod == 0 && op.Rm == 5) return false;
                baseRegister = op.Rm;
            }
            if (!FastEnabled(size) || !FastData(op, size)) return false;
            displacement = op.Displacement;
            byte code = op.Opcode;
            bool toRegister = op.Index is Op.ASM_MOVZX or Op.ASM_MOVSX ||
                op.Extended == 0 && (code is 0x8A or 0x8B || code < 0x40 && (code & 7) is 2 or 3 && (code & 0x38) != 0x38);
            if (toRegister) writtenRegister = op.Width == 8 ? op.Reg & 3 : op.Reg;
            return true;
        }

        // A register-only instruction that may sit between group members: its
        // emission never touches R15 (plain ALU/MOV/LEA encodings). written:
        // the guest register it writes, or -1.
        internal static bool GroupTransparent(in Assembly.ICacheEntry op, out int written)
        {
            written = -1;
            if (op.Memory != 0 || op.Lock != 0 || op.Repeat != 0) return false;
            if (op.Index == Op.ASM_NOP) return Emitters[op.Index] == (NativeEmitter)Emitx86_NOP;
            if (op.Index == Op.ASM_LEA) { written = op.Reg; return Emitters[op.Index] == (NativeEmitter)Emitx86_LEA; }
            if (op.Index is not (Op.ASM_MOV or Op.ASM_MOVZX or Op.ASM_MOVSX or Op.ASM_ADD or Op.ASM_OR or Op.ASM_ADC or Op.ASM_SBB or
                Op.ASM_AND or Op.ASM_SUB or Op.ASM_XOR or Op.ASM_CMP or Op.ASM_TEST or Op.ASM_INC or Op.ASM_DEC)) return false;
            if (Emitters[op.Index] != (NativeEmitter)Emitx86_Encoding) return false;
            if (op.Index is Op.ASM_CMP or Op.ASM_TEST) return true;
            if (op.Index is Op.ASM_MOVZX or Op.ASM_MOVSX) { written = op.Reg; return true; }
            byte code = op.Opcode;
            if (op.HasModRM != 0)
            {
                if (op.Extended != 0) return false;
                if (code < 0x40) written = (code & 2) != 0 ? op.Reg : op.Rm;
                else if (code is 0x88 or 0x89 or (>= 0x80 and <= 0x83) or 0xC6 or 0xC7 or 0xFE or 0xFF) written = op.Rm;
                else if (code is 0x8A or 0x8B) written = op.Reg;
                else return false;
                if (op.Width == 8) written &= 3;
                return true;
            }
            if (code is >= 0x40 and <= 0x4F or >= 0xB8 and <= 0xBF) { written = code & 7; return true; }
            if (code is >= 0xB0 and <= 0xB7) { written = code & 3; return true; }
            if (code is 0x04 or 0x05 or 0x0C or 0x0D or 0x14 or 0x15 or 0x1C or 0x1D or 0x24 or 0x25 or 0x2C or 0x2D or 0x34 or 0x35)
            { written = 0; return true; }
            return false;
        }

        private void GroupHeadLookup()
        {
            if (FlagsLiveIn && !flagsInR11) { SaveFlags(); flagsInR11 = true; }
            if (fastLookups.Count == 0) fastLive = flagsInR11;
            // R10 = page offset + lowest member displacement: the span fits if
            // (unsigned) R10 <= 4096 - span; a member before the page start
            // wraps R10 and fails the same test.
            Mov(10, 9); GroupI(4, 10, 0xFFF);
            if (GroupRelMin != 0) GroupI(0, 10, unchecked((uint)GroupRelMin));
            GroupI(7, 10, (uint)(4096 - (GroupRelMax - GroupRelMin))); int cross = Jcc(7); // JA
            Mov(15, 9); ShiftI(15, 5, 12);
            Emit(0x4F, 0x8B, 0xBC, 0xFC); U32((uint)(GroupWrite ? CPU.FastWriteOffset : CPU.FastReadOffset)); // MOV R15,[R12+R15*8+table]
            RR(0x85, 15, 15, 64); int miss = Jcc(4);
            memBase = 15;
            fastLookups.Add((miss, cross, GroupWrite));
        }
        private void GroupMemberLookup()
        {
            if (FlagsLiveIn && !flagsInR11) { SaveFlags(); flagsInR11 = true; }
            if (fastLookups.Count == 0) fastLive = flagsInR11;
            RR(0x85, 15, 15, 64); int miss = Jcc(4); // R15 = 0: an earlier group instruction left its fast path
            memBase = 15;
            fastLookups.Add((miss, -1, GroupWrite));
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
            coldFast.Add(new(fastLookups.ToArray(), instructionStart, Position, fastLive, fastLive && written == 0, op, pc, retired, CaptureContext(), GroupRole));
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
            int start = Position;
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
            RR(0x85, 15, 15, 64); int writeMiss = Jcc(4);
            int readMiss = -1;
            if (movs)
            {
                Mov(9, 6); ShiftI(9, 5, 12);
                Emit(0x4F, 0x8B, 0x8C, 0xCC); U32((uint)CPU.FastReadOffset); // MOV R9,[R12+R9*8+read]
                RR(0x85, 9, 9, 64); readMiss = Jcc(4);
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
            // A page without a fast entry (first use, or after a TLB flush
            // cleared the tables) is filled once from its TLB entry, exactly
            // as an ordinary operand miss does, then the element count is
            // recomputed. A page that cannot be filled (no TLB entry, code,
            // watched or GPU page) keeps taking the per-element sequence.
            int filled = Jump();
            EmitBulkFill(writeMiss, 7, true, start, skip);
            if (movs) EmitBulkFill(readMiss, 6, false, start, skip);
            Patch(filled, Position);
        }
        private void EmitBulkFill(int miss, int index, bool write, int retry, List<int> skip)
        {
            Patch(miss, Position);
            Mov(9, index);
            Emit(0x4C, 0x8D, 0x15); int resume = Position; U32(0); // LEA R10,[RIP+resume]
            Jump(service![write ? CPU.FastFillWrite : CPU.FastFillRead]);
            Patch(resume, Position, relax: false);
            Mov(15, index); ShiftI(15, 5, 12);
            Emit(0x4F, 0x8B, 0xBC, 0xFC); U32((uint)(write ? CPU.FastWriteOffset : CPU.FastReadOffset)); // MOV R15,[R12+R15*8+table]
            RR(0x85, 15, 15, 64); skip.Add(Jcc(4));
            Jump(retry);
        }

        private readonly List<(int At, FastOperand Operand)> slowReferences = new();
        // The miss edges of one fast instruction: R10 = its descriptor, then
        // the chain's refill (or straight to the checked copy).
        private void EmitColdFast(in FastOperand operand)
        {
            int read = -1, write = -1, slow = -1;
            foreach (var (miss, misalign, writes) in operand.Lookups)
            {
                if (misalign >= 0) SlowEdge(misalign, ref slow, operand, -1);
                // A group member's miss is not a page miss: an earlier
                // instruction of the group left its fast path.
                if (operand.Role == 2) SlowEdge(miss, ref slow, operand, -1);
                else if (!writes) SlowEdge(miss, ref read, operand, CPU.FastMissRead);
                // A group head that only reads looks up the write table for the
                // stores after it; its own access must not walk as a write.
                else SlowEdge(miss, ref write, operand, operand.Role == 1 && operand.Op.WritesMemory == 0 ? CPU.FastMissGroup : CPU.FastMissWrite);
            }
        }
        private void SlowEdge(int branch, ref int stub, in FastOperand operand, int refill)
        {
            if (stub < 0)
            {
                stub = Position;
                Emit(0x4C, 0x8D, 0x15); slowReferences.Add((Position, operand)); U32(0); // LEA R10,[RIP+descriptor]
                if (refill >= 0) Jump(service![refill]); else Emit(0x41, 0xFF, 0x22); // JMP [R10]
            }
            Patch(branch, stub);
        }
        // Data after the block's cold code.
        private void EmitSlowDescriptors()
        {
            int descriptor = 0, resume = -1;
            foreach (var (at, operand) in slowReferences)
            {
                if (operand.Resume != resume) // the edges of one instruction are consecutive
                {
                    resume = operand.Resume;
                    while ((Position & 7) != 0) Emit(0xCC);
                    descriptor = Position;
                    ulong emit = (ulong)JITx86_x86ia32.NativeAddress(service![CPU.SlowEmit]);
                    U32((uint)emit); U32((uint)(emit >> 32));
                    int start = Position; U32(0); Patch(start, operand.Start, relax: false);
                    int join = Position; U32(0); Patch(join, operand.Resume, relax: false);
                    U32(operand.PC); U32((uint)operand.Retired);
                    EmitterContext context = operand.Context;
                    U32((operand.Live ? SlowLive : 0) | (operand.Resave ? SlowResave : 0) | (operand.Role != 0 ? SlowClearsBase : 0) |
                        (context.HasSuccessor ? SlowSuccessor : 0) | (context.InlineFallthrough ? SlowInlineFallthrough : 0) |
                        (context.FPActivation ? SlowFPActive : 0) | (context.FlagsLive ? SlowFlagsLive : 0));
                    U32((uint)context.FPChecked);
                    Assembly.ICacheEntry op = operand.Op;
                    Emit(new ReadOnlySpan<byte>(&op, 40));
                }
                Patch(at, descriptor, relax: false);
            }
            slowReferences.Clear();
        }
        // The complete checked instruction, entered with R11 = guest flags (if
        // live) and no other state from the fast path; it rejoins the block
        // after the instruction. An emitter of its own: edges to other guest
        // code leave through link cells with the same charge and quota rules.
        internal void EmitSlowCopy(SlowDescriptor* descriptor, int position)
        {
            uint flags = descriptor->Flags;
            Assembly.ICacheEntry op = default;
            Buffer.MemoryCopy(descriptor->Op, &op, 40, 40);
            HeadPC = ~descriptor->PC; // never on the head's page: links always check the TLB
            StateI(CPU.CallIdleOffset, 0); // not a plain fast RAM access: no call-poll skip
            if ((flags & SlowLive) != 0) RestoreFlags();
            RestoreContext(new((flags & SlowSuccessor) != 0, (flags & SlowInlineFallthrough) != 0, descriptor->FPChecked,
                (flags & SlowFPActive) != 0, (flags & SlowFlagsLive) != 0));
            emittingSlow = true;
            Instruction(op, descriptor->PC, descriptor->Retired);
            emittingSlow = false;
            if ((flags & SlowResave) != 0) SaveFlags();
            if ((flags & SlowClearsBase) != 0) { Emit(0x41, 0xBF); U32(0); } // MOV R15D,0 (flags unchanged): later members take their checked path
            if (!Terminal(op)) Jump(position + 16 + descriptor->Resume);
            EndSection();
            CompactBranches();
        }
    }
}
