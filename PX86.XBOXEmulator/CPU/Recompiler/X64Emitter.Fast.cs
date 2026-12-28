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
        private void PackFlags(bool free = false) { if (!flagsInR11) SaveFlags(free); }
        // The current instruction keeps a value in R10 across an operand lookup.
        private bool keepR10;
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
        private static bool FlagTransparent(int index) => (EmitterKinds[index] & KindTransparent) != 0;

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
        private readonly record struct FastOperand(int FirstLookup, int Lookups, int Start, int Resume, bool Live, bool Resave,
            Assembly.ICacheEntry Op, uint PC, int Retired, EmitterContext Context, int Tail, int TailCount, uint TrackPC, uint Track);
        // Position of the current instruction's first native byte.
        private int instructionStart;
        // Per fast instruction, in the block's cold data (rel32 fields are
        // relative to their own end). Slow holds CPU.SlowEmit until the checked
        // copy exists.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 88)]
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
            // The rest of a memory group: per instruction its length and flags, then its bytes.
            [System.Runtime.InteropServices.FieldOffset(72)] internal int Tail;
            [System.Runtime.InteropServices.FieldOffset(76)] internal int TailCount;
            [System.Runtime.InteropServices.FieldOffset(80)] internal uint TrackPC;
            [System.Runtime.InteropServices.FieldOffset(84)] internal uint Track;
        }
        private const uint SlowLive = 1, SlowResave = 2, SlowSuccessor = 8, SlowInlineFallthrough = 16,
            SlowFPActive = 32, SlowFlagsLive = 64;
        // Both grow until the block is done: descriptors refer to them by index.
        private readonly List<FastOperand> coldFast = new(1024);
        private readonly List<(int Miss, int Misalign, bool WriteTable, bool Write)> fastLookups = new(1024);
        private int coldFastDone, firstLookup;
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
            if (segment >= 4)
            {
                // FS/GS with a constant offset inside the limit: FastAddress adds the segment's current base.
                if (!cpu.SegmentUsable(op) || !ConstantOffset(op, out uint offset) || (ulong)offset + (uint)width - 1 > cpu.SegmentLimit(op)) return false;
                SegmentDependencies |= 1 << segment;
                return true;
            }
            if (!cpu.SegmentUsable(op) || cpu.SegmentLimit(op) != uint.MaxValue || cpu.SegmentBase(op) != 0)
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

        // Absolute operand (no base or index register, flat 32-bit addressing).
        private static bool ConstantOffset(in Assembly.ICacheEntry op, out uint offset)
        {
            offset = unchecked((uint)op.Displacement);
            return op.Memory != 0 && op.AddressSize == 32 && op.Index is not (Op.ASM_MOVS or Op.ASM_STOS or Op.ASM_LODS or Op.ASM_CMPS or Op.ASM_SCAS or Op.ASM_INS or Op.ASM_OUTS or Op.ASM_XLAT or Op.ASM_MASKMOVQ) &&
                (op.HasModRM == 0 || op.HasSIB == 0 && op.Mod == 0 && op.Rm == 5);
        }
        private static bool ConstantAddress(in Assembly.ICacheEntry op, out uint address) =>
            ConstantOffset(op, out address) && CPU.SegmentIndex(op) < 4;
        // The linear address of an operand FastData accepted. MOV and LEA only.
        private void FastAddress(in Assembly.ICacheEntry op)
        {
            int segment = cpu!.FirmwareMode ? CPU.SegmentIndex(op) : 0;
            if (segment < 4) { EffectiveAddress(op); return; }
            bool synced = Position == r11SyncedAt;
            StateMem(0x8B, 9, 464 + segment * 16 + 4);
            if (op.Displacement != 0) { Emit(0x45, 0x8D, 0x89); U32(unchecked((uint)op.Displacement)); } // LEA R9D,[R9+offset]
            if (synced) r11SyncedAt = Position;
        }

        private void OperandLookup(int slot, int width, bool write, int alignMask = -1, int crossScratch = -1, uint? constant = null)
        {
            if (GroupRole(slot) == 1) GroupHeadLookup(write);
            else FastLookup(width, write, alignMask, crossScratch, constant);
        }
        private void StackLookup(int slot, int push, int width, bool write)
        {
            SegmentDependencies |= 1 << 2;
            if (GroupMember(slot)) return;
            StackAddress(push);
            OperandLookup(slot, width, write);
        }

        // R9D = linear operand. On return the operand is [R15+R9]. A
        // misaligned operand (alignMask) or one crossing its page (checked in
        // crossScratch when given, else by natural alignment) takes the slow path.
        private void FastLookup(int width, bool write, int alignMask = -1, int crossScratch = -1, uint? constant = null)
        {
            if (FlagsLiveIn && !flagsInR11) { SaveFlags(!keepR10); flagsInR11 = true; }
            if (fastLookups.Count == firstLookup) fastLive = flagsInR11;
            if (constant is uint address && (address & 0xFFF) <= 4096u - (uint)width &&
                (alignMask <= 0 || (address & (uint)alignMask) == 0))
            {
                // Page and alignment are known: R9D already holds the address.
                Emit(0x4D, 0x8B, 0xBC, 0x24); U32((uint)((write ? CPU.FastWriteOffset : CPU.FastReadOffset) + (address >> 12) * 8)); // MOV R15,[R12+entry]
                RR(0x85, 15, 15, 64);
                memBase = 15;
                fastLookups.Add((Jcc(4), -1, write, write));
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
            fastLookups.Add((miss, misalign, write, write));
        }

        // Ends the fast operand: the hot path continues here, and the full
        // original instruction is emitted out of line for every other case.
        private void FastJoin(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            memBase = 13;
            pinned = false;
            if (fastLookups.Count == firstLookup) return; // members only: no way out of line
            r11SyncedAt = -1; // the out-of-line copy resumes here
            // After the operation the hot path keeps flags in R11 unless the
            // operation itself rewrote them.
            JITx86_x86ia32.FlagEffect(op, out _, out uint written);
            coldFast.Add(new(firstLookup, fastLookups.Count - firstLookup, instructionStart, Position, fastLive, fastLive && written == 0, op, pc, retired, CaptureContext(), GroupTailOffset, GroupTailCount, trackedPC, tracked));
            firstLookup = fastLookups.Count;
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
            List<int> skip = Branches();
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
            for (int index = 7; index >= (movs ? 6 : 7); index--)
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
            StateMem(0x29, 13, 96, true);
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

        private readonly List<(int At, int Operand)> slowReferences = new(1024);
        // The miss edges of one fast instruction: R10 = its descriptor, then
        // the chain's refill (or straight to the checked copy).
        private void EmitColdFast(int index)
        {
            ref readonly FastOperand operand = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(coldFast)[index];
            int read = -1, write = -1, shared = -1, slow = -1;
            for (int i = operand.FirstLookup; i < operand.FirstLookup + operand.Lookups; i++)
            {
                var (miss, misalign, table, writes) = fastLookups[i];
                if (misalign >= 0) SlowEdge(misalign, ref slow, index, -1);
                if (miss < 0) continue;
                if (!table) SlowEdge(miss, ref read, index, CPU.FastMissRead);
                // A group head that only reads looks up the write table for the
                // stores after it; its own access must not walk as a write.
                else if (!writes) SlowEdge(miss, ref shared, index, CPU.FastMissGroup);
                else SlowEdge(miss, ref write, index, CPU.FastMissWrite);
            }
        }
        private void SlowEdge(int branch, ref int stub, int operand, int refill)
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
            if (slowReferences.Count == 0) { GroupTail.Clear(); return; }
            int tail = Position;
            if (GroupTail.Count != 0) { Emit(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(GroupTail)); GroupTail.Clear(); }
            int descriptor = 0, described = -1;
            var operands = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(coldFast);
            foreach (var (at, index) in slowReferences)
            {
                ref readonly FastOperand operand = ref operands[index];
                if (index != described) // the edges of one instruction are consecutive
                {
                    described = index;
                    while ((Position & 7) != 0) Emit(0xCC);
                    descriptor = Position;
                    ulong emit = (ulong)JITx86_x86ia32.NativeAddress(service![CPU.SlowEmit]);
                    U32((uint)emit); U32((uint)(emit >> 32));
                    int start = Position; U32(0); Patch(start, operand.Start, relax: false);
                    int join = Position; U32(0); Patch(join, operand.Resume, relax: false);
                    U32(operand.PC); U32((uint)operand.Retired);
                    EmitterContext context = operand.Context;
                    U32((operand.Live ? SlowLive : 0) | (operand.Resave ? SlowResave : 0) |
                        (context.HasSuccessor ? SlowSuccessor : 0) | (context.InlineFallthrough ? SlowInlineFallthrough : 0) |
                        (context.FPActivation ? SlowFPActive : 0) | (context.FlagsLive ? SlowFlagsLive : 0));
                    U32((uint)context.FPChecked);
                    Assembly.ICacheEntry op = operand.Op;
                    Emit(new ReadOnlySpan<byte>(&op, 40));
                    int rest = Position; U32(0); Patch(rest, tail + operand.Tail, relax: false);
                    U32((uint)operand.TailCount);
                    U32(operand.TrackPC); U32(operand.Track);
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
            StoreTrack(descriptor->TrackPC, descriptor->Track);
            emittingSlow = true;
            Instruction(op, descriptor->PC, descriptor->Retired);
            emittingSlow = false;
            // The rest of the group, each with lookups of its own.
            uint pc = descriptor->PC;
            int retired = descriptor->Retired;
            byte* rest = (byte*)&descriptor->TailCount + descriptor->Tail;
            for (int left = descriptor->TailCount; left > 0; left--)
            {
                int header = *rest++, length = header & 15;
                pc = cpu!.NextPC(pc, op.Length); retired++;
                int status = Assembly.Fetch(rest, length, cpu.Code32, cpu.Code32, ref op);
                Assembly.FetchRegs(rest, length, status, ref op);
                op.Cycles = 1;
                rest += length;
                FlagsLiveIn = (header & 0x10) != 0; HasSectionSuccessor = (header & 0x20) != 0; InlineConditionalFallthrough = (header & 0x40) != 0;
                Instruction(op, pc, retired);
            }
            if ((flags & SlowResave) != 0) PackFlags(); else FlagsToHost();
            if (!Terminal(op)) Jump(position + 16 + descriptor->Resume);
            EndSection();
            CompactBranches();
        }
    }
}
