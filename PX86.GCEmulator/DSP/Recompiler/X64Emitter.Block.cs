using System;
using System.Collections.Generic;
using Assembly = PX86.DSP16;
using O = PX86.DSP16.OpIndexes;
using E = PX86.DSP16.ExtensionOpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // Only enabled while emitting a prefix proven not to change ST2/ST3.
        // The native entry guard selects this path only when the active loop
        // endpoint is outside every skipped guest instruction boundary.
        internal bool OmitHardwareLoopChecks;
        // Fast guarded heads can retire consecutive, non-faulting register-only
        // instructions together. No guest-visible callback or loop endpoint may
        // occur inside one such run; otherwise retirement stays per instruction.
        internal bool AggregateRetirement;
        // Words that can be a hardware-loop end (ST2) for the current IRAM and
        // IROM contents; null when any is possible. A hardware-loop check is
        // emitted only after an instruction whose last fetched word is one.
        internal bool[]? LoopEnds;
        // SR mode bits (AM 0x2000, SXM 0x4000, SU 0x8000) known at this point
        // of the variant: ModeKnown holds the bits whose value is ModeValue.
        // A head entered in its compiled mode (checked at entry) tracks the
        // mode instructions; an SR write makes the bits unknown again.
        internal const int ModeBits = 0xE000;
        // Set by the compiler: the next straight-line instruction rewrites all
        // of SR bits 0..5 without reading them, and nothing can observe SR in
        // between. This instruction's bits 0..5 are then dead; only its
        // contribution to the sticky overflow bit 7 is kept.
        internal bool NextOverwritesFlags;
        private bool flagsDead;
        // The only observer before that overwrite is the conditional hardware
        // event exit at the next boundary. Status is then left in R8/R9/R10
        // (operands/result, see SetDSPAccumulatorFlags) and that rare exit
        // computes it; lazyFlagsCarry is the pending carry mode, -1 none.
        internal bool FlagsEventLazy;
        private bool flagsLazy;
        private int lazyFlagsCarry = -1;
        // EE-style write-through reuse. XMM6/7 hold the most recently stored
        // AC0/1 values; every architectural word is still committed first.
        // These Win64 nonvolatile registers survive the existing bus callbacks.
        internal uint cachedAccumulators;
        // A third cached fact in the same mask (labels and back-edges check
        // it the same way): PRODM2 = 0 from this block's own product store.
        internal const uint ProductNormalized = 4;
        internal static bool WritesAllAccumulatorFlags(ref ICacheEntry op) => op.Index is
            O.ASM_ADD or O.ASM_ADDAX or O.ASM_ADDAXL or O.ASM_ADDI or O.ASM_ADDIS or O.ASM_ADDR or
            O.ASM_SUB or O.ASM_SUBAX or O.ASM_SUBR or O.ASM_INC or O.ASM_INCM or O.ASM_DEC or
            O.ASM_DECM or O.ASM_CMP or O.ASM_CMPAXH or O.ASM_CMPI or O.ASM_CMPIS or O.ASM_ADDP or
            O.ASM_SUBP or O.ASM_MOV or O.ASM_MOVAX or O.ASM_MOVR or O.ASM_TSTAXH or O.ASM_TST or
            O.ASM_MOVP or O.ASM_MOVNP or O.ASM_MOVPZ or O.ASM_TSTPROD or O.ASM_ADDPAXZ or O.ASM_NEG or
            O.ASM_ABS or O.ASM_CLRL or O.ASM_LSL or O.ASM_ASL or O.ASM_LSR or O.ASM_ASR or
            O.ASM_LSL16 or O.ASM_LSR16 or O.ASM_ASR16 or
            O.ASM_MULAC or O.ASM_MULMV or O.ASM_MULMVZ or O.ASM_MULXAC or O.ASM_MULXMV or
            O.ASM_MULXMVZ or O.ASM_MULCAC or O.ASM_MULCMV or O.ASM_MULCMVZ or
            O.ASM_LSRN or O.ASM_LSRNR or O.ASM_LSRNRX or O.ASM_ASRN or O.ASM_ASRNR or O.ASM_ASRNRX;
        internal int ModeKnown, ModeValue;
        private bool KnownMode(int bit, out bool set)
        {
            set = (ModeValue & bit) != 0;
            return (ModeKnown & bit) != 0;
        }
        private void TrackMode(ref ICacheEntry op)
        {
            int bit = op.Index switch
            {
                O.ASM_M0 or O.ASM_M2 => 0x2000,
                O.ASM_SET15 or O.ASM_CLR15 => 0x8000,
                O.ASM_SET16 or O.ASM_SET40 => 0x4000,
                O.ASM_SBSET or O.ASM_SBCLR => (int)(op.Reg0 & ModeBits),
                _ => 0
            };
            if (bit == 0) return;
            if (op.Index is O.ASM_M0 or O.ASM_SET15 or O.ASM_SET40 or O.ASM_SBSET) ModeValue |= bit;
            else ModeValue &= ~bit;
        }
        private bool LoopEndPossible(ushort lastFetchedWord) => LoopEnds == null || LoopEnds[lastFetchedWord];
        private int deferredRetirement;
        private int deferredSuccessor;
        private int localBackedgeOffset = -1;
        private int localBackedgeTarget = -1;
        private bool localBackedgePrecise;
        private int localBackedgeCycles;

        // The branch re-enters a previously emitted native guest instruction.
        // A nonprecise iteration may start only when its EXACT decoded cycle
        // count fits the remaining slice. The precise variant checks the
        // deadline at each instruction instead. No per-opcode helper/call.
        // Compile-time retirement still pending at the current point (the fast
        // variant fuses retirement between observable boundaries).
        internal int PendingRetirement => deferredRetirement;
        internal void FlushPendingRetirement() => FlushRetirement();
        private int localBackedgePending;
        private bool localBackedgeIdempotent;
        internal void SetLocalJmpBackedge(int offset, int target, bool precise, int loopCycles, int labelPending = 0,
            bool idempotent = false)
        {
            localBackedgeIdempotent = idempotent && !precise && loopCycles > 0;
            localBackedgePending = labelPending;
            localBackedgeOffset = offset;
            localBackedgeTarget = target;
            localBackedgePrecise = precise;
            localBackedgeCycles = loopCycles;
        }
        private void EmitLocalJmpBackedgeOrLink()
        {
            if (localBackedgeOffset < 0)
            {
                EmitNativeLink();
                return;
            }
            // Hardware-loop retirement may redirect the architectural PC.
            // A local native edge is legal only when that PC still equals
            // the compile-time branch target; otherwise enter the existing
            // native link, which will honor the hardware-loop destination.
            Cmp16ImmMemory(13, JITx86_DSP.OffsetGlobalIndex, localBackedgeTarget);
            int redirected = Jcc(5); // JNE: hardware loop changed destination
            Load64(0, 13, JITx86_DSP.OffsetCycles);
            if (!localBackedgePrecise)
            {
                // All DSP instructions, regardless of encoded word width,
                // retire exactly one guest clock. Account for the backedge
                // segment, not unrelated instructions earlier in the head.
                if (localBackedgeCycles <= 127)
                    AddImm(0, localBackedgeCycles, true);
                else
                {
                    Bytes(0x48, 0x05); // ADD RAX, imm32
                    Dword(localBackedgeCycles);
                }
            }
            Cmp64Memory(0, 3, JITx86_DSP.OffsetSliceEnd);
            int exhausted = Jcc(localBackedgePrecise ? 3 : 7); // JAE / JA
            int allRetired = -1;
            if (localBackedgeIdempotent)
            {
                // The loop's iteration is idempotent (see IdempotentLoop): it
                // reads only registers it does not write and unchanged data
                // RAM, and has no side effect. Every further iteration that
                // fits the slice therefore repeats this one exactly; retire
                // all of them, floor((SliceEnd - Cycles) / L) * L clocks, and
                // leave as the last of them would (no budget left for another).
                Load64(2, 3, JITx86_DSP.OffsetSliceEnd);
                RegMemory(0x2B, 2, 13, JITx86_DSP.OffsetCycles, true);  // rdx = SliceEnd - Cycles
                Bytes(0x48, 0x89, 0xd0);                                // mov rax,rdx
                Bytes(0x31, 0xd2);                                      // xor edx,edx
                Byte(0xb9); Dword(localBackedgeCycles);                 // mov ecx,L
                Bytes(0x48, 0xf7, 0xf1);                                // div rcx: rax = iterations
                Bytes(0x48, 0x69, 0xc0); Dword(localBackedgeCycles);    // imul rax,rax,L
                MemoryReg(0x01, 13, JITx86_DSP.OffsetCycles, 0, true);  // add [cycles],rax
                allRetired = Jmp();
            }
            // The label's code retires the instructions fused before it in the
            // straight-line order at its next flush; this iteration did not
            // execute them again, so take them back first.
            if (localBackedgePending != 0)
            {
                Rex(true, 0, 0, 13); Byte(0x81); MemoryModrm(5, 13, JITx86_DSP.OffsetCycles); Dword(localBackedgePending);
            }
            int direct = Jmp();
            Patch(direct, localBackedgeOffset);
            int link = Length;
            Patch(exhausted, link);
            Patch(redirected, link);
            if (allRetired >= 0) Patch(allRetired, link);
            EmitNativeLink();
        }

        // Fast and guarded variants: before every checkpoint instruction the
        // next `cycles` instructions must fit the slice; otherwise this head
        // continues in its precise variant at the same instruction (the
        // compiler patches the returned JA), which stops exactly at the slice
        // end. Pending retirement and lazy status are committed first.
        internal int EmitBudgetCheckpoint(int cycles)
        {
            MaterializeLazyFlags();
            FlushRetirement();
            Load64(0, 13, JITx86_DSP.OffsetCycles);
            AddImm(0, cycles, true);
            Cmp64Memory(0, 3, JITx86_DSP.OffsetSliceEnd);
            return Jcc(7);                                      // JA: precise variant
        }

        // A guarded prefix can join the already-emitted checked body at its
        // first non-eligible instruction. Commit all fused cycles and the
        // linear guest PC before transferring to that existing suffix. The
        // caller patches the JMP after concatenating the independently
        // encoded native segments (no second instruction body or CALL).
        internal int EmitGuardedPrefixExit()
        {
            MaterializeLazyFlags();
            FlushRetirement();
            return Jmp();
        }

        private void FlushRetirement()
        {
            if (deferredRetirement == 0) return;
            Add64ImmediateMemory(13, JITx86_DSP.OffsetCycles, deferredRetirement);
            Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, deferredSuccessor);
            deferredRetirement = 0;
        }

        private static bool CanDeferRetirement(ref ICacheEntry op, bool inlineStaticTarget)
        {
            if (inlineStaticTarget) return false;
            if (op.ExtIndex != 0)
            {
                // Extension register/memory work: DSP device handlers observe
                // neither the DSP PC nor its cycle count, and a device access
                // is acted on at the next boundary, which retires first.
                if (op.ExtReg0 is >= 12 and <= 15 || op.ExtReg1 is >= 12 and <= 15) return false;
                ICacheEntry primary = op;
                primary.ExtIndex = 0;
                return primary.Index is O.ASM_NOP or O.ASM_NX || CanDeferRetirement(ref primary, false);
            }
            // Register-indirect data-bus loads/stores (same reasoning).
            if (op.Index is O.ASM_LRS or O.ASM_LRR or O.ASM_LRRD or O.ASM_LRRI or O.ASM_LRRN or
                O.ASM_SRS or O.ASM_SRSH or O.ASM_SRR or O.ASM_SRRD or O.ASM_SRRI or O.ASM_SRRN)
                return op.Reg0 is not (12 or 13 or 14 or 15) && op.Reg0 != DSP.SR;
            // Constant-address DRAM operations cannot fault, touch instruction
            // RAM, or change host-control state. Decode and register targets
            // are fixed before emission, so they can join fused retirement.
            if (op.Index is O.ASM_LR or O.ASM_SR or O.ASM_SI)
            {
                int address = (int)(op.Index == O.ASM_SI ? op.Reg2 : op.Immediate);
                if ((uint)address >= 0x1000) return false;
                if (op.Index != O.ASM_SI && op.Reg0 is >= 12 and <= 15) return false;
                return op.Index != O.ASM_LR || op.Reg0 != DSP.SR;
            }
            // Direct decoded register access is safe unless its source or
            // destination is a stack register or SR IRQ-enable field.
            if (op.Index is O.ASM_LRI or O.ASM_LRIS)
                return op.Reg0 is not (12 or 13 or 14 or 15) && op.Reg0 != DSP.SR;
            if (op.Index == O.ASM_MRR)
                return op.Reg0 is not (12 or 13 or 14 or 15) && op.Reg0 != DSP.SR &&
                    op.Reg1 is not (12 or 13 or 14 or 15);
            if (op.Index is O.ASM_SBSET or O.ASM_SBCLR)
                return (op.Reg0 & 0x0A00) == 0;
            if (op.Index is
                O.ASM_M0 or O.ASM_M2 or O.ASM_SET15 or O.ASM_CLR15 or
                O.ASM_SET16 or O.ASM_SET40 or O.ASM_CLRP or O.ASM_CLR or
                O.ASM_ANDF or O.ASM_ANDCF or
                O.ASM_ADDARN or O.ASM_SUBARN or O.ASM_IAR or O.ASM_DAR or
                O.ASM_NOT or O.ASM_ANDI or O.ASM_ORI or O.ASM_XORI or
                O.ASM_ANDR or O.ASM_ORR or O.ASM_XORR or
                O.ASM_ANDC or O.ASM_ORC or O.ASM_XORC)
                return true;
            // Every other allowed opcode is register-only arithmetic and
            // has no intermediate guest-visible exception/interrupt boundary.
            return op.Index is
                O.ASM_NOP or O.ASM_NX or
                O.ASM_ADD or O.ASM_ADDAX or O.ASM_ADDAXL or O.ASM_ADDI or O.ASM_ADDIS or O.ASM_ADDR or
                O.ASM_SUB or O.ASM_SUBAX or O.ASM_SUBR or O.ASM_INC or O.ASM_INCM or
                O.ASM_DEC or O.ASM_DECM or O.ASM_CMP or O.ASM_CMPAXH or O.ASM_CMPI or O.ASM_CMPIS or
                O.ASM_ADDP or O.ASM_SUBP or O.ASM_MOV or O.ASM_MOVAX or O.ASM_MOVR or
                O.ASM_TSTAXH or O.ASM_TST or O.ASM_MOVP or O.ASM_MOVNP or O.ASM_MOVPZ or
                O.ASM_TSTPROD or O.ASM_ADDPAXZ or O.ASM_NEG or O.ASM_ABS or O.ASM_CLRL or
                O.ASM_LSL or O.ASM_ASL or O.ASM_LSR or O.ASM_ASR or
                O.ASM_LSL16 or O.ASM_LSR16 or O.ASM_ASR16 or
                O.ASM_LSRN or O.ASM_ASRN or O.ASM_LSRNR or O.ASM_ASRNR or
                O.ASM_LSRNRX or O.ASM_ASRNRX or
                O.ASM_MUL or O.ASM_MULAXH or O.ASM_MULC or O.ASM_MULX or
                O.ASM_MADD or O.ASM_MADDC or O.ASM_MADDX or
                O.ASM_MSUB or O.ASM_MSUBC or O.ASM_MSUBX or
                O.ASM_MULAC or O.ASM_MULMV or O.ASM_MULMVZ or
                O.ASM_MULXAC or O.ASM_MULXMV or O.ASM_MULXMVZ or
                O.ASM_MULCAC or O.ASM_MULCMV or O.ASM_MULCMVZ;
        }

        // The code body is fully native. There is one uninterrupted x64 frame
        // across head transitions; no managed block runner and no opcode
        // interpreter fallback is reachable from this path.
        internal bool EmitDSPInstruction(ref ICacheEntry op, ushort pc, int index, int backing, bool wholeBlockFits, bool observePreviousInstruction, bool conditionalMemoryBoundary, bool firstInstruction, bool inlineStaticTarget, out bool terminal)
        {
            terminal = false;
            // No loop event can occur at this boundary when its last fetched
            // word is no possible loop end: nothing observes PC/cycles before
            // the next flush.
            bool loopCheck = !OmitHardwareLoopChecks && LoopEndPossible(unchecked((ushort)(pc + op.Width - 1)));
            // A conditional hardware event exits to the selector before the
            // next opcode. Its RAM fall-through cannot change cached values.
            if (observePreviousInstruction && !conditionalMemoryBoundary) cachedAccumulators = 0;
            bool defer = AggregateRetirement && !loopCheck &&
                CanDeferRetirement(ref op, inlineStaticTarget);
            // NEG and ADDPAXZ add further SR bits after the common status.
            bool overwritten = NextOverwritesFlags && !loopCheck && op.Index is not (O.ASM_NEG or O.ASM_ADDPAXZ);
            // L/LN to AC.m in an unknown mode commits through R8/R9.
            bool commitClobbers = (op.ExtIndex is E.ASM_L or E.ASM_LN) && (op.ExtReg0 & 31) >= 30 &&
                !KnownMode(0x4000, out _);
            flagsDead = overwritten && !FlagsEventLazy;
            flagsLazy = overwritten && FlagsEventLazy && !commitClobbers;
            // NEG and ADDPAXZ read the status they just computed.
            lazyStatus = LazyStatusOk && LazyStatusHooks && op.Index is not (O.ASM_NEG or O.ASM_ADDPAXZ);
            statusCurrent = false;
            if (!defer) FlushRetirement();
            // A second instruction begins at the current guest PC only when
            // budget, DSP halt, interrupts and any code writes all permit it.
            EmitBoundary(wholeBlockFits, observePreviousInstruction, conditionalMemoryBoundary, firstInstruction);
            bool emitted = op.ExtIndex == 0 || EmitParallel(ref op);
            if (!emitted || !EmitPrimary(ref op, pc, out terminal)) return false;
            if (op.ExtIndex != 0) EmitParallelCommit(ref op);
            TrackMode(ref op);
            flagsDead = flagsLazy = lazyStatus = false;
            // Same-bank unconditional JMP/CALL target was selected by the
            // compiler; the emitted branch already set the true guest PC.
            // It falls into the next compiled opcode instead of a chain exit.
            if (inlineStaticTarget) terminal = false;
            // DSP instructions each consume one native DSP clock, including
            // width=2 instructions and conditional branches not taken.
            if (defer)
            {
                deferredRetirement++;
                deferredSuccessor = index + op.Width;
                // The entry guard proves the DSP loop endpoint cannot occur
                // in this run; no exception or externally visible event is
                // possible before its fused retirement.
                return true;
            }
            Inc64Memory(13, JITx86_DSP.OffsetCycles);
            // A branch emitter may already have installed the actual target.
            // Linear successor is indexed in 16-bit words, not bytes.
            if (!terminal && !inlineStaticTarget)
                Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, index + op.Width);
            // A loop uses the last *fetched* word, including any immediate.
            EmitLoopBoundary((ushort)(pc + op.Width - 1));
            if (terminal)
            {
                if (op.Index == O.ASM_JMP && op.Flags == 15 && op.ExtIndex == 0)
                    EmitLocalJmpBackedgeOrLink();
                else
                    EmitNativeLink();
            }
            return true;
        }

        private void EmitBoundary(bool wholeBlockFits, bool observePreviousInstruction, bool conditionalMemoryBoundary, bool firstInstruction)
        {
            // The dispatcher selects the physical head and each preceding
            // native instruction publishes its linear successor BEFORE loop
            // evaluation. This PC is already current on entry, including a
            // chain return after a branch or DSP exception.
            // The fast version of this head is selected ONLY when the native
            // chain has enough DSP cycles to retire its full instruction count.
            // The precise version retains the per-instruction budget guards.
            // The selector has already checked the first instruction against
            // the precise slice deadline. In a short block, subsequent guest
            // instructions still check that deadline individually.
            if (lazyFlagsCarry >= 0 && (!wholeBlockFits || !observePreviousInstruction || !conditionalMemoryBoundary))
                MaterializeLazyFlags();
            if (!wholeBlockFits && !firstInstruction)
            {
                Load64(0, 13, JITx86_DSP.OffsetCycles);
                Cmp64Memory(0, 3, JITx86_DSP.OffsetSliceEnd);
                EmitNativeLinkIf(3); // JAE: precise slice is exhausted
            }
            // Single-threaded native blocks cannot receive a DSP control,
            // interrupt-mask, pending-exception or IRAM modification between
            // two instructions unless the previous guest instruction could
            // modify one. The chain selector already checks the first word.
            // A pure predecessor therefore needs no duplicate state check.
            // Do not skip the short-slice deadline check above.
            if (!observePreviousInstruction) return;

            // Ordinary RAM/DROM accesses cannot create an interrupt or halt
            // boundary. Only a hardware-mapped access sets this event byte.
            // Re-enter the existing native chain on that uncommon path; the
            // chain already handles interrupts, invalidated source, and exact
            // PC/cycle state. This emits NO CALL or continuation shim and
            // executes only CMP+JE for the usual RAM read/write.
            if (conditionalMemoryBoundary)
            {
                // The event path retires the pending instructions (the
                // fall-through keeps them pending) through the head's one
                // shared event exit: EAX = successor << 16 | pending.
                Cmp8ZeroMemory(3, JITx86_DSP.OffsetMemoryHardwareEvent);
                int hardwareEvent = Jcc(5);
                int pending = deferredRetirement, successor = deferredSuccessor;
                eventExits.Add((hardwareEvent, pending, successor, lazyFlagsCarry));
                lazyFlagsCarry = -1;
                return;
            }
            // The observer may link without retiring: nothing pending.
            FlushRetirement();
            EmitBoundaryCheck();
        }

        // Instruction-boundary observation, inline: HALT, an enabled external
        // IRQ, an enabled pending exception or invalidated code of this head
        // take this head's link (the chain then services them); otherwise
        // execution continues. Inline, not a shared routine: its return
        // through one indirect jump for every caller was mispredicted.
        // Clobbers EAX.
        private void EmitBoundaryCheck()
        {
            MaterializeLazyFlags();
            Load32(0, 15, HWController.DSPInterface.CONTROL * 4);
            TestImm(0, 4);
            nativeLinkFixups.Add(Jcc(5));                       // HALT
            TestImm(0, 2);
            int noExternal = Jcc(4);
            Test16ImmMemory(12, DSP.SR * 2, 0x800);
            nativeLinkFixups.Add(Jcc(5));                       // external IRQ enabled
            Patch(noExternal, Length);
            Cmp32ZeroMemory(13, JITx86_DSP.OffsetPendingExceptions);
            int noPending = Jcc(4);
            Test16ImmMemory(12, DSP.SR * 2, 0x200);
            nativeLinkFixups.Add(Jcc(5));                       // exception enabled
            Patch(noPending, Length);
            Cmp8ZeroMemory(3, JITx86_DSP.OffsetActiveCodeInvalidated);
            nativeLinkFixups.Add(Jcc(5));                       // code invalidated
        }

        // Hardware-loop endpoints are uncommon relative to ordinary DSP
        // instructions. The hot native path uses ONE compare and ONE short
        // branch. A matching endpoint calls a single cold stub at the end of
        // the compiled head. The CALL return address identifies the exact
        // following native instruction without per-op continuation storage.
        // No managed call, interpreter, cycle scaling, or second chain frame.
        private readonly List<int> coldLoopCalls = new();
        private readonly List<int> nativeLinkFixups = new();
        private readonly List<(int Jump, int Pending, int Successor, int LazyCarry)> eventExits = new();
        // Per-site stubs and the shared hardware-event exit of this head.
        private void FinalizeEventExits()
        {
            if (eventExits.Count == 0) return;
            List<int> retire = new(), plain = new();
            foreach (var (jump, pending, successor, lazyCarry) in eventExits)
            {
                if (pending == 0 && lazyCarry < 0) { plain.Add(jump); continue; }
                Patch(jump, Length);
                if (lazyCarry >= 0) EmitAccumulatorStatus(lazyCarry);
                if (pending == 0) { plain.Add(Jmp()); continue; }
                Mov32Imm(0, (successor << 16) | pending);
                retire.Add(Jmp());
            }
            eventExits.Clear();
            if (retire.Count != 0)
            {
                foreach (int jump in retire) Patch(jump, Length);
                Mov32(1, 0); AndImm(1, 0xFFFF);
                Rex(true, 1, 0, 13); Byte(0x01); MemoryModrm(1, 13, JITx86_DSP.OffsetCycles); // add [cycles],rcx
                ShrImm(0, 16);
                Store16(13, JITx86_DSP.OffsetGlobalIndex, 0);
            }
            foreach (int jump in plain) Patch(jump, Length);
            Store8Imm(3, JITx86_DSP.OffsetMemoryHardwareEvent, 0);
            nativeLinkFixups.Add(Jmp());
        }

        internal void EmitNativeLink()
        {
            MaterializeLazyFlags();
            FlushRetirement();
            nativeLinkFixups.Add(Jmp());
        }
        private void EmitNativeLinkIf(int condition)
        {
            MaterializeLazyFlags();
            nativeLinkFixups.Add(Jcc(condition));
        }
        // Any path other than the next boundary's event exit: status now.
        private void MaterializeLazyFlags()
        {
            if (lazyFlagsCarry < 0) return;
            int carry = lazyFlagsCarry;
            lazyFlagsCarry = -1;
            // Some callers emit this on one path only (a link exit): it adds
            // no compile-time knowledge of SR for the code that follows.
            bool current = statusCurrent;
            EmitAccumulatorStatus(carry);
            statusCurrent = current;
        }

        // A taken conditional DSP branch retires exactly one guest clock.
        // Its loop-end processing follows the same cold path as other opcodes.
        private void EmitRetireTakenBranch(ushort pc, int width)
        {
            Inc64Memory(13, JITx86_DSP.OffsetCycles);
            EmitLoopBoundary((ushort)(pc + width - 1));
            EmitLocalJmpBackedgeOrLink();
        }

        // Loop-specialized head: the body [head..E] was emitted without loop
        // checks (the entry guard proved ST2 == E, ST0 == head). This is the
        // exact per-instruction loop-end logic of the instruction ending at E,
        // with a native back-edge instead of a trip through the dispatcher.
        internal void EmitInlineLoopEnd(ushort end, int headIndex, int bodyCycles, int bodyStart)
        {
            FlushRetirement();
            List<int> noEvent = new();
            Cmp16ImmMemory(12, 14 * 2, end);
            noEvent.Add(Jcc(5));                                // ST2 changed: no event here
            Cmp16ImmMemory(12, 15 * 2, 0);
            noEvent.Add(Jcc(4));                                // count zero
            Load64(8, 3, JITx86_DSP.OffsetStackDepth);
            Load8(1, 8, 2); Test32(1, 1); noEvent.Add(Jcc(4));
            Load8(1, 8, 3); Test32(1, 1); noEvent.Add(Jcc(4));
            Load8(1, 8, 0); Test32(1, 1);
            int hasStack = Jcc(5);
            Store32Imm(3, JITx86_DSP.OffsetError, DSP.StackFault);
            EmitNativeLink();
            Patch(hasStack, Length);
            Load16(0, 12, 15 * 2);
            SubImm(0, 1);
            StoreReg16(15, 0);
            Test32(0, 0);
            int loopDone = Jcc(4);
            // Next iteration: PC = ST0.
            Load16(0, 12, 12 * 2);
            CmpImm(0, unchecked((ushort)(headIndex + (backingBase))));
            int otherStart = Jcc(5);
            Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, headIndex);
            Load64(0, 13, JITx86_DSP.OffsetCycles);
            AddImm(0, bodyCycles, true);
            Cmp64Memory(0, 3, JITx86_DSP.OffsetSliceEnd);
            int exhausted = Jcc(7);                             // JA: slice cannot hold the body
            // Interrupts, HALT and code invalidation, exactly as the chain checks.
            EmitBoundaryCheck();
            int back = Jmp(); Patch(back, bodyStart);
            Patch(exhausted, Length);
            EmitNativeLink();                                   // PC = loop start (set above)
            Patch(otherStart, Length);
            EmitDynamicTarget(0);
            EmitNativeLink();
            Patch(loopDone, Length);
            // Loop finished: pop ST0/ST2/ST3 exactly as the shared unwind does,
            // then apply any enclosing loop that ends on the same word.
            Load8(1, 8, 0);
            SubImm(1, 1);
            Store8(8, 0, 1);
            Mov32(2, 1); ShlImm(2, 1);
            Mov64(9, 5); Add64(9, 2);
            Load16(0, 9, 0); StoreReg16(12, 0);
            Load8(1, 8, 2);
            SubImm(1, 1); Store8(8, 2, 1);
            Mov32(2, 1); ShlImm(2, 1); AddImm(2, 16 * 2);
            Mov64(9, 5); Add64(9, 2);
            Load16(0, 9, 0); StoreReg16(14, 0);
            Load8(1, 8, 3);
            SubImm(1, 1); Store8(8, 3, 1);
            Mov32(2, 1); ShlImm(2, 1); AddImm(2, 24 * 2);
            Mov64(9, 5); Add64(9, 2);
            Load16(0, 9, 0); StoreReg16(15, 0);
            bool omit = OmitHardwareLoopChecks;
            OmitHardwareLoopChecks = false;
            EmitLoopBoundary(end);
            OmitHardwareLoopChecks = omit;
            foreach (int edge in noEvent) Patch(edge, Length);
            EmitNativeLink();                                   // PC = word after E
        }
        // 0 for IRAM heads, 0x8000 for IROM heads (set by the compiler).
        internal int backingBase;

        private void EmitLoopBoundary(ushort lastFetchedWord)
        {
            if (OmitHardwareLoopChecks || !LoopEndPossible(lastFetchedWord)) return;
            Cmp16ImmMemory(12, 14 * 2, lastFetchedWord);
            Bytes(0x75, 12); // JNE +12: skip the cold jump on every non-endpoint.
            // RAX = the native continuation; a JMP, not a CALL: an unmatched
            // CALL would leave the return-address predictor out of step.
            Bytes(0x48, 0x8D, 0x05); int continuation = Length; Dword(0); // lea rax,[rip+continuation]
            Byte(0xE9);
            coldLoopCalls.Add(Length);
            Dword(0); // JMP rel32, patched to this head's single cold stub.
            Patch(continuation, Length);
        }

        internal void FinalizeNativeLinks()
        {
            // The final guest instruction terminates through this one native
            // chain link; ordinary flow must never fall through into cold code.
            statusCurrent = false;
            FinalizeEventExits();
            statusCurrent = false;
            int linkEntry = Length;
            foreach (int fixup in nativeLinkFixups) Patch(fixup, linkEntry);
            nativeLinkFixups.Clear();
            EmitCachedLink();

            if (coldLoopCalls.Count != 0)
            {
                int cold = Length;
                foreach (int call in coldLoopCalls) Patch(call, cold);
                coldLoopCalls.Clear();
                // The cold loop jump carries its native continuation in RAX.
                Store64(3, JITx86_DSP.OffsetColdContinuation, 0);
                Load16(0, 12, 14 * 2);
                Store32(3, JITx86_DSP.OffsetColdValue, 0);
                Mov64Imm(0, (long)JITx86_DSP.LoopUnwind);
                JmpReg(0);
            }
            // All data-RAM memory ops share just two cold translated/MMIO
            // sequences; the ordinary loads and stores never enter these.
            FinalizeColdDSPMemory();
            EmitSharedStackFault();
            foreach (int fixup in nativeLinkFixups) Patch(fixup, linkEntry);
            nativeLinkFixups.Clear();
            FinalizeLazyStatus();
        }

        // This block's link: its exit cell names the head it last linked to.
        // When the successor is that head and the chain link's checks pass
        // (no error, HALT, external IRQ or pending exception, cycles left;
        // the head still compiled), enter it exactly as the dispatcher does,
        // through this block's own jump. Anything else takes the chain link
        // with R11 = the cell, and the dispatcher records its head there.
        private void EmitCachedLink()
        {
            nint cell = JITx86_DSP.AllocateLinkCell();
            List<int> miss = new();
            Load16(0, 13, JITx86_DSP.OffsetGlobalIndex);
            Load32(1, 13, JITx86_DSP.OffsetBackingIndex);
            ShlImm(1, 16);
            Or32(0, 1);                                         // key
            Mov64Imm(11, cell);
            RegMemory(0x3B, 0, 11, 8);                          // cmp eax,[cell.key]
            miss.Add(Jcc(5));
            Cmp32ZeroMemory(3, JITx86_DSP.OffsetError);
            miss.Add(Jcc(5));
            Load32(1, 15, HWController.DSPInterface.CONTROL * 4);
            TestImm(1, 6);                                      // HALT or external IRQ
            miss.Add(Jcc(5));
            Cmp32ZeroMemory(13, JITx86_DSP.OffsetPendingExceptions);
            miss.Add(Jcc(5));
            Load64(10, 11, 0);                                  // ICacheEntry*
            Cmp8ZeroMemory(10, 64);                             // compiled
            miss.Add(Jcc(4));
            Cmp8ZeroMemory(10, 65);                             // head
            miss.Add(Jcc(4));
            Load64(0, 10, 56);                                  // native entry
            Test64(0);
            miss.Add(Jcc(4));
            Load64(8, 3, JITx86_DSP.OffsetSliceEnd);
            Load64(9, 13, JITx86_DSP.OffsetCycles);
            Cmp64(9, 8);
            miss.Add(Jcc(3));                                   // JAE: slice done
            Sub64(8, 9);
            Load32(2, 10, 80);                                  // nativeCount
            Cmp64(8, 2);
            int enoughCycles = Jcc(3);
            Load32(2, 10, 84);                                  // precise variant
            Add64(0, 2);
            Patch(enoughCycles, Length);
            Load32(1, 13, JITx86_DSP.OffsetBackingIndex);
            Store32(3, JITx86_DSP.OffsetActiveBacking, 1);
            Load16(1, 13, JITx86_DSP.OffsetGlobalIndex);
            Store32(3, JITx86_DSP.OffsetActiveHead, 1);
            Store8Imm(3, JITx86_DSP.OffsetActiveCodeInvalidated, 0);
            Store64(3, JITx86_DSP.OffsetActiveCacheEntry, 10);
            JmpReg(0);
            foreach (int edge in miss) Patch(edge, Length);
            Mov64Imm(0, (long)JITx86_DSP.ChainLinkCell);
            JmpReg(0);
        }

        // Shared cold branch inside the chain's existing x64 frame, never a
        // managed instruction callback. All active-end checks use the last
        // fetched guest word, including an immediate second word.
        internal void EmitSharedHardwareLoopUnwind(int linkEntry)
        {
            int check = Length;
            Load16(0, 12, 14 * 2);
            Load32(1, 3, JITx86_DSP.OffsetColdValue);
            Cmp32(0, 1);
            int differentEnd = Jcc(5);
            Cmp16ImmMemory(12, 15 * 2, 0);
            int countZero = Jcc(4);
            Load64(0, 3, JITx86_DSP.OffsetStackDepth);
            Load8(1, 0, 2); Test32(1, 1);
            int emptyStack2 = Jcc(4);
            Load8(1, 0, 3); Test32(1, 1);
            int emptyStack3 = Jcc(4);
            EmitHardwareLoopLastWord();
            int checkNext = Jmp(); Patch(checkNext, check);

            int resume = Length;
            Patch(differentEnd, resume);
            Patch(countZero, resume);
            Patch(emptyStack2, resume);
            Patch(emptyStack3, resume);
            Load64(0, 3, JITx86_DSP.OffsetColdContinuation);
            JmpReg(0);

            // Loop completion and faults always take the normal native link,
            // clearing active ownership before re-entering the dispatcher.
            foreach (int fixup in nativeLinkFixups) Patch(fixup, linkEntry);
            nativeLinkFixups.Clear();
        }

        private void EmitHardwareLoopLastWord()
        {
            // If ST0 is empty while an active loop wants a return, the DSP
            // interpreter returns -3; no native path may silently pop it.
            Load64(8, 3, JITx86_DSP.OffsetStackDepth);
            Load8(1, 8, 0);
            Test32(1, 1);
            int hasStack = Jcc(5);
            Store32Imm(3, JITx86_DSP.OffsetError, DSP.StackFault);
            EmitNativeLink();
            Patch(hasStack, Length);
            Load16(0, 12, 15 * 2);
            SubImm(0, 1);
            StoreReg16(15, 0);
            Test32(0, 0);
            int loopDone = Jcc(4);
            Load16(0, 12, 12 * 2);
            EmitDynamicTarget(0);
            EmitNativeLink();
            Patch(loopDone, Length);
            // Restore ST0, ST2, ST3 in the same order as DSP.RunX.
            // Their depths are byte counters, and backing words are ushort.
            Load8(1, 8, 0);
            SubImm(1, 1);
            Store8(8, 0, 1);
            Mov32(2, 1); ShlImm(2, 1);
            Mov64(9, 5); Add64(9, 2);
            Load16(0, 9, 0); StoreReg16(12, 0);
            Load8(1, 8, 2);
            SubImm(1, 1); Store8(8, 2, 1);
            Mov32(2, 1); ShlImm(2, 1); AddImm(2, 16 * 2);
            Mov64(9, 5); Add64(9, 2);
            Load16(0, 9, 0); StoreReg16(14, 0);
            Load8(1, 8, 3);
            SubImm(1, 1); Store8(8, 3, 1);
            Mov32(2, 1); ShlImm(2, 1); AddImm(2, 24 * 2);
            Mov64(9, 5); Add64(9, 2);
            Load16(0, 9, 0); StoreReg16(15, 0);
        }

        // A DSP branch target selects IRAM/IROM directly. An unmapped address
        // is left marked backing=-1; the next selector returns explicit -2.
        // PC (16-bit, in targetReg) -> backing, base and word index through the
        // per-region target map. Clobbers ECX, EDX, R8.
        private void EmitDynamicTarget(int targetReg, bool word16 = false)
        {
            if (targetReg != 2) Mov32(2, targetReg);
            if (!word16) AndImm(2, 0xFFFF);
            Mov32(1, 2);
            ShrImm(1, 12);
            Bytes(0x44, 0x8b, 0x84, 0xcb); Dword(JITx86_DSP.OffsetTargetMap);      // r8d = backing
            Store32(13, JITx86_DSP.OffsetBackingIndex, 8);
            Bytes(0x44, 0x8b, 0x84, 0xcb); Dword(JITx86_DSP.OffsetTargetMap + 4);  // r8d = base
            Store16(13, JITx86_DSP.OffsetBaseAddress, 8);
            Sub32(2, 8);
            Store16(13, JITx86_DSP.OffsetGlobalIndex, 2);
        }

        private bool EmitPrimary(ref ICacheEntry op, ushort pc, out bool terminal)
        {
            terminal = false;
            return EmitPrimaryInteger(ref op, pc, out terminal) ||
                EmitPrimaryMemory(ref op, pc, out terminal) ||
                EmitPrimaryBranches(ref op, pc, out terminal) ||
                EmitPrimaryMultiply(ref op, pc, out terminal) ||
                EmitPrimaryProduct(ref op, pc, out terminal) ||
                EmitPrimaryVariableShift(ref op, pc, out terminal);
        }
        private bool EmitParallel(ref ICacheEntry op) => EmitParallelOperation(ref op);

        // Every extension stages a compile-time fixed number of writes except
        // L/LN targeting AC.m. Only that variant can stage either two or four
        // writes according to the SR mode bit. Do not run four ExtCount checks
        // on each native instruction when the decoded extension fixes the count.
        private void EmitParallelCommit(ref ICacheEntry op)
        {
            uint primaryWriteMask = op.PrimaryWriteMask;
            int writes = op.ExtIndex switch
            {
                E.ASM_DR or E.ASM_IR or E.ASM_NR or E.ASM_MV or E.ASM_S or E.ASM_SN => 1,
                E.ASM_L or E.ASM_LN => (op.ExtReg0 & 31) >= 30 ? 4 : 2,
                E.ASM_LS or E.ASM_SL or E.ASM_LSN or E.ASM_SLN or
                E.ASM_LSM or E.ASM_SLM or E.ASM_LSNM or E.ASM_SLNM => 3,
                E.ASM_LDAX or E.ASM_LDAXN or E.ASM_LDAXM or E.ASM_LDAXNM or
                E.ASM_LD or E.ASM_LDN or E.ASM_LDM or E.ASM_LDNM => 4,
                _ => 4
            };
            bool accumulatorLoad = (op.ExtIndex is E.ASM_L or E.ASM_LN) && (op.ExtReg0 & 31) >= 30;
            bool modeKnown = KnownMode(0x4000, out bool extended);
            bool variableCount = accumulatorLoad && !modeKnown;
            if (variableCount) cachedAccumulators = 0;
            if (accumulatorLoad && modeKnown) writes = extended ? 4 : 2;
            for (int slot = 0; slot < writes; slot++)
            {
                int absent = -1;
                if (variableCount && slot >= 2)
                {
                    Load32(1, 3, JITx86_DSP.OffsetExtCount);
                    CmpImm(1, slot + 1);
                    absent = Jcc(2); // JB: only these L/LN writes have conditional slots.
                }

                // Every other extension destination is known by FetchRegs at
                // compilation. The DSP write bus does not re-decode the target
                // register at runtime. Keep the dynamic path for L/LN writing
                // AC.m in mode 40, whose second slot differs in mode 16.
                if (!variableCount)
                {
                    int destination = op.ExtIndex switch
                    {
                        E.ASM_DR or E.ASM_IR or E.ASM_NR or E.ASM_S or E.ASM_SN => Register(op.ExtReg2),
                        E.ASM_MV => Register(op.ExtReg0),
                        E.ASM_L or E.ASM_LN => slot == 0 ? Register(op.ExtReg0) :
                            accumulatorLoad && extended && slot < 3 ? Register(op.ExtReg0) - (slot == 1 ? 14 : 2) :
                            Register(op.ExtReg2),
                        E.ASM_LS or E.ASM_SL or E.ASM_LSN or E.ASM_SLN or
                        E.ASM_LSM or E.ASM_SLM or E.ASM_LSNM or E.ASM_SLNM =>
                            slot == 0 ? Register(op.ExtReg0) : slot == 1 ? 0 : 3,
                        E.ASM_LDAX or E.ASM_LDAXN or E.ASM_LDAXM or E.ASM_LDAXNM or
                        E.ASM_LD or E.ASM_LDN or E.ASM_LDM or E.ASM_LDNM =>
                            slot == 0 ? Register(op.ExtReg0) : slot == 1 ? Register(op.ExtReg1) :
                            slot == 2 ? Register(op.ExtReg2) : 3,
                        _ => -1
                    };
                    if (destination >= 0)
                    {
                        if ((deferredAddressSlots & (1u << slot)) != 0)
                        {
                            int kind = op.ExtIndex == E.ASM_DR ? 1 :
                                (indexedAddressSlots & (1u << slot)) != 0 ? 2 : 0;
                            StepRegister16(destination, kind, destination + 4);
                            continue;
                        }
                        if ((zeroExtensionSlots & (1u << slot)) != 0)
                        {
                            // A shared write ORs zero into the primary result.
                            if ((primaryWriteMask & (1u << destination)) == 0)
                                GuestWriteImmediate(destination, 0);
                            continue;
                        }
                        Load16(0, 3, JITx86_DSP.OffsetExtWrites + slot * 4);
                        if ((primaryWriteMask & (1u << destination)) != 0)
                        {
                            Or16RegMemory(12, destination * 2, 0);
                            continue;
                        }
                        GuestWrite(destination, 0);
                        continue;
                    }
                }

                // Variable destination for AC.m loads is intentionally kept
                // exact: extension wins unless the primary also writes it,
                // in which case the shared DSP write bus ORs both values.
                Load32(0, 3, JITx86_DSP.OffsetExtWrites + slot * 4);
                Mov32(2, 0); ShrImm(2, 16);
                AndImm(0, 0xFFFF);
                if (primaryWriteMask != 0)
                {
                    Mov32Imm(8, (int)primaryWriteMask);
                    Rex(false, 2, 0, 8);
                    Bytes(0x0F, 0xA3); Modrm(3, 2, 8);
                    int notShared = Jcc(3);
                    Load16Indexed(9, 12, 2, 1);
                    Or32(0, 9);
                    Patch(notShared, Length);
                }
                Store16Indexed(12, 2, 1, 0);
                if (absent >= 0) Patch(absent, Length);
            }
        }
    }
}
