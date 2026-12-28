using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        private void GuestFault(uint pc, int retired, int vector)
        {
            // Callers have saved guest flags; the faulting instruction does not retire.
            StateI(700, (uint)vector); MovI(15, pc); Charge(retired); Exit(CPU.GuestFault);
        }
        private void FPUnavailable(uint pc, int retired)
        {
            MovI(15, pc); Charge(retired); Exit(CPU.FPControlUnavailable);
        }
        // Resident guest FP that passed the permission checks of a kind keeps
        // that kind's bit in FPLive; CR0/CR4 writes and the host's image
        // clear them. One test then stands for all of it.
        private const uint FPReadyX87 = 2, FPReadySSE = 4;
        private readonly record struct FPActivation(int Branch, int Resume, int Kind, uint PC, int Retired);
        private readonly List<FPActivation> coldActivations = new(64);
        private bool FPReady(in Assembly.ICacheEntry op, in Assembly.AssemblyForm form, uint pc, int retired, bool heldFlags)
        {
            if (!cpu!.FirmwareMode || op.Index is Op.ASM_WAIT or Op.ASM_SFENCE or Op.ASM_PREFETCHNTA or Op.ASM_PREFETCHT0 or Op.ASM_PREFETCHT1 or Op.ASM_PREFETCHT2) return false;
            bool sse = form.NativeKind == 3 || op.Index is Op.ASM_LDMXCSR or Op.ASM_STMXCSR;
            int kind = form.NativeKind == 1 ? 2 : sse ? 4 : form.NativeKind == 2 ? 8 : 0;
            if (kind == 0) return false;
            if ((fpChecked & kind) != 0 && fpActivationEmitted) return true;
            fpChecked |= kind; fpActivationEmitted = true;
            bool save = FlagsLiveIn && !flagsInR11, restore = false;
            if (save)
            {
                JITx86_x86ia32.FlagEffect(op, out uint read, out uint write);
                SaveFlags(true);
                if (heldFlags && read == 0 && write == 0) flagsInR11 = true; else restore = true;
            }
            TestState(14792, sse ? FPReadySSE : FPReadyX87);
            int branch = Jcc(4);
            coldActivations.Add(new(branch, Position, kind, pc, retired));
            r11SyncedAt = -1;
            if (restore) RestoreFlags();
            return true;
        }
        // Guest flags are in R11 or dead here.
        private void EmitColdActivation(in FPActivation cold)
        {
            Patch(cold.Branch, Position);
            if (cold.Kind == 2)
            {
                TestState(412, 0xC); int available = Jcc(4);
                GuestFault(cold.PC, cold.Retired, 7); Patch(available, Position);
            }
            else
            {
                TestState(412, 4); int emClear = Jcc(4);
                GuestFault(cold.PC, cold.Retired, 6); Patch(emClear, Position);
                if (cold.Kind == 4)
                {
                    TestState(424, 0x200); int osEnabled = Jcc(5);
                    GuestFault(cold.PC, cold.Retired, 6); Patch(osEnabled, Position);
                }
                TestState(412, 8); int tsClear = Jcc(4);
                GuestFault(cold.PC, cold.Retired, 7); Patch(tsClear, Position);
            }
            TestState(14792, 1); int active = Jcc(5);
            LoadGuestFP();
            Patch(active, Position);
            StateGroupI(1, 14792, 1 | FPReadyX87 | (cold.Kind == 4 ? FPReadySSE : 0)); // OR
            Jump(cold.Resume);
        }
        internal void FPPermissionsChanged() => StateGroupI(4, 14792, 1); // AND

        private void FPAvailable(in Assembly.ICacheEntry op, in Assembly.AssemblyForm form, uint pc, int retired)
        {
            if (!cpu!.FirmwareMode || op.Index is Op.ASM_SFENCE or Op.ASM_PREFETCHNTA or Op.ASM_PREFETCHT0 or Op.ASM_PREFETCHT1 or Op.ASM_PREFETCHT2) return;
            // CR0/CR4 changes terminate a section. Check the guest's actual
            // FP permissions at the first operation of each kind in a section,
            // not by specializing and invalidating every CFG on a TS change.
            bool wait = op.Index == Op.ASM_WAIT;
            bool x87 = !wait && form.NativeKind == 1;
            bool sse = !wait && !x87 && (form.NativeKind == 3 || op.Index is Op.ASM_LDMXCSR or Op.ASM_STMXCSR);
            bool mmx = !wait && !x87 && !sse && form.NativeKind == 2;
            int kind = wait ? 1 : x87 ? 2 : sse ? 4 : mmx ? 8 : 16;
            if ((fpChecked & kind) != 0) return;
            fpChecked |= kind;
            bool packed = flagsInR11 || !FlagsLiveIn;
            if (!packed) SaveFlags();
            if (wait)
            {
                StateMem(0x8B, 10, 412); GroupI(4, 10, 0xA); GroupI(7, 10, 0xA);
                int available = Jcc(5); GuestFault(pc, retired, 7); Patch(available, Position);
            }
            else if (x87)
            {
                TestState(412, 0xC); int available = Jcc(4);
                GuestFault(pc, retired, 7); Patch(available, Position);
            }
            else
            {
                if (sse || mmx)
                {
                    TestState(412, 4); int emClear = Jcc(4);
                    GuestFault(pc, retired, 6); Patch(emClear, Position);
                    if (sse)
                    {
                        TestState(424, 0x200); int osEnabled = Jcc(5);
                        GuestFault(pc, retired, 6); Patch(osEnabled, Position);
                    }
                }
                TestState(412, 8); int tsClear = Jcc(4);
                GuestFault(pc, retired, 7); Patch(tsClear, Position);
            }
            if (!packed) RestoreFlags();
        }
        private void FPAddress(in Assembly.ICacheEntry op, in Assembly.AssemblyForm form, uint pc, int retired)
        {
            EffectiveAddress(op);
            if (form.NativeKind == 1) StateMem(0x89, 9, 10144);
            SegmentAddress(op, pc, form.MemoryBytes, retired);
            if (form.Alignment != 0)
            {
                SaveFlags(); Mov(10, 9); GroupI(4, 10, (uint)(form.Alignment - 1)); int aligned = Jcc(4);
                GuestFault(pc, retired, 13); Patch(aligned, Position); RestoreFlags();
            }
            CheckData(op, pc, form.MemoryBytes, retired, linear: true);
        }
        internal static bool TracksFP(in Assembly.ICacheEntry op) =>
            (EmitterKinds[op.Index] & KindFloatingPoint) != 0 && Assembly.Instructions[op.Index].Syntaxes[op.Encoding].NativeKind == 1 &&
            op.Index is not (Op.ASM_WAIT or Op.ASM_FNSTCW or Op.ASM_FNSTSW or Op.ASM_FLDCW or Op.ASM_FNCLEX or Op.ASM_FNINIT or Op.ASM_FXSAVE or Op.ASM_FXRSTOR);
        // Nothing but its checked copy can fault or leave the section at this instruction.
        internal bool PassesFPTrack(in Assembly.ICacheEntry op)
        {
            if (Terminal(op) || op.Index is Op.ASM_DIV or Op.ASM_IDIV or Op.ASM_JCC or Op.ASM_JMP or Op.ASM_CALL or Op.ASM_RET or Op.ASM_WAIT or Op.ASM_FNINIT) return false;
            if ((EmitterKinds[op.Index] & KindFloatingPoint) != 0 && Assembly.Instructions[op.Index].Syntaxes[op.Encoding].NativeKind != 1) return false;
            Span<GroupOperand> operands = stackalloc GroupOperand[2];
            return GroupOperands(op, operands) >= 0;
        }
        // Only the last x87 instruction before the state can be seen stores
        // the instruction address, opcode and selector; the checked copies in
        // between store those of the one before them first.
        internal bool TrackLater;
        private uint trackPC, trackOpcode;
        private int trackSegment = -1;
        private bool trackPending;
        private const uint TrackValid = 0x80000000;
        private uint trackedPC, tracked; // as they stand before the current instruction
        private uint PendingTrack => (trackPending ? TrackValid | trackOpcode << 16 : 0) | (uint)(trackSegment + 1);
        private void StoreTrack(uint pc, uint pending)
        {
            if ((pending & TrackValid) != 0)
            {
                StateI(10128, pc);
                StateI(10132, (cpu!.CSSel & 0xFFFF) | (pending & 0x7FF0000));
            }
            int segment = (int)(pending & 7) - 1;
            if (segment >= 0) { StateMem(0x8B, 10, 464 + segment * 16); StateMem(0x89, 10, 10140); }
        }
        private void FPTrack(in Assembly.ICacheEntry op, uint pc, bool fast = false)
        {
            // Guest last-instruction and operand addresses, never native JIT pointers.
            if (op.Index is Op.ASM_WAIT or Op.ASM_FNSTCW or Op.ASM_FNSTSW or Op.ASM_FLDCW or Op.ASM_FNCLEX or Op.ASM_FNINIT) return;
            if (op.Memory != 0)
            {
                SegmentDependencies |= 1 << CPU.SegmentIndex(op);
                if (!fast) { StateMem(0x8B, 10, 10144); StateMem(0x89, 10, 10136); }
                else if (ConstantAddress(op, out uint address)) StateI(10136, address);
                else StateMem(0x89, 9, 10136);
                trackSegment = CPU.SegmentIndex(op);
            }
            trackPC = unchecked(pc - cpu!.CSBase); trackOpcode = (uint)(((op.Opcode & 7) << 8) | op.ModRM); trackPending = true;
            if (TrackLater) return;
            StoreTrack(trackPC, PendingTrack);
            trackPending = false; trackSegment = -1;
        }
        private void FPControl(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Index == Op.ASM_FLDCW)
            {
                SaveFlags(); MemoryOp(0xB7, 10, 32, true); GroupI(4, 10, 0x3F); GroupI(7, 10, 0x3F); int masked = Jcc(4);
                FPUnavailable(pc, retired); Patch(masked, Position); RestoreFlags();
            }
            else if (op.Index == Op.ASM_LDMXCSR)
            {
                SaveFlags(); MemoryOp(0x8B, 10, 32, false); Mov(15, 10); GroupI(4, 15, 0xFFFF0040); int valid = Jcc(4);
                GuestFault(pc, retired, 13); Patch(valid, Position);
                GroupI(4, 10, 0x1F80); GroupI(7, 10, 0x1F80); int masked = Jcc(4);
                FPUnavailable(pc, retired); Patch(masked, Position); RestoreFlags();
            }
        }
        private void FPMemoryOffset(byte opcode, int reg, int offset)
        {
            // [R13 + R9 + disp32] is already translated; R10 points at a trusted FP image.
            Rex(false, reg, 9, 13); Emit(opcode, (byte)(0x84 | ((reg & 7) << 3)), 0x0D); U32((uint)offset);
        }
        private void FPImageMem(byte opcode, int reg, int offset)
        {
            Rex(false, reg, 0, 10); Emit(opcode, (byte)(0x82 | ((reg & 7) << 3))); U32((uint)offset);
        }
        private void FXImage(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            // Stage the IA-32 image in aligned native backing. The host's
            // XMM8-15 and native pointers must not leak into guest RAM.
            StateMem(0x8B, 10, 10120, true);
            if (op.Index == Op.ASM_FXSAVE)
            {
                Emit(0x41, 0x0F, 0xAE, 0x02); // FXSAVE [R10]
                StateMem(0x8B, 15, 10128); FPImageMem(0x89, 15, 8);
                StateMem(0x8B, 15, 10132); Emit(0x66); FPImageMem(0x89, 15, 12);
                SaveFlags(); ShiftI(15, 5, 16); Emit(0x66); FPImageMem(0x89, 15, 6); RestoreFlags();
                StateMem(0x8B, 15, 10136); FPImageMem(0x89, 15, 16);
                StateMem(0x8B, 15, 10140); FPImageMem(0x89, 15, 20);
                MovI(15, 0xFFBF); FPImageMem(0x89, 15, 28);
                for (int i = 0; i < 288; i += 4) { FPImageMem(0x8B, 15, i); FPMemoryOffset(0x89, 15, i); }
                CheckCodeWrite(288, cpu!.NextPC(pc, op.Length), retired + 1);
            }
            else
            {
                for (int i = 0; i < 288; i += 4) { FPMemoryOffset(0x8B, 15, i); FPImageMem(0x89, 15, i); }
                SaveFlags(); FPImageMem(0x8B, 15, 24); GroupI(4, 15, 0xFFFF0040); int valid = Jcc(4);
                GuestFault(pc, retired, 13); Patch(valid, Position);
                FPImageMem(0x8B, 15, 24); GroupI(4, 15, 0x1F80); GroupI(7, 15, 0x1F80); int mx = Jcc(4);
                FPUnavailable(pc, retired); Patch(mx, Position);
                FPImageMem(0x8B, 15, 0); GroupI(4, 15, 0x3F); GroupI(7, 15, 0x3F); int cw = Jcc(4);
                FPUnavailable(pc, retired); Patch(cw, Position);
                FPImageMem(0x8B, 15, 0); GroupI(4, 15, 0x00800000); int pending = Jcc(4);
                FPUnavailable(pc, retired); Patch(pending, Position);
                FPImageMem(0x8B, 15, 8); StateMem(0x89, 15, 10128);
                FPImageMem(0x8B, 15, 6); GroupI(4, 15, 0x7FF); ShiftI(15, 4, 16); StateMem(0x89, 15, 10132);
                FPImageMem(0x8B, 15, 12); GroupI(4, 15, 0xFFFF); Emit(0x45, 0x09, 0xBC, 0x24); U32(10132);
                FPImageMem(0x8B, 15, 16); StateMem(0x89, 15, 10136);
                FPImageMem(0x8B, 15, 20); GroupI(4, 15, 0xFFFF); StateMem(0x89, 15, 10140);
                Emit(0x41, 0x0F, 0xAE, 0x0A); // FXRSTOR [R10]
                RestoreFlags();
            }
        }
        // The guest alignment check has already succeeded. Pinned managed
        // arrays need not have a 16-byte-aligned data address. XMM8 belongs
        // exclusively to the native chain; all eight guest XMM registers keep
        // their original native encoding. No host-alignment test is emitted.
        private void FPUnalignedBacking(in Assembly.ICacheEntry op)
        {
            if (op.Index == Op.ASM_MOVAPS)
            {
                // MOVUPS has identical register/memory effects once the
                // architectural alignment requirement has been checked.
                MemoryOp(op.WritesMemory != 0 ? (byte)0x11 : (byte)0x10, op.Reg, 32, true);
                return;
            }
            if (op.Index == Op.ASM_MOVNTPS)
            {
                // Preserve non-temporal stores without requiring the host
                // array to be 16-byte aligned. The host x64 baseline has SSE2.
                // MOVAPS XMM8, guest source (register form).
                RR(0x28, 8, op.Reg, 32, true);
                for (int i = 0; i < 16; i += 4)
                {
                    // MOVD R10D,XMM8; MOVNTI [R13+R9+offset],R10D.
                    Emit(0x66); RR(0x7E, 8, 10, 32, true);
                    Rex(false, 10, 9, 13); Opcode(0xC3, true);
                    Emit(0x54, 0x0D, (byte)i);
                    if (i != 12)
                    {
                        // PSRLDQ XMM8,4
                        Emit(0x66); RR(0x73, 3, 8, 32, true); Emit(4);
                    }
                }
                return;
            }
            // MOVUPS XMM8,[R13+R9], then the original packed operation
            // using XMM8 as its source. Immediate predicates are unchanged.
            MemoryOp(0x10, 8, 32, true);
            RR(op.Opcode, op.Reg, 8, 32, true);
            Imm(op.Immediate, op.ImmediateSize);
        }

        private bool FastFloatingPoint(in Assembly.ICacheEntry op, in Assembly.AssemblyForm form, out bool unalignedBacking)
        {
            unalignedBacking = form.NativeKind == 3 && form.MemoryBytes == 16 && form.Alignment == 16 && !cpu!.NativeDataAligned;
            return op.Memory != 0 && op.Index is not (Op.ASM_FXSAVE or Op.ASM_FXRSTOR or Op.ASM_FLDCW or Op.ASM_LDMXCSR) &&
                !(unalignedBacking && op.Index == Op.ASM_MOVNTPS) && CPU.SegmentIndex(op) < 4 && FastData(op, form.MemoryBytes);
        }

        private static void Emitx86_FloatingPoint(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            ref readonly Assembly.AssemblyForm form = ref Assembly.Instructions[op.Index].Syntaxes[op.Encoding];
            bool fastMemory = x.FastFloatingPoint(op, form, out bool unalignedBacking);
            // Only the fast operand and register forms run with flags held in R11.
            if (!fastMemory && (op.Memory != 0 || op.Index == Op.ASM_MASKMOVQ)) x.FlagsToHost();
            bool ready = x.FPReady(op, form, pc, retired, fastMemory || op.Memory == 0 && op.Index != Op.ASM_MASKMOVQ);
            if (!ready) x.FPAvailable(op, form, pc, retired);
            if (op.Index == Op.ASM_WAIT) return; // no pending unmasked exception in this FP context
            if (op.Index is Op.ASM_PREFETCHNTA or Op.ASM_PREFETCHT0 or Op.ASM_PREFETCHT1 or Op.ASM_PREFETCHT2)
                return; // nonbinding cache hints
            if (!ready && op.Index != Op.ASM_SFENCE) x.EnsureGuestFP();
            if (op.Index == Op.ASM_MASKMOVQ)
            {
                Assembly.ICacheEntry write = op; write.WritesMemory = 1;
                if (write.Segment == 0) write.Segment = 0x3E;
                if (op.AddressSize == 16) x.Emit(0x44, 0x0F, 0xB7, 0xCF); else x.Mov(9, 7);
                x.CheckData(write, pc, 8, retired);
                x.Mov(10, 7, 64); x.Emit(0x4B, 0x8D, 0x7C, 0x0D, 0x00);
                x.Emit(0x0F, 0xF7, op.ModRM); x.Emit(0x0F, 0xAE, 0xF8); // complete non-temporal store before code invalidation
                x.Mov(7, 10, 64); x.CheckCodeWrite(8, x.cpu!.NextPC(pc, op.Length), retired + 1); return;
            }
            if (fastMemory)
            {
                {
                    bool member = x.GroupMember(0);
                    if (!member || TracksFP(op) && !ConstantAddress(op, out _)) x.EffectiveAddress(op);
                    int alignMask = form.Alignment >= form.MemoryBytes ? form.Alignment - 1 : -1;
                    if (!member) x.OperandLookup(0, form.MemoryBytes, op.WritesMemory != 0, alignMask, alignMask < 0 ? 10 : -1,
                        ConstantAddress(op, out uint absolute) ? absolute : null);
                    if (unalignedBacking) x.FPUnalignedBacking(op);
                    else
                    {
                        if (op.MandatoryPrefix != 0) x.Emit(op.MandatoryPrefix);
                        int reg = form.RegKind == 0 ? Map(op.Reg, 32) : op.Reg;
                        x.Rex(false, reg, x.pinned ? 0 : 9, x.pinned ? 13 : 15); x.Opcode(op.Opcode, op.Extended != 0);
                        if (x.pinned) x.PinnedOperand(reg);
                        else x.Emit((byte)(0x04 | ((reg & 7) << 3)), 0x0F); // [R15+R9]
                        x.Imm(op.Immediate, op.ImmediateSize);
                    }
                    if (form.NativeKind == 1) x.FPTrack(op, pc, fast: true);
                    x.FastJoin(op, pc, retired);
                    return;
                }
            }
            if (op.Memory != 0)
            {
                x.FPAddress(op, form, pc, retired);
                if (op.Index is Op.ASM_FXSAVE or Op.ASM_FXRSTOR) { x.FXImage(op, pc, retired); return; }
                x.FPControl(op, pc, retired);
                if (form.NativeKind == 3 && form.MemoryBytes == 16 && form.Alignment == 16 &&
                    (!x.cpu!.NativeDataAligned || x.splitBlock))
                {
                    x.FPUnalignedBacking(op);
                }
                else
                {
                    if (op.MandatoryPrefix != 0) x.Emit(op.MandatoryPrefix);
                    int reg = form.RegKind == 0 ? Map(op.Reg, 32) : op.Reg;
                    x.Rex(false, reg, 9, 13); x.Opcode(op.Opcode, op.Extended != 0);
                    x.Emit((byte)(0x44 | ((reg & 7) << 3)), 0x0D, 0x00);
                    x.Imm(op.Immediate, op.ImmediateSize);
                }
                if (form.NativeKind == 1) x.FPTrack(op, pc);
                if (op.WritesMemory != 0) x.CheckCodeWrite(form.MemoryBytes, x.cpu!.NextPC(pc, op.Length), retired + 1);
                return;
            }
            if (op.MandatoryPrefix != 0) x.Emit(op.MandatoryPrefix);
            if (op.HasModRM != 0)
            {
                int reg = form.RegKind == 0 ? Map(op.Reg, 32) : op.Reg;
                int rm = form.RmKind == 0 && form.RegKind != 4 ? Map(op.Rm, 32) : op.Rm;
                x.Rex(false, reg, 0, rm); x.Opcode(op.Opcode, op.Extended != 0); x.Emit((byte)(0xC0 | ((reg & 7) << 3) | (rm & 7))); x.Imm(op.Immediate, op.ImmediateSize);
            }
            else x.Opcode(op.Opcode, op.Extended != 0);
            if (op.Index == Op.ASM_FNINIT) { x.StateI(10128, 0); x.StateI(10132, 0); x.StateI(10136, 0); x.StateI(10140, 0); }
            else if (form.NativeKind == 1) x.FPTrack(op, pc);
        }
        private static void Emitx86_BOUND(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int width = op.OperandSize, bytes = width / 8, reg = Map(op.Reg, width);
            x.EffectiveAddress(op); x.CheckData(op, pc, bytes * 2, retired);
            x.SaveFlags(); x.MemoryOp(0x8B, 10, width, false); x.RR(0x39, 10, reg, width); int low = x.Jcc(0xC);
            x.Emit(0x45, 0x8D, 0x49, (byte)bytes); x.MemoryOp(0x8B, 10, width, false); x.RR(0x39, 10, reg, width); int high = x.Jcc(0xF);
            x.RestoreFlags(); int done = x.Jump(); x.Patch(low, x.Position); x.Patch(high, x.Position); x.GuestFault(pc, retired, 5); x.Patch(done, x.Position);
        }
        private static void Emitx86_ARPL(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (x.cpu!.FirmwareMode && !x.cpu.ProtectedMode) { x.SaveFlags(); x.GuestFault(pc, retired, 6); return; }
            if (op.Memory != 0) { x.EffectiveAddress(op); x.CheckData(op, pc, 2, retired); x.MemoryOp(0xB7, 10, 32, true); }
            else x.Mov(10, Map(op.Rm, 32));
            x.SaveFlags(); x.StateMem(0x89, 10, 120); x.GroupI(4, 10, 3);
            x.Mov(15, Map(op.Reg, 32)); x.GroupI(4, 15, 3); x.RR(0x39, 15, 10); int noChange = x.Jcc(3);
            x.StateMem(0x8B, 10, 120); x.GroupI(4, 10, 0xFFFFFFFC); x.RR(0x09, 15, 10);
            if (op.Memory != 0) x.MemoryOp(0x89, 10, 16, false); else x.Mov(Map(op.Rm, 16), 10, 16);
            x.GroupI(1, 11, 0x4000); x.RestoreFlags();
            if (op.Memory != 0) x.CheckCodeWrite(2, x.cpu.NextPC(pc, op.Length), retired + 1);
            int done = x.Jump(); x.Patch(noChange, x.Position); x.GroupI(4, 11, 0xFFFFBFFF); x.RestoreFlags(); x.Patch(done, x.Position);
        }
        private static void Emitx86_CMPXCHG8B(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.EffectiveAddress(op); x.CheckData(op, pc, 8, retired); x.MemoryOp(0xC7, 1, 32, true, locked: op.Lock != 0);
            x.CheckCodeWrite(8, x.cpu!.NextPC(pc, op.Length), retired + 1);
        }
        private static void Emitx86_UD2(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        { x.SaveFlags(); x.GuestFault(pc, retired, 6); }
        private static void Emitx86_CLTS(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        { x.SaveFlags(); x.StateMem(0x8B, 10, 412); x.GroupI(4, 10, 0xFFFFFFF7); x.StateMem(0x89, 10, 412); x.FPPermissionsChanged(); x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.ModeChanged); }
    }
}
