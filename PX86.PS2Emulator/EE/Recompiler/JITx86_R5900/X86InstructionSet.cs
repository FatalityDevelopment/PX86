using PX86;
using static global::PX86.PS2Emulator.EE.EE;


namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
    public delegate bool X86NativeEmitter(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op);
    public delegate void X86NativeVoidEmitter(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op);

    // Generic backend dispatch table.
    // This is intentionally CPU-agnostic: EE/IOP/MIPS64/MIPS16 each register their own
    // op.Index -> skeleton mappings.  The emitted x86 never reads ICacheEntry at runtime;
    // ICacheEntry is compile-time truth only.
    public sealed class X86InstructionSet
    {
        private readonly X86NativeEmitter[] _emitters;
        private readonly X86NativeEmitter[] _macroEmitters;
        public readonly string Name;

        public X86InstructionSet(string name, int tableSize = 4096, int macroTableSize = 256)
        {
            Name = name;
            _emitters = new X86NativeEmitter[tableSize];
            _macroEmitters = new X86NativeEmitter[macroTableSize];
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Set(int opIndex, X86NativeEmitter emitter)
        {
            if ((uint)opIndex >= (uint)_emitters.Length || emitter == null)
                return;

            _emitters[opIndex] = emitter;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Set(int opIndex, X86NativeVoidEmitter emitter)
        {
            if ((uint)opIndex >= (uint)_emitters.Length || emitter == null)
                return;

            _emitters[opIndex] = (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) =>
            {
                emitter(x, p, ref op);
                return true;
            };
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SetMacro(int macroIndex, X86NativeEmitter emitter)
        {
            if ((uint)macroIndex >= (uint)_macroEmitters.Length || emitter == null)
                return;

            // Macro skeleton rule: skeletons consume dispatcher-supplied native references.
            // The dispatch table emits the compile-time-known VU0 base/scalar loads
            // immediately before the macro body.  This keeps the body math-only while
            // avoiding block prologue/stack ABI changes.
            _macroEmitters[macroIndex] = (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) =>
            {
                // Macro setup is block-prologue-owned. Macro bodies consume the preserved
                // VU0 register base in RBP directly, so intermixed EE/COP1 instructions do
                // not force VU reference reloads between macros.
                return emitter(x, p, ref op);
            };
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SetMacro(int macroIndex, X86NativeVoidEmitter emitter)
        {
            if ((uint)macroIndex >= (uint)_macroEmitters.Length || emitter == null)
                return;

            _macroEmitters[macroIndex] = (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) =>
            {
                // Macro setup is block-prologue-owned. Macro bodies consume the preserved
                // VU0 register base in RBP directly, so intermixed EE/COP1 instructions do
                // not force VU reference reloads between macros.
                emitter(x, p, ref op);
                return true;
            };
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool MacroGateRuns(byte gate, bool startsVu0, bool knownIdle) =>
            (!knownIdle || startsVu0) && gate != MacroGateNone;

        // A COP2 macro at instructionIndex whose VU0 gate will not run (VU0 proven idle
        // straight from the previous macro, as TryEmit decides it): the gate is the only
        // thing in a macro that reads COUNT (its sync debt), and every other rare path a
        // macro has carries the pending count, so its retirement can join the batch.
        // Gateless macros (the BC2 branches) are control flow and stay out.
        internal bool MacroCountFree(X64RegPlan p, ref R5900.ICacheEntry op, int instructionIndex)
        {
            if (op.Index != -2 || p.CompileMode != X86CompileMode.Chain)
                return false;
            int macroIndex = op.MacroIndex;
            if ((uint)macroIndex >= (uint)_macroEmitters.Length || _macroEmitters[macroIndex] == null)
                return false;
            byte gate = (uint)macroIndex < (uint)MacroVu0Gate.Length ? MacroVu0Gate[macroIndex] : MacroGateNone;
            // A control register write (FBRST, CMSAR, ...) stays out as well.
            if (gate == MacroGateNone || macroIndex == global::PX86.OpIndexes.ASM_MACRO_CTC2)
                return false;
            bool startsVu0 = macroIndex == global::PX86.OpIndexes.ASM_MACRO_VCALLMS ||
                             macroIndex == global::PX86.OpIndexes.ASM_MACRO_VCALLMSR;
            bool knownIdle = p.Vu0KnownIdle && p.Vu0KnownIdleProducer >= 0 &&
                             p.Vu0KnownIdleProducer == instructionIndex - 1;
            return !MacroGateRuns(gate, startsVu0, knownIdle);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool TryEmit(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            AddressAlignment.Enter(p);
            x.LivePointers = p.LivePointers;
            bool emitted = TryEmitOp(x, p, ref op);
            if (emitted)
                AddressAlignment.Advance(p, ref op);
            return emitted;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private bool TryEmitOp(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int index = op.Index;
            if (index == -2)
            {
                int macroIndex = op.MacroIndex;
                if ((uint)macroIndex >= (uint)_macroEmitters.Length)
                    return false;

                X86NativeEmitter macroEmitter = _macroEmitters[macroIndex];
                if (macroEmitter == null)
                    return false;

                // VU0 macro/micro synchronization must happen BEFORE the transfer/body.
                // This matches the interpreter and PS2 COP2 ordering:
                //   LQC2  : vu0Sync(); then load VF
                //   QMTC2 : vu0Sync(); optional .I wait; then write VF
                //   CTC2  : vu0Sync(); optional .I wait; then write VI/control
                //
                // Do not move write transfers ahead of the sync. Code may issue a non-.I
                // CTC2 to VI1 immediately before VCALLMS; publishing VI1 before SyncX86
                // lets the running microprogram overwrite it again during the catch-up and
                // leaves the following VCALLMS stuck in the VI1 polling loop.
                byte gate = (uint)macroIndex < (uint)MacroVu0Gate.Length ? MacroVu0Gate[macroIndex] : MacroGateNone;
                bool startsVu0 = macroIndex == global::PX86.OpIndexes.ASM_MACRO_VCALLMS ||
                                 macroIndex == global::PX86.OpIndexes.ASM_MACRO_VCALLMSR;
                // Idle is known only straight from the previous macro: anything else in
                // between (an inlined call, the other path of a branch) may have started VU0.
                bool knownIdle = p.Vu0KnownIdle && p.Vu0KnownIdleProducer >= 0 &&
                                 p.Vu0KnownIdleProducer == p.CurrentInstructionIndex - 1;
                bool gateRuns = MacroGateRuns(gate, startsVu0, knownIdle);
                // Clamp knowledge holds only straight from the previous instruction, and a
                // gate may finish a running micro program that rewrites any VF.
                if (gateRuns || p.Vu0ClampProducer < 0 || p.Vu0ClampProducer != p.CurrentInstructionIndex - 1)
                    p.ForgetVu0Lanes();
                p.Vu0ClampProducer = -1;
                // Macros read GPRs from the bank (authoritative: the cache writes through) and
                // never touch R12/RDI; the VU chains a gate calls preserve them. The cache
                // stays valid across a macro; QMFC2/CFC2 drop the GPR they rewrite in the bank.
                bool keepGprCache = p.CompileMode == X86CompileMode.Chain &&
                    p.GprCacheProducer >= 0 && p.GprCacheProducer == p.CurrentInstructionIndex - 1;
                if (!keepGprCache)
                    GprCache.Clear(p);
                p.GprCacheProducer = -1;
                p.FpuNormalizedProducer = -1;
                FpuOperandCache.Clear(p);
                // Sticky bits are only carried to a macro whose gate does not run (safety net).
                if (gateRuns)
                    MacroArithmetic.FlushSticky(x, p);
                if (gateRuns)
                    EmitVu0MacroGate(x, p, ref op, gate, macroIndex);
                // smartV2 VU0 re-enters fast code only after checking what the EE may have
                // written: the VF registers this op can write (VU0.MacroVfWriteMask).
                // Clamped VF copies in XMM9/XMM11 and the previous macro's result in XMM0 hold
                // only straight from that run with no gate (which may run VU0) in between.
                bool slotsStand = !gateRuns && p.CompileMode == X86CompileMode.Chain &&
                                  p.Vu0ClampSlotProducer >= 0 && p.Vu0ClampSlotProducer == p.CurrentInstructionIndex - 1;
                if (!slotsStand)
                {
                    p.Vu0ClampSlotVf[0] = -1;
                    p.Vu0ClampSlotVf[1] = -1;
                    p.Vu0ClampSlotVf[2] = -1;
                }
                p.Vu0ClampSlotProducer = -1;
                bool xmm0Stands = !gateRuns && p.CompileMode == X86CompileMode.Chain &&
                                  p.Vu0Xmm0Producer >= 0 && p.Vu0Xmm0Producer == p.CurrentInstructionIndex - 1;
                p.Vu0Xmm0In = xmm0Stands ? p.Vu0Xmm0Reg : -1;
                p.Vu0Xmm0InLanes = p.Vu0Xmm0Lanes;
                p.Vu0Xmm0InWhole = p.Vu0Xmm0Whole;
                p.Vu0Xmm0Reg = -1;
                p.Vu0Xmm0Producer = -1;
                bool smartNotesStand = !gateRuns && p.Vu0SmartNoteProducer >= 0 &&
                                       p.Vu0SmartNoteProducer == p.CurrentInstructionIndex - 1;
                if (!smartNotesStand)
                {
                    p.Vu0SmartNotedVf = 0;
                    p.Vu0SmartParkCleared = false;
                }
                p.Vu0SmartNoteProducer = -1;
                if (Vu0RunsSmartV2)
                {
                    // An FMAC result of a chain block is always in range (MacroArithmetic): its VF
                    // cannot come to hold raw bits.
                    uint vfBits = p.CompileMode == X86CompileMode.Chain && X86BlockBuilder.MacroSupportsFlagStateCache(macroIndex)
                        ? 0u
                        : PX86.PS2Emulator.VU.VU0.VU0.MacroVfWriteMask(macroIndex, op.u32) & ~p.Vu0SmartNotedVf;
                    // Off RBP (VU0's register base) when the run state is within reach of it.
                    long rawDelta = (long)&_ee.VectorUnit0.runState->SmartVfMaybeRaw - (long)NativeVu0Registers;
                    long parkDelta = (long)&_ee.VectorUnit0.runState->ParkRow - (long)NativeVu0Registers;
                    bool near = NativeVu0Registers != 0 &&
                        InNearReach(rawDelta) &&
                        InNearReach(parkDelta);
                    if (vfBits != 0)
                    {
                        p.Vu0SmartNotedVf |= vfBits;
                        if (near)
                            x.OrMem32Imm32(X64Reg.RBP, (int)rawDelta, unchecked((int)vfBits));
                        else
                        {
                            x.MovReg64Imm64(X64Reg.R11, (long)&_ee.VectorUnit0.runState->SmartVfMaybeRaw);
                            x.OrMem32Imm32(X64Reg.R11, 0, unchecked((int)vfBits));
                        }
                    }
                    // A VI it may write ends the park prediction (VU0.MacroMayWriteVi).
                    if (PX86.PS2Emulator.VU.VU0.VU0.MacroMayWriteVi(macroIndex) && !p.Vu0SmartParkCleared)
                    {
                        p.Vu0SmartParkCleared = true;
                        if (near)
                            x.MovMem64Imm32(X64Reg.RBP, (int)parkDelta, 0);
                        else
                        {
                            x.MovReg64Imm64(X64Reg.R11, (long)&_ee.VectorUnit0.runState->ParkRow);
                            x.MovMem64Imm32(X64Reg.R11, 0, 0);
                        }
                    }
                }

                // A clamp-aware emitter sets Vu0ClampProducer; any other leaves it -1,
                // which discards the knowledge for the next instruction.
                bool emitted = macroEmitter(x, p, ref op);
                if (emitted && p.CompileMode == X86CompileMode.Chain)
                {
                    if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_QMFC2 ||
                        macroIndex == global::PX86.OpIndexes.ASM_MACRO_CFC2)
                        GprCache.Drop(p, 1u << (op.Rt & 31));
                    p.GprCacheProducer = p.CurrentInstructionIndex;
                }
                p.Vu0KnownIdle = !startsVu0 && (knownIdle || gate == MacroGateFinish);
                p.Vu0KnownIdleProducer = p.CurrentInstructionIndex;
                // A macro that starts VU0 lets it run before anything after it; a control
                // register write (FBRST, CMSAR, ...) is not assumed to leave VU0 alone either.
                if (emitted && !startsVu0 && macroIndex != global::PX86.OpIndexes.ASM_MACRO_CTC2)
                    p.Vu0SmartNoteProducer = p.CurrentInstructionIndex;
                p.Vu0Xmm0In = -1;
                if (emitted && !startsVu0 && macroIndex != global::PX86.OpIndexes.ASM_MACRO_CTC2 &&
                    p.CompileMode == X86CompileMode.Chain)
                {
                    // A VF this macro writes no longer matches its clamped copy.
                    uint writes = PX86.PS2Emulator.VU.VU0.VU0.MacroVfWriteMask(macroIndex, op.u32);
                    // A macro that says nothing of what it wrote (no FMAC, no move) may have
                    // written raw bits there; what is known of the other registers stands.
                    if (p.Vu0ClampProducer < 0)
                    {
                        p.ForgetVu0Lanes(writes);
                        p.Vu0ClampProducer = p.CurrentInstructionIndex;
                    }
                    for (int sl = 0; sl < p.Vu0ClampSlotVf.Length; sl++)
                        if (p.Vu0ClampSlotVf[sl] >= 0 && (writes & (1u << p.Vu0ClampSlotVf[sl])) != 0)
                            p.Vu0ClampSlotVf[sl] = -1;
                    p.Vu0ClampSlotProducer = p.CurrentInstructionIndex;
                    if (p.Vu0Xmm0Reg >= 0)
                        p.Vu0Xmm0Producer = p.CurrentInstructionIndex;
                }
                else
                {
                    p.Vu0ClampSlotVf[0] = -1;
                    p.Vu0ClampSlotVf[1] = -1;
                    p.Vu0ClampSlotVf[2] = -1;
                    p.Vu0Xmm0Reg = -1;
                }
                if (p.Vu0StickyLanes != 0 && !(emitted && p.Vu0StickyMayCarry))
                    MacroArithmetic.FlushSticky(x, p);
                return emitted;
            }

            if ((uint)index >= (uint)_emitters.Length)
                return false;


            X86NativeEmitter emitter = _emitters[index];
            if (emitter == null)
                return false;

            if (X86BlockBuilder.IsVu0NeutralOp(index))
            {
                // Carry what the previous instruction left proven about VU0 one instruction on.
                int previous = p.CurrentInstructionIndex - 1;
                if (p.Vu0KnownIdle && p.Vu0KnownIdleProducer >= 0 && p.Vu0KnownIdleProducer == previous)
                    p.Vu0KnownIdleProducer = p.CurrentInstructionIndex;
                else
                    p.Vu0KnownIdle = false;
                if (p.Vu0ClampProducer >= 0 && p.Vu0ClampProducer == previous)
                    p.Vu0ClampProducer = p.CurrentInstructionIndex;
                else
                    p.Vu0ClampProducer = -1;
                if (p.Vu0SmartNoteProducer >= 0 && p.Vu0SmartNoteProducer == previous)
                    p.Vu0SmartNoteProducer = p.CurrentInstructionIndex;
                else
                    p.Vu0SmartNoteProducer = -1;
                // Neutral ops leave XMM9/XMM11 alone (COP1, MMI and ALU bodies use XMM0-8).
                if (p.Vu0ClampSlotProducer >= 0 && p.Vu0ClampSlotProducer == previous)
                    p.Vu0ClampSlotProducer = p.CurrentInstructionIndex;
                else
                    p.Vu0ClampSlotProducer = -1;
            }
            else
            {
                p.Vu0KnownIdle = false;
                p.Vu0ClampProducer = -1;
                p.Vu0SmartNoteProducer = -1;
                p.Vu0ClampSlotProducer = -1;
            }
            p.Vu0Xmm0Producer = -1;
            p.Vu0ClampSlotVf[2] = -1; // XMM8 is COP1's here

            // GPR cache: trusted only straight from the previous instruction.
            if (p.GprCacheProducer < 0 || p.GprCacheProducer != p.CurrentInstructionIndex - 1)
                GprCache.Clear(p);
            p.GprCacheProducer = -1;
            p.GprCacheWrittenMask = 0;
            if (p.FpuNormalizedProducer < 0 || p.FpuNormalizedProducer != p.CurrentInstructionIndex - 1)
            {
                p.FpuNormalizedMask = 0;
                p.FAccNormalized = false;
            }
            p.FpuNormalizedProducer = -1;
            bool accWasNormalized = p.FAccNormalized;
            bool keepFpuOperands = p.CompileMode == X86CompileMode.Chain && FpuOperandCache.IsPreserving(index);
            if (!keepFpuOperands || p.FpuOperandCacheProducer != p.CurrentInstructionIndex - 1)
                FpuOperandCache.Clear(p);
            p.FpuOperandCacheProducer = -1;
            p.FpuOperandCurrentWriteMask = FpuOperandCache.WriteMask(ref op);
            // DIV/RSQRT have paths which skip some operand reads. A cache fill
            // emitted on only one path must never be trusted at the next opcode.
            p.FpuOperandNoReadAllocate = index == R5900.OpIndexes.ASM_DIV_S || index == R5900.OpIndexes.ASM_RSQRT_S;

            // An ALU result that something ahead reads is produced straight in its cache
            // register: for this one instruction the emitter's working register is that
            // host register, so the write-through stores it with no copy. When the
            // destination is also a source, only if that source already sits in its host
            // register and is the emitter's first read into T0 (InPlaceAlu): the read is
            // then no copy at all and the operation runs on the register in place. A
            // commutative operation whose destination is its second source runs with the
            // two sources exchanged. Otherwise T0 stays RAX and the result is copied.
            X64Reg workingT0 = p.T0;
            byte hostResult = (uint)index < (uint)HostResultAlu.Length ? HostResultAlu[index] : (byte)0;
            bool exchangeSources = false;
            if (hostResult != 0 && p.CompileMode == X86CompileMode.Chain)
            {
                int dest = hostResult == 1 ? op.Rt : op.Rd;
                bool destIsSource = dest == op.Rs || (hostResult == 2 && dest == op.Rt);
                if (dest != 0 && !destIsSource)
                    p.T0 = GprCache.TargetFor(p, dest);
                else if (dest != 0)
                {
                    int host = GprCache.HostIndexOf(p, dest);
                    byte inPlace = InPlaceAlu[index];
                    // Not cached but read ahead: the register its write-through will allocate,
                    // when that register holds neither source -- the source read then loads
                    // the bank into it (the guest is not mapped yet) and Write64 allocates the
                    // same slot, with no copy.
                    if (host < 0 && inPlace != 0 && (p.GprCacheWantMask & (1u << dest)) != 0)
                    {
                        int slot = GprCache.PeekAllocate(p, dest);
                        int held = p.GprCacheGuest[slot];
                        if (held < 0 || (held != op.Rs && held != op.Rt))
                            host = slot;
                    }
                    if (host >= 0 && inPlace != 0)
                    {
                        if (inPlace == 3 ? dest == op.Rt : dest == op.Rs)
                            p.T0 = GprCache.Hosts[host];
                        else if (inPlace == 2 && dest == op.Rt)
                        {
                            p.T0 = GprCache.Hosts[host];
                            exchangeSources = true;
                        }
                    }
                }
            }
            bool emittedOp;
            if (exchangeSources)
            {
                R5900.ICacheEntry exchanged = op;
                exchanged.Rs = op.Rt;
                exchanged.Rt = op.Rs;
                emittedOp = emitter(x, p, ref exchanged);
            }
            else
                emittedOp = emitter(x, p, ref op);
            p.T0 = workingT0;
            p.PendingCountCycles = 0;
            if (emittedOp && p.CompileMode == X86CompileMode.Chain && X86BlockBuilder.IsGprCachePreserving(ref op))
            {
                // COP1/MMI instruction bodies use the bank and volatile scratch regs,
                // not R12/RDI. Only their actual GPR destinations lose their mappings.
                GprCache.Drop(p, X86BlockBuilder.GetPotentialGprWriteMask(ref op) & ~p.GprCacheWrittenMask);
                p.GprCacheProducer = p.CurrentInstructionIndex;
            }
            if (emittedOp)
            {
                TrackNormalizedFpuOutput(p, ref op, accWasNormalized);
                p.FpuNormalizedProducer = p.CurrentInstructionIndex;
                FpuOperandCache.Drop(p, p.FpuOperandCurrentWriteMask);
                if (keepFpuOperands)
                {
                    // All paths of these emitters end with the normalized Fd bits
                    // in T0, already written through to the authoritative FPR bank.
                    if (FpuOperandCache.HasNormalizedT0Result(index) &&
                        (p.FpuNormalizedMask & (1u << (op.Fd & 31))) != 0)
                        FpuOperandCache.RememberResult(x, p, op.Fd, p.T0);
                    p.FpuOperandCacheProducer = p.CurrentInstructionIndex;
                }
            }
            p.GprCacheWantMask = 0xFFFFFFFFu;
            return emittedOp;
        }

        // XMM7/XMM8 are usable only in straight-line COP1 sequences. LWC1/SWC1
        // preserve unaffected entries; LWC1 drops its destination via WriteMask.
        // Packed EE operations use XMM7, and macro/branch boundaries must discard
        // the compile-time mapping. The FPR bank is never deferred or bypassed.
        internal static class FpuOperandCache
        {
            private const byte FirstXmm = 7;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Clear(X64RegPlan p)
            {
                p.FpuOperandCacheGuest[0] = -1;
                p.FpuOperandCacheGuest[1] = -1;
                p.FpuOperandCacheProducer = -1;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static bool IsPreserving(int index) => index switch
            {
				R5900.OpIndexes.ASM_ADD_S or R5900.OpIndexes.ASM_SUB_S or R5900.OpIndexes.ASM_MUL_S or
                R5900.OpIndexes.ASM_ADDA_S or R5900.OpIndexes.ASM_SUBA_S or R5900.OpIndexes.ASM_MULA_S or
                R5900.OpIndexes.ASM_MADD_S or R5900.OpIndexes.ASM_MSUB_S or
                R5900.OpIndexes.ASM_MADDA_S or R5900.OpIndexes.ASM_MSUBA_S or
                R5900.OpIndexes.ASM_DIV_S or R5900.OpIndexes.ASM_SQRT_S or R5900.OpIndexes.ASM_RSQRT_S or
                R5900.OpIndexes.ASM_ABS_S or R5900.OpIndexes.ASM_MOV_S or R5900.OpIndexes.ASM_NEG_S or
                R5900.OpIndexes.ASM_MIN_S or R5900.OpIndexes.ASM_MAX_S or
                R5900.OpIndexes.ASM_CVT_S_W or R5900.OpIndexes.ASM_CVT_W_S or
                R5900.OpIndexes.ASM_C_EQ_S or R5900.OpIndexes.ASM_C_LE_S or R5900.OpIndexes.ASM_C_LT_S or
                R5900.OpIndexes.ASM_C_F_S or R5900.OpIndexes.ASM_MFC1 or R5900.OpIndexes.ASM_MTC1 or
                R5900.OpIndexes.ASM_CFC1 or R5900.OpIndexes.ASM_CTC1 or
                R5900.OpIndexes.ASM_LWC1 or R5900.OpIndexes.ASM_SWC1 => true,
                _ => false
            };

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static bool HasNormalizedT0Result(int index) => index switch
            {
                R5900.OpIndexes.ASM_ADD_S or R5900.OpIndexes.ASM_SUB_S or R5900.OpIndexes.ASM_MUL_S or
                R5900.OpIndexes.ASM_MADD_S or R5900.OpIndexes.ASM_MSUB_S or R5900.OpIndexes.ASM_DIV_S or
                R5900.OpIndexes.ASM_SQRT_S or R5900.OpIndexes.ASM_RSQRT_S or R5900.OpIndexes.ASM_CVT_S_W => true,
                _ => false
            };

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static uint WriteMask(ref R5900.ICacheEntry op)
            {
                switch (op.Index)
                {
                    case R5900.OpIndexes.ASM_LWC1:
                        return 1u << (op.Ft & 31);
                    case R5900.OpIndexes.ASM_MTC1:
                        return 1u << (op.Fs & 31);
                    case R5900.OpIndexes.ASM_ADD_S: case R5900.OpIndexes.ASM_SUB_S: case R5900.OpIndexes.ASM_MUL_S:
                    case R5900.OpIndexes.ASM_MADD_S: case R5900.OpIndexes.ASM_MSUB_S:
                    case R5900.OpIndexes.ASM_DIV_S: case R5900.OpIndexes.ASM_SQRT_S: case R5900.OpIndexes.ASM_RSQRT_S:
                    case R5900.OpIndexes.ASM_ABS_S: case R5900.OpIndexes.ASM_MOV_S: case R5900.OpIndexes.ASM_NEG_S:
                    case R5900.OpIndexes.ASM_MIN_S: case R5900.OpIndexes.ASM_MAX_S:
                    case R5900.OpIndexes.ASM_CVT_S_W: case R5900.OpIndexes.ASM_CVT_W_S:
                        return 1u << (op.Fd & 31);
                    default:
                        return 0;
                }
            }

            // Only operand readers which actually use the normalizing COP1 load
            // path benefit from these XMM values. DIV/RSQRT inspect Ft raw.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static uint NormalizedReadMask(ref R5900.ICacheEntry op)
            {
                switch (op.Index)
                {
                    case R5900.OpIndexes.ASM_ADD_S: case R5900.OpIndexes.ASM_SUB_S: case R5900.OpIndexes.ASM_MUL_S:
                    case R5900.OpIndexes.ASM_ADDA_S: case R5900.OpIndexes.ASM_SUBA_S: case R5900.OpIndexes.ASM_MULA_S:
                    case R5900.OpIndexes.ASM_MADD_S: case R5900.OpIndexes.ASM_MSUB_S:
                    case R5900.OpIndexes.ASM_MADDA_S: case R5900.OpIndexes.ASM_MSUBA_S:
                    case R5900.OpIndexes.ASM_C_EQ_S: case R5900.OpIndexes.ASM_C_LE_S: case R5900.OpIndexes.ASM_C_LT_S:
                        return (1u << (op.Fs & 31)) | (1u << (op.Ft & 31));
                    case R5900.OpIndexes.ASM_DIV_S: case R5900.OpIndexes.ASM_RSQRT_S:
                        return 1u << (op.Fs & 31);
                    default:
                        return 0;
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void Drop(X64RegPlan p, uint written)
            {
                for (int i = 0; i < 2; i++)
                    if (p.FpuOperandCacheGuest[i] >= 0 &&
                        (written & (1u << p.FpuOperandCacheGuest[i])) != 0)
                        p.FpuOperandCacheGuest[i] = -1;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static bool TryLoad(X64Emitter x, X64RegPlan p, int freg, byte dstXmm)
            {
                if (p.CompileMode != X86CompileMode.Chain) return false;
                for (int i = 0; i < 2; i++)
                {
                    if (p.FpuOperandCacheGuest[i] != freg) continue;
                    x.MovdquReg(dstXmm, (byte)(FirstXmm + i));
                    return true;
                }
                return false;
            }

            // The XMM register holding the operand, or -1.
            internal static int XmmOf(X64RegPlan p, int freg)
            {
                if (p.CompileMode == X86CompileMode.Chain)
                    for (int i = 0; i < 2; i++)
                        if (p.FpuOperandCacheGuest[i] == freg) return FirstXmm + i;
                return -1;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int AllocateSlot(X64RegPlan p, int freg)
            {
                for (int i = 0; i < 2; i++)
                    if (p.FpuOperandCacheGuest[i] == freg) return i;
                for (int i = 0; i < 2; i++)
                    if (p.FpuOperandCacheGuest[i] < 0)
                    {
                        p.FpuOperandCacheGuest[i] = freg;
                        return i;
                    }
                int victim = p.FpuOperandCacheVictim++ & 1;
                p.FpuOperandCacheGuest[victim] = freg;
                return victim;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void RememberRead(X64Emitter x, X64RegPlan p, int freg, byte srcXmm)
            {
                uint bit = 1u << freg;
                if (p.CompileMode != X86CompileMode.Chain ||
                    p.FpuOperandNoReadAllocate ||
                    (p.FpuOperandCacheWantMask & bit) == 0 ||
                    ((p.FpuNormalizedMask & bit) != 0 && (p.FpuOperandCacheRepeatMask & bit) == 0) ||
                    (p.FpuOperandCurrentWriteMask & bit) != 0) return;
                int slot = AllocateSlot(p, freg);
                x.MovdquReg((byte)(FirstXmm + slot), srcXmm);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void RememberResult(X64Emitter x, X64RegPlan p, int freg, X64Reg bits)
            {
                // A normalized result already has a cheap bank load; preloading
                // it into another XMM only pays for itself on repeated consumers.
                if ((p.FpuOperandCacheRepeatMask & (1u << freg)) == 0) return;
                int slot = AllocateSlot(p, freg);
                x.MovdXmmFromReg32((byte)(FirstXmm + slot), bits);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void TrackNormalizedFpuOutput(X64RegPlan p, ref R5900.ICacheEntry op, bool accWasNormalized)
        {
            int index = op.Index;
            uint fd = 1u << (op.Fd & 31);
            uint fs = 1u << (op.Fs & 31);
            uint ft = 1u << (op.Ft & 31);
            switch (index)
            {
                // Raw COP1 transfers and integer-format conversion can introduce
                // arbitrary exponent patterns, even if a previous writer was finite.
                case R5900.OpIndexes.ASM_LWC1:
                    p.FpuNormalizedMask &= ~ft;
                    break;
                case R5900.OpIndexes.ASM_MTC1:
                    p.FpuNormalizedMask &= ~fs;
                    break;
                case R5900.OpIndexes.ASM_CVT_W_S:
                    p.FpuNormalizedMask &= ~fd;
                    break;

                // Bit-preserving/bit-sign-changing ops propagate normalization only
                // when their input was already canonical; MIN/MAX select raw operands.
                case R5900.OpIndexes.ASM_MOV_S:
                case R5900.OpIndexes.ASM_ABS_S:
                case R5900.OpIndexes.ASM_NEG_S:
                    p.FpuNormalizedMask = (p.FpuNormalizedMask & ~fd) | ((p.FpuNormalizedMask & fs) != 0 ? fd : 0);
                    break;
                case R5900.OpIndexes.ASM_MAX_S:
                case R5900.OpIndexes.ASM_MIN_S:
                    p.FpuNormalizedMask = (p.FpuNormalizedMask & ~fd) | ((p.FpuNormalizedMask & fs) != 0 && (p.FpuNormalizedMask & ft) != 0 ? fd : 0);
                    break;

                // These paths normalize both operands and any resulting overflow or
                // underflow before publication. A subsequent read needs only MOVD.
                case R5900.OpIndexes.ASM_ADD_S:
                case R5900.OpIndexes.ASM_SUB_S:
                case R5900.OpIndexes.ASM_MUL_S:
                case R5900.OpIndexes.ASM_DIV_S:
                case R5900.OpIndexes.ASM_SQRT_S:
                case R5900.OpIndexes.ASM_RSQRT_S:
                case R5900.OpIndexes.ASM_CVT_S_W:
                    p.FpuNormalizedMask |= fd;
                    break;

                // MADD/MSUB accumulate with FAcc. Its bank value is not normalized
                // on entry, so do not promote the destination until a preceding
                // accumulator producer has established its canonical provenance.
                case R5900.OpIndexes.ASM_MADD_S:
                case R5900.OpIndexes.ASM_MSUB_S:
                    p.FpuNormalizedMask = (p.FpuNormalizedMask & ~fd) | (accWasNormalized ? fd : 0);
                    break;
                case R5900.OpIndexes.ASM_ADDA_S:
                case R5900.OpIndexes.ASM_SUBA_S:
                case R5900.OpIndexes.ASM_MULA_S:
                    p.FAccNormalized = true;
                    break;
                case R5900.OpIndexes.ASM_MADDA_S:
                case R5900.OpIndexes.ASM_MSUBA_S:
                    p.FAccNormalized = accWasNormalized;
                    break;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitVu0MacroGate(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, byte gate, int macroIndex)
        {
            if (gate == MacroGateNone || NativeVu0Running == 0 || NativeVu0Registers == 0 ||
                NativeVu0Count == 0)
                return;

            bool interlock = (op.u32 & 1u) != 0u;
            // Running, Count and SmartGateRow are fields of VU0's one run-state block: one
            // base for all three instead of an absolute address each.
            int runningOff = (int)System.Runtime.InteropServices.Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Running));
            int gateRowOff = (int)System.Runtime.InteropServices.Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.SmartGateRow));
            long vu0State = (long)NativeVu0Running - runningOff;
            long countDelta = (long)NativeVu0Count - vu0State;
            // Only when the three really are one block (as the JIT binds them, from the same
            // VU0); otherwise each by its own address, as before.
            bool sharedState = countDelta >= 0 && countDelta < sizeof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState) &&
                _ee != null && _ee.VectorUnit0 != null && (long)_ee.VectorUnit0.runState == vu0State;
            int countOff = (int)countDelta;
            // The run state off RBP (VU0's register base, which every macro addresses from)
            // when it lies within a 32-bit displacement of it: no 64-bit address to load.
            long rbpDelta = vu0State - (long)NativeVu0Registers;
            bool rbpState = sharedState && InNearReach(rbpDelta);
            X64Reg stBase = rbpState ? X64Reg.RBP : X64Reg.R11;
            int stDisp = rbpState ? (int)rbpDelta : 0;
            if (rbpState)
                x.TestMem8Imm8(X64Reg.RBP, stDisp + runningOff, 1);
            else if (sharedState)
            {
                x.MovReg64Imm64(X64Reg.R11, vu0State);
                x.TestMem8Imm8(X64Reg.R11, runningOff, 1);
            }
            else
            {
                X86BlockEmitter.LoadVu0RunningPtr(x, X64Reg.R11);
                x.TestMem8Imm8(X64Reg.R11, 0, 1);
            }
            // VU0 running is the rare case: everything it takes is out of line, after the
            // block body (X64Emitter.AddColdPath), with the plan as it stands here.
            int vu0Active = x.JnzRel32Placeholder();
            int gateDone = x.Position;
            uint opWord = op.u32;
            int delaySlotBranchIndex = p.DelaySlotBranchIndex;
            int currentInstructionIndex = p.CurrentInstructionIndex;
            int pendingCountCycles = p.PendingCountCycles;
            x.AddColdPath(vu0Active, _ =>
            {
                int savedBranchIndex = p.DelaySlotBranchIndex;
                int savedInstructionIndex = p.CurrentInstructionIndex;
                int savedPendingCount = p.PendingCountCycles;
                p.DelaySlotBranchIndex = delaySlotBranchIndex;
                p.CurrentInstructionIndex = currentInstructionIndex;
                p.PendingCountCycles = pendingCountCycles;
                EmitVu0MacroGateActive(x, p, opWord, gate, macroIndex, interlock, sharedState, rbpState,
                    stBase, stDisp, countOff, gateRowOff, vu0State);
                // VU0's flag pipe ages by the macro too. Only a program still running can tell:
                // a start fills the pipe at whatever the clock then reads.
                if (gate != MacroGateFinish)
                    x.AddMem64Imm8(X64Reg.RBP, JITx86.Vu0RegistersFlagCycleOffset, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), gateDone);
                p.DelaySlotBranchIndex = savedBranchIndex;
                p.CurrentInstructionIndex = savedInstructionIndex;
                p.PendingCountCycles = savedPendingCount;
            });
        }

        // VU0's running flag off RBP (its register base), when a memory run may test it there.
        internal bool Vu0GateNear(out int runningDisp)
        {
            long delta = (long)NativeVu0Running - (long)NativeVu0Registers;
            runningDisp = (int)delta;
            return NativeVu0Running != 0 && NativeVu0Registers != 0 && NativeVu0Count != 0 && InNearReach(delta);
        }

        // Tells VU0's smartV2 that these VFs may come to hold raw bits, for a run of LQC2 at once.
        internal void EmitNoteVfWrites(X64Emitter x, X64RegPlan p, uint vfBits)
        {
            if (!Vu0RunsSmartV2)
                return;
            p.Vu0SmartNotedVf |= vfBits;
            long rawDelta = (long)&_ee.VectorUnit0.runState->SmartVfMaybeRaw - (long)NativeVu0Registers;
            if (InNearReach(rawDelta))
                x.OrMem32Imm32(X64Reg.RBP, (int)rawDelta, unchecked((int)vfBits));
            else
            {
                x.MovReg64Imm64(X64Reg.R11, (long)&_ee.VectorUnit0.runState->SmartVfMaybeRaw);
                x.OrMem32Imm32(X64Reg.R11, 0, unchecked((int)vfBits));
            }
        }

        // The gate with VU0 running (R11 = its run state when that is not off RBP).
        private static void EmitVu0MacroGateActive(X64Emitter x, X64RegPlan p, uint opWord, byte gate, int macroIndex,
            bool interlock, bool sharedState, bool rbpState, X64Reg stBase, int stDisp, int countOff, int gateRowOff, long vu0State)
        {
            if (gate == MacroGateFinish)
            {
                X86BlockEmitter.EmitPublishChainCount(x, p);
                x.SubRspImm32(32);
                x.MovReg64Imm64(X64Reg.RAX, Vu0FinishTarget.ToInt64());
                x.CallReg(X64Reg.RAX);
                x.AddRspImm32(32);
                X86BlockEmitter.EmitReloadChainCount(x, p);

                x.Cmp32Imm(X64Reg.RAX, 0);
                int vu0Finished = x.JzRel32Placeholder();
                // In a delay slot the branch is the resume point: it was retired before the
                // slot (give that COUNT back -- it retires again) and decides again from
                // registers the slot has not touched yet.
                if (p.DelaySlotBranchIndex >= 0)
                {
                    X86BlockEmitter.EmitRetireCount(x, p, -1);
                    X86BlockEmitter.EmitVu0InterlockYield(x, p, p.DelaySlotBranchIndex);
                }
                else
                    X86BlockEmitter.EmitVu0InterlockYield(x, p, p.CurrentInstructionIndex);
                x.PatchRel32(vu0Finished, x.Position);
            }
            else
            {
                // What VU0 owes: COUNT minus its clock (EmitOwedToVu, R11 already the base).
                if (!sharedState)
                    X86BlockEmitter.EmitOwedToVu(x, p, (long)NativeVu0Count);
                else
                {
                    if (p.CompileMode == X86CompileMode.Chain)
                        x.MovReg32Reg32(X64Reg.RAX, X86BlockEmitter.ChainCountReg);
                    else
                        x.Mov32(X64Reg.RAX, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)));
                    x.Sub32(X64Reg.RAX, stBase, stDisp + countOff);
                }
                x.Cmp32Imm(X64Reg.RAX, 0);
                int noVu0SyncDebt = x.JleRel32Placeholder();

                // smartV2 (vu0 mode 3): a plain transfer of one VF or VI needs VU0 level
                // first only if VU0 could reach a pair touching that register -- or ending
                // in an event the EE could see -- within the cycles it owes. The VU0 catalog
                // keeps that distance per pair from micro memory (VU0_V2.TouchDistance);
                // when it is larger than the debt, VU0 running those cycles after the
                // transfer is the same machine state, and the sync waits for one that
                // matters. Interlocked forms and the control registers always sync.
                int transferRegister = -1;
                if (!interlock && Vu0RunsSmartV2 && PX86.PS2Emulator.VU.VU0.VU0_V2.TouchDistance != null &&
                    NativeVu0Position != 0)
                {
                    uint word = opWord;
                    if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_QMTC2 ||
                        macroIndex == global::PX86.OpIndexes.ASM_MACRO_QMFC2)
                        transferRegister = (int)((word >> 11) & 31u);
                    else if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_LQC2 ||
                             macroIndex == global::PX86.OpIndexes.ASM_MACRO_SQC2)
                        transferRegister = (int)((word >> 16) & 31u);
                    else if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_CTC2 ||
                             macroIndex == global::PX86.OpIndexes.ASM_MACRO_CFC2)
                    {
                        int id = (int)((word >> 11) & 31u);
                        transferRegister = id is > 0 and < 16 ? 32 + id : -1;
                    }
                }
                // A park holds while the EE leaves what the spin reads alone: the sync below
                // cannot tell, because this write lands after it (and the sync parks VU0
                // again on the value about to change).
                int parkedWrite = -1;
                if (Vu0RunsSmartV2 && NativeVu0Position != 0)
                {
                    uint word = opWord;
                    if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_QMTC2)
                        parkedWrite = (int)((word >> 11) & 31u);
                    else if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_LQC2)
                        parkedWrite = (int)((word >> 16) & 31u);
                    else if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_CTC2)
                    {
                        int id = (int)((word >> 11) & 31u);
                        parkedWrite = id is > 0 and < 16 ? 32 + id : -1;
                    }
                }
                // The sync call, and what leads only to it -- a parked spin's own test, the
                // park prediction -- run rarely: they are emitted after the block body
                // (X64Emitter.AddColdPath), and the straight line keeps only the checks that
                // find nothing to do. resume[0] is where the sync returns to, resume[1] past
                // the park-write check.
                bool publishCount = p.CompileMode == X86CompileMode.Chain;
                X64Reg countBase = p.CPrBase;
                int countDisp = p.CprOffsetFromBase(X64RegPlan.CprOffset(9));
                long syncTarget = Vu0SyncTarget.ToInt64();
                int[] resume = new int[2];
                void EmitSync(X64Emitter c)
                {
                    // Publish before VU0 consumes the elapsed time preceding this transfer.
                    if (publishCount)
                        c.MovMem32(countBase, countDisp, X86BlockEmitter.ChainCountReg);
                    c.SubRspImm32(32);
                    c.MovReg64Imm64(X64Reg.RAX, syncTarget);
                    c.CallReg(X64Reg.RAX);
                    c.AddRspImm32(32);
                    c.PatchRel32(c.JmpRel32Placeholder(), resume[0]);
                }
                int vu0Untouched = -1;
                int vu0UntouchedNotParked = -1;
                if (transferRegister >= 0 && sharedState)
                {
                    // R11 = VU0's run state. A parked spin's row, else the TouchDistance row of
                    // VU0's next pair, read straight off the position RBP (the VU0 register
                    // base) holds. Not parked and untouched: nothing below can change the
                    // park either (no sync ran), so the park-write check is skipped too.
                    x.Mov64(X64Reg.R11, stBase, stDisp + gateRowOff);
                    x.Test64RegReg(X64Reg.R11, X64Reg.R11);
                    int vu0Parked = x.JnzRel32Placeholder();
                    x.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersPositionOffset);
                    x.And32Imm(X64Reg.RDX, PX86.PS2Emulator.VU.VU0.VU0_V2.PairIndexMask << 1);
                    x.Shl32Imm(X64Reg.RDX, 5);
                    long tdDelta = (long)PX86.PS2Emulator.VU.VU0.VU0_V2.TouchDistance + transferRegister - (long)NativeVu0Registers;
                    if (rbpState && InNearReach(tdDelta))
                        x.Movzx32FromMem8BaseIndexDisp(X64Reg.RDX, X64Reg.RBP, X64Reg.RDX, (int)tdDelta);
                    else
                    {
                        x.MovReg64Imm64(X64Reg.R11, (long)PX86.PS2Emulator.VU.VU0.VU0_V2.TouchDistance + transferRegister);
                        x.Add64RegReg(X64Reg.R11, X64Reg.RDX);
                        x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R11, 0);
                    }
                    x.Cmp32RegReg(X64Reg.RDX, X64Reg.RAX);
                    vu0UntouchedNotParked = x.JgRel32Placeholder();
                    // Not parked yet, but about to: the last run's exit found that from the pair
                    // it stopped before VU0 parks in a spin, on the VI values it holds, before
                    // it touches anything its ParkRow does not mark (VU0_V2.ParkCond). Valid
                    // while Position is still that pair; every VI write clears it.
                    int parkRowOff = (int)System.Runtime.InteropServices.Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.ParkRow));
                    int parkPosOff = (int)System.Runtime.InteropServices.Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.ParkPos));
                    int register = transferRegister;
                    bool stateOffRbp = rbpState;
                    int stateDisp = stDisp;
                    long stateAddress = vu0State;
                    // A write (QMTC2, LQC2, CTC2 to a VI) need not level VU0 here: its time and
                    // the register's old value go to VU0's queue (RuntimeState.PendingWrites)
                    // and the write lands now; VU0's next run puts the old value back, runs to
                    // this time and re-applies it -- this sync, inside that run. A full queue
                    // syncs as before.
                    bool queueable = parkedWrite >= 0 && parkedWrite == transferRegister && publishCount && rbpState;
                    int pendingWritesOff = (int)System.Runtime.InteropServices.Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.PendingWrites));
                    int pendingEntriesOff = (int)System.Runtime.InteropServices.Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.PendingEntries));
                    void EmitQueueOrSync(X64Emitter c)
                    {
                        if (!queueable)
                        {
                            EmitSync(c);
                            return;
                        }
                        c.Mov32(X64Reg.R11, X64Reg.RBP, stateDisp + pendingWritesOff);
                        c.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0.PendingCapacity);
                        int full = c.JaeRel32Placeholder();
                        c.Shl32Imm(X64Reg.R11, 5);
                        c.Add64RegReg(X64Reg.R11, X64Reg.RBP);
                        int entry = stateDisp + pendingEntriesOff;
                        c.MovMem32(X64Reg.R11, entry, X86BlockEmitter.ChainCountReg);
                        c.MovMem32Imm32(X64Reg.R11, entry + 4, register);
                        if (register < 32)
                        {
                            c.Mov64(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + register * 16);
                            c.MovMem64(X64Reg.R11, entry + 16, X64Reg.RAX);
                            c.Mov64(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + register * 16 + 8);
                            c.MovMem64(X64Reg.R11, entry + 24, X64Reg.RAX);
                        }
                        else
                        {
                            c.Movzx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + (register - 32) * 2);
                            c.MovMem32(X64Reg.R11, entry + 16, X64Reg.RAX);
                        }
                        c.AddMem32Imm32(X64Reg.RBP, stateDisp + pendingWritesOff, 1);
                        c.PatchRel32(c.JmpRel32Placeholder(), resume[0]);
                        c.PatchRel32(full, c.Position);
                        EmitSync(c);
                    }
                    x.AddColdPath(x.JmpRel32Placeholder(), c =>
                    {
                        X64Reg pBase = X64Reg.RBP;
                        int pDisp = stateDisp;
                        if (!stateOffRbp)
                        {
                            c.MovReg64Imm64(X64Reg.RCX, stateAddress);
                            pBase = X64Reg.RCX;
                            pDisp = 0;
                        }
                        c.Mov64(X64Reg.R11, pBase, pDisp + parkRowOff);
                        c.Test64RegReg(X64Reg.R11, X64Reg.R11);
                        int noPrediction = c.JzRel32Placeholder();
                        c.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersPositionOffset);
                        c.Cmp32(X64Reg.RDX, pBase, pDisp + parkPosOff);
                        int moved = c.JnzRel32Placeholder();
                        c.Movzx32FromMem8(X64Reg.RDX, X64Reg.R11, register);
                        c.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
                        c.PatchRel32(c.JnzRel32Placeholder(), resume[1]);
                        c.PatchRel32(noPrediction, c.Position);
                        c.PatchRel32(moved, c.Position);
                        EmitQueueOrSync(c);
                    });
                    x.AddColdPath(vu0Parked, c =>
                    {
                        c.Movzx32FromMem8(X64Reg.RDX, X64Reg.R11, register);
                        c.Cmp32RegReg(X64Reg.RDX, X64Reg.RAX);
                        c.PatchRel32(c.JgRel32Placeholder(), resume[0]);
                        EmitSync(c);
                    });
                }
                else
                {
                    if (transferRegister >= 0)
                    {
                        // R11 = the row: a parked spin's, or the TouchDistance row of VU0's next
                        // pair ((Position >> 1) & mask) * 64, taken as (Position & mask << 1) << 5.
                        // RDX = its byte for the register.
                        if (sharedState)
                            x.Mov64(X64Reg.R11, X64Reg.R11, gateRowOff);
                        else
                        {
                            x.MovReg64Imm64(X64Reg.R11, (long)&_ee.VectorUnit0.runState->SmartGateRow);
                            x.Mov64(X64Reg.R11, X64Reg.R11, 0);
                        }
                        x.Test64RegReg(X64Reg.R11, X64Reg.R11);
                        int vu0Parked = x.JnzRel32Placeholder();
                        x.MovReg64Imm64(X64Reg.R11, (long)NativeVu0Position);
                        x.Mov32(X64Reg.RDX, X64Reg.R11, 0);
                        x.And32Imm(X64Reg.RDX, PX86.PS2Emulator.VU.VU0.VU0_V2.PairIndexMask << 1);
                        x.Shl32Imm(X64Reg.RDX, 5);
                        x.MovReg64Imm64(X64Reg.R11, (long)PX86.PS2Emulator.VU.VU0.VU0_V2.TouchDistance);
                        x.Add64RegReg(X64Reg.R11, X64Reg.RDX);
                        x.PatchRel32(vu0Parked, x.Position);
                        x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R11, transferRegister);
                        x.Cmp32RegReg(X64Reg.RDX, X64Reg.RAX);
                        vu0Untouched = x.JgRel32Placeholder();
                    }
                    x.AddColdPath(x.JmpRel32Placeholder(), EmitSync);
                }

                resume[0] = x.Position;
                x.PatchRel32(noVu0SyncDebt, x.Position);
                if (vu0Untouched >= 0)
                    x.PatchRel32(vu0Untouched, x.Position);

                if (interlock && gate != MacroGateSyncOnly)
                {
                    X86BlockEmitter.LoadVu0RunningPtr(x, X64Reg.R11);
                    x.TestMem8Imm8(X64Reg.R11, 0, 1);
                    int vu0IdleAfterSync = x.JzRel32Placeholder();
                    X86BlockEmitter.EmitPublishChainCount(x, p);
                    x.SubRspImm32(32);
                    x.MovReg64Imm64(X64Reg.RAX, (gate == MacroGateSyncWait ? Vu0WaitTarget : Vu0FinishTarget).ToInt64());
                    x.CallReg(X64Reg.RAX);
                    x.AddRspImm32(32);
                    X86BlockEmitter.EmitReloadChainCount(x, p);

                    x.Cmp32Imm(X64Reg.RAX, 0);
                    int vu0WaitSatisfied = x.JzRel32Placeholder();
                    // In a delay slot the branch is the resume point: it was retired before the
                // slot (give that COUNT back -- it retires again) and decides again from
                // registers the slot has not touched yet.
                if (p.DelaySlotBranchIndex >= 0)
                {
                    X86BlockEmitter.EmitRetireCount(x, p, -1);
                    X86BlockEmitter.EmitVu0InterlockYield(x, p, p.DelaySlotBranchIndex);
                }
                else
                    X86BlockEmitter.EmitVu0InterlockYield(x, p, p.CurrentInstructionIndex);
                    x.PatchRel32(vu0WaitSatisfied, x.Position);

                    x.PatchRel32(vu0IdleAfterSync, x.Position);
                }

                if (parkedWrite >= 0)
                {
                    X64Reg gBase = X64Reg.RBP;
                    int gDisp = stDisp + gateRowOff;
                    if (!rbpState)
                    {
                        x.MovReg64Imm64(X64Reg.R11, (long)&_ee.VectorUnit0.runState->SmartGateRow);
                        gBase = X64Reg.R11;
                        gDisp = 0;
                    }
                    x.Mov64(X64Reg.RDX, gBase, gDisp);
                    x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
                    int notParked = x.JzRel32Placeholder();
                    x.CmpMem8Imm8(X64Reg.RDX, parkedWrite, 0);
                    int loopIgnoresIt = x.JnzRel32Placeholder();
                    x.MovMem64Imm32(gBase, gDisp, 0);
                    x.PatchRel32(notParked, x.Position);
                    x.PatchRel32(loopIgnoresIt, x.Position);
                }
                resume[1] = x.Position;
                if (vu0UntouchedNotParked >= 0)
                    x.PatchRel32(vu0UntouchedNotParked, x.Position);
            }
        }

        // ALU instructions whose emitters compute only in the plan's working register (T0)
        // and write their result through GprCache: 1 = the result is Rt (immediate form),
        // 2 = the result is Rd. For these, a result something ahead reads is produced
        // straight in its cache register.
        private static readonly byte[] HostResultAlu = BuildHostResultAlu();

        // ALU emitters that may run in place on the destination's host register when the
        // destination is a source: every path reads that source into T0 before anything
        // writes T0, and reads each other source once, before or by the one operation
        // that first writes T0. 1: the destination may be Rs (the first read). 2: also
        // Rt, by exchanging the sources (commutative). 3: the destination may be Rt, the
        // only source (constant shifts).
        private static readonly byte[] InPlaceAlu = BuildInPlaceAlu();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte[] BuildInPlaceAlu()
        {
            byte[] table = new byte[4096];
            table[R5900.OpIndexes.ASM_ADDIU] = 1;
            table[R5900.OpIndexes.ASM_DADDIU] = 1;
            table[R5900.OpIndexes.ASM_ANDI] = 1;
            table[R5900.OpIndexes.ASM_ORI] = 1;
            table[R5900.OpIndexes.ASM_XORI] = 1;
            table[R5900.OpIndexes.ASM_SUBU] = 1;
            table[R5900.OpIndexes.ASM_DSUBU] = 1;
            table[R5900.OpIndexes.ASM_ADDU] = 2;
            table[R5900.OpIndexes.ASM_DADDU] = 2;
            table[R5900.OpIndexes.ASM_AND] = 2;
            table[R5900.OpIndexes.ASM_OR] = 2;
            table[R5900.OpIndexes.ASM_XOR] = 2;
            table[R5900.OpIndexes.ASM_NOR] = 2;
            table[R5900.OpIndexes.ASM_SLL] = 3;
            table[R5900.OpIndexes.ASM_SRL] = 3;
            table[R5900.OpIndexes.ASM_SRA] = 3;
            table[R5900.OpIndexes.ASM_DSLL] = 3;
            table[R5900.OpIndexes.ASM_DSRL] = 3;
            table[R5900.OpIndexes.ASM_DSRA] = 3;
            table[R5900.OpIndexes.ASM_DSLL32] = 3;
            table[R5900.OpIndexes.ASM_DSRL32] = 3;
            table[R5900.OpIndexes.ASM_DSRA32] = 3;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte[] BuildHostResultAlu()
        {
            byte[] table = new byte[4096];
            table[R5900.OpIndexes.ASM_ADDI] = 1;
            table[R5900.OpIndexes.ASM_ADDIU] = 1;
            table[R5900.OpIndexes.ASM_DADDI] = 1;
            table[R5900.OpIndexes.ASM_DADDIU] = 1;
            table[R5900.OpIndexes.ASM_ANDI] = 1;
            table[R5900.OpIndexes.ASM_ORI] = 1;
            table[R5900.OpIndexes.ASM_XORI] = 1;
            table[R5900.OpIndexes.ASM_SLTI] = 1;
            table[R5900.OpIndexes.ASM_SLTIU] = 1;
            table[R5900.OpIndexes.ASM_LUI] = 1;
            table[R5900.OpIndexes.ASM_ADD] = 2;
            table[R5900.OpIndexes.ASM_ADDU] = 2;
            table[R5900.OpIndexes.ASM_DADD] = 2;
            table[R5900.OpIndexes.ASM_DADDU] = 2;
            table[R5900.OpIndexes.ASM_SUB] = 2;
            table[R5900.OpIndexes.ASM_SUBU] = 2;
            table[R5900.OpIndexes.ASM_DSUB] = 2;
            table[R5900.OpIndexes.ASM_DSUBU] = 2;
            table[R5900.OpIndexes.ASM_AND] = 2;
            table[R5900.OpIndexes.ASM_OR] = 2;
            table[R5900.OpIndexes.ASM_XOR] = 2;
            table[R5900.OpIndexes.ASM_NOR] = 2;
            table[R5900.OpIndexes.ASM_SLT] = 2;
            table[R5900.OpIndexes.ASM_SLTU] = 2;
            table[R5900.OpIndexes.ASM_SLL] = 2;
            table[R5900.OpIndexes.ASM_SRL] = 2;
            table[R5900.OpIndexes.ASM_SRA] = 2;
            table[R5900.OpIndexes.ASM_DSLL] = 2;
            table[R5900.OpIndexes.ASM_DSRL] = 2;
            table[R5900.OpIndexes.ASM_DSRA] = 2;
            table[R5900.OpIndexes.ASM_DSLL32] = 2;
            table[R5900.OpIndexes.ASM_DSRL32] = 2;
            table[R5900.OpIndexes.ASM_DSRA32] = 2;
            table[R5900.OpIndexes.ASM_SLLV] = 2;
            table[R5900.OpIndexes.ASM_SRLV] = 2;
            table[R5900.OpIndexes.ASM_SRAV] = 2;
            table[R5900.OpIndexes.ASM_DSLLV] = 2;
            table[R5900.OpIndexes.ASM_DSRLV] = 2;
            table[R5900.OpIndexes.ASM_DSRAV] = 2;
            return table;
        }

        private const byte MacroGateNone = 0;
        private const byte MacroGateFinish = 1;
        private const byte MacroGateSyncOnly = 2;   // LQC2/SQC2
        private const byte MacroGateSyncWait = 3;   // QMTC2/CTC2: .I waits for E-bit or M-bit park
        private const byte MacroGateSyncFinish = 4; // QMFC2/CFC2: .I waits for E-bit
        private static readonly byte[] MacroVu0Gate = BuildMacroVu0Gate();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte[] BuildMacroVu0Gate()
        {
            // Mirrors the per-op classes in VU0/Macro/Instructions.cs: every macro finishes VU0
            // except the transfers (sync first) and the BC2 branches (VU1 busy bit, no VU0 wait).
            byte[] table = new byte[256];
            for (int i = 0; i < table.Length; i++)
                table[i] = MacroGateFinish;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2F] = MacroGateNone;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2FL] = MacroGateNone;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2T] = MacroGateNone;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2TL] = MacroGateNone;
            table[global::PX86.OpIndexes.ASM_MACRO_LQC2] = MacroGateSyncOnly;
            table[global::PX86.OpIndexes.ASM_MACRO_SQC2] = MacroGateSyncOnly;
            table[global::PX86.OpIndexes.ASM_MACRO_QMTC2] = MacroGateSyncWait;
            table[global::PX86.OpIndexes.ASM_MACRO_CTC2] = MacroGateSyncWait;
            table[global::PX86.OpIndexes.ASM_MACRO_QMFC2] = MacroGateSyncFinish;
            table[global::PX86.OpIndexes.ASM_MACRO_CFC2] = MacroGateSyncFinish;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool HasEmitter(int opIndex)
        {
            return (uint)opIndex < (uint)_emitters.Length && _emitters[opIndex] != null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool HasMacroEmitter(int macroIndex)
        {
            return (uint)macroIndex < (uint)_macroEmitters.Length && _macroEmitters[macroIndex] != null;
        }
    }
}
}
