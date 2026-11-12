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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool TryEmit(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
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
                bool gateRuns = (!knownIdle || startsVu0) && gate != MacroGateNone;
                // Clamp knowledge holds only straight from the previous instruction, and a
                // gate may finish a running micro program that rewrites any VF.
                if (gateRuns || p.Vu0ClampProducer < 0 || p.Vu0ClampProducer != p.CurrentInstructionIndex - 1)
                {
                    p.Vu0ClampedVf = 0;
                    p.Vu0ClampedAcc = false;
                }
                p.Vu0ClampProducer = -1;
                // Macros read GPRs from the bank (authoritative: the cache writes through) and
                // never touch R12/RDI; the VU chains a gate calls preserve them. The cache
                // stays valid across a macro; QMFC2/CFC2 drop the GPR they rewrite in the bank.
                bool keepGprCache = p.CompileMode == X86CompileMode.Chain && !Diagnostics.Headless.NoMacroGprKeep &&
                    p.GprCacheProducer >= 0 && p.GprCacheProducer == p.CurrentInstructionIndex - 1;
                if (!keepGprCache)
                    GprCache.Clear(p);
                p.GprCacheProducer = -1;
                p.FpuNormalizedProducer = -1;
                FpuOperandCache.Clear(p);
                if (gateRuns)
                    EmitVu0MacroGate(x, p, ref op, gate, macroIndex);

                // A clamp-aware emitter sets Vu0ClampProducer; any other leaves it -1,
                // which discards the knowledge for the next instruction.
                bool emitted = macroEmitter(x, p, ref op);
                if (emitted && p.CompileMode == X86CompileMode.Chain && !Diagnostics.Headless.NoMacroGprKeep)
                {
                    if (macroIndex == global::PX86.OpIndexes.ASM_MACRO_QMFC2 ||
                        macroIndex == global::PX86.OpIndexes.ASM_MACRO_CFC2)
                        GprCache.Drop(p, 1u << (op.Rt & 31));
                    p.GprCacheProducer = p.CurrentInstructionIndex;
                }
                p.Vu0KnownIdle = !startsVu0 && (knownIdle || gate == MacroGateFinish);
                p.Vu0KnownIdleProducer = p.CurrentInstructionIndex;
                if (emitted)
                {

                    // Macro-mode VU0 instructions run inline with the EE's own stream, not
                    // through VU0's micro-mode Run() loop -- the only other place flagCycle
                    // ever advances. Without this, a game using VU0 purely in macro mode
                    // (never dispatching a micro program via VCALLMS/VCALLMSR) leaves
                    // flagCycle frozen forever, so the 4-cycle-delayed flag/CLIP pipe's
                    // readyCycle (flagCycle+4, set by every VCLIP/flag-setting macro op)
                    // can never satisfy readyCycle<=flagCycle -- the ready-instance lookup
                    // then always falls back to ring slot 0, completely decoupled from the
                    // CLIP/flag result this macro op just computed. Interpreter-side fix is
                    // EE.cs's MacroTable dispatch calling VU0.AdvanceFlagCycle(); this is the
                    // equivalent native increment for JIT-compiled macro ops (most of which,
                    // e.g. VCLIP, have their own emitter here and never go through that
                    // interpreter dispatch path at all).
                    // VDIV/VSQRT/VRSQRT genuinely take 7/7/13 real cycles, not 1 like
                    // ordinary ALU macro ops (see EE.cs's interpreter dispatch sites for
                    // the same weighting) -- macroIndex is compile-time-known here, so
                    // this is just a different constant baked into the same load/add/store,
                    // not a runtime branch or call.
                    int flagCycleAdvance =
                        macroIndex == global::PX86.OpIndexes.ASM_MACRO_VDIV ||
                        macroIndex == global::PX86.OpIndexes.ASM_MACRO_VSQRT ? 7 :
                        macroIndex == global::PX86.OpIndexes.ASM_MACRO_VRSQRT ? 13 : 1;
                    x.AddMem64Imm8(X64Reg.RBP, JITx86.Vu0RegistersFlagCycleOffset, (sbyte)flagCycleAdvance);
                }
                return emitted;
            }

            if ((uint)index >= (uint)_emitters.Length)
                return false;


            X86NativeEmitter emitter = _emitters[index];
            if (emitter == null)
                return false;

            if (X86BlockBuilder.IsVu0NeutralOp(index) && !Diagnostics.Headless.NoVu0Carry) // DIAG switch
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
            }
            else
            {
                p.Vu0KnownIdle = false;
                p.Vu0ClampProducer = -1;
            }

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
            // host register, so the write-through stores it with no copy. Only when the
            // destination is not also a source (the emitter would overwrite it before
            // reading it); otherwise T0 stays RAX and the result is copied as before.
            X64Reg workingT0 = p.T0;
            byte hostResult = (uint)index < (uint)HostResultAlu.Length ? HostResultAlu[index] : (byte)0;
            if (hostResult != 0 && p.CompileMode == X86CompileMode.Chain)
            {
                int dest = hostResult == 1 ? op.Rt : op.Rd;
                bool destIsSource = dest == op.Rs || (hostResult == 2 && dest == op.Rt);
                if (dest != 0 && !destIsSource)
                    p.T0 = GprCache.TargetFor(p, dest);
            }
            bool emittedOp = emitter(x, p, ref op);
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

        // DIAG: one emitted increment of a Diagnostics.Headless native counter (R11 scratch;
        // every use sits right before a call, where R11 is dead).
        private static unsafe void EmitDiagCount(X64Emitter x, int index)
        {
            if (PX86.PS2Emulator.Diagnostics.Headless.NativeCounters == null)
                return;
            x.MovReg64Imm64(X64Reg.R11, (long)(PX86.PS2Emulator.Diagnostics.Headless.NativeCounters + index));
            x.AddMem64Imm8(X64Reg.R11, 0, 1);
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
            if (sharedState)
            {
                x.MovReg64Imm64(X64Reg.R11, vu0State);
                x.TestMem8Imm8(X64Reg.R11, runningOff, 1);
            }
            else
            {
                X86BlockEmitter.LoadVu0RunningPtr(x, X64Reg.R11);
                x.TestMem8Imm8(X64Reg.R11, 0, 1);
            }
            int vu0Idle = x.JzRel32Placeholder();

            if (gate == MacroGateFinish)
            {
                EmitDiagCount(x, 5);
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
                if (PX86.PS2Emulator.Diagnostics.Headless.NativeCounters != null) // DIAG: gate ran with VU0 running
                {
                    x.Push(X64Reg.R11);
                    EmitDiagCount(x, 7);
                    x.Pop(X64Reg.R11);
                }
                if (!sharedState)
                    X86BlockEmitter.EmitOwedToVu(x, p, (long)NativeVu0Count);
                else
                {
                    if (p.CompileMode == X86CompileMode.Chain)
                        x.MovReg32Reg32(X64Reg.RAX, X86BlockEmitter.ChainCountReg);
                    else
                        x.Mov32(X64Reg.RAX, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)));
                    x.Sub32(X64Reg.RAX, X64Reg.R11, countOff);
                }
                x.Cmp32Imm(X64Reg.RAX, 0);
                int noVu0SyncDebt = x.JleRel32Placeholder();
                if (PX86.PS2Emulator.Diagnostics.Headless.NativeCounters != null) // DIAG: and with debt
                {
                    x.Push(X64Reg.R11);
                    EmitDiagCount(x, 8);
                    x.Pop(X64Reg.R11);
                }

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
                    uint word = op.u32;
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
                    uint word = op.u32;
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
                int vu0Untouched = -1;
                int vu0UntouchedNotParked = -1;
                if (transferRegister >= 0 && sharedState)
                {
                    // R11 = VU0's run state. A parked spin's row, else the TouchDistance row of
                    // VU0's next pair, read straight off the position RBP (the VU0 register
                    // base) holds. Not parked and untouched: nothing below can change the
                    // park either (no sync ran), so the park-write check is skipped too.
                    x.Mov64(X64Reg.R11, X64Reg.R11, gateRowOff);
                    x.Test64RegReg(X64Reg.R11, X64Reg.R11);
                    int vu0Parked = x.JnzRel32Placeholder();
                    x.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersPositionOffset);
                    x.And32Imm(X64Reg.RDX, PX86.PS2Emulator.VU.VU0.VU0_V2.PairIndexMask << 1);
                    x.Shl32Imm(X64Reg.RDX, 5);
                    x.MovReg64Imm64(X64Reg.R11, (long)PX86.PS2Emulator.VU.VU0.VU0_V2.TouchDistance + transferRegister);
                    x.Add64RegReg(X64Reg.R11, X64Reg.RDX);
                    x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R11, 0);
                    x.Cmp32RegReg(X64Reg.RDX, X64Reg.RAX);
                    vu0UntouchedNotParked = x.JgRel32Placeholder();
                    int toSync = x.JmpRel32Placeholder();
                    x.PatchRel32(vu0Parked, x.Position);
                    x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R11, transferRegister);
                    x.Cmp32RegReg(X64Reg.RDX, X64Reg.RAX);
                    vu0Untouched = x.JgRel32Placeholder();
                    x.PatchRel32(toSync, x.Position);
                }
                else if (transferRegister >= 0)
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

                // Publish before VU0 consumes the elapsed time preceding this transfer.
                EmitDiagCount(x, 4);
                X86BlockEmitter.EmitPublishChainCount(x, p);
                x.SubRspImm32(32);
                x.MovReg64Imm64(X64Reg.RAX, Vu0SyncTarget.ToInt64());
                x.CallReg(X64Reg.RAX);
                x.AddRspImm32(32);

                x.PatchRel32(noVu0SyncDebt, x.Position);
                if (vu0Untouched >= 0)
                    x.PatchRel32(vu0Untouched, x.Position);

                if (interlock && gate != MacroGateSyncOnly)
                {
                    X86BlockEmitter.LoadVu0RunningPtr(x, X64Reg.R11);
                    x.TestMem8Imm8(X64Reg.R11, 0, 1);
                    int vu0IdleAfterSync = x.JzRel32Placeholder();
                    EmitDiagCount(x, 6);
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
                    x.MovReg64Imm64(X64Reg.R11, (long)&_ee.VectorUnit0.runState->SmartGateRow);
                    x.Mov64(X64Reg.RDX, X64Reg.R11, 0);
                    x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
                    int notParked = x.JzRel32Placeholder();
                    x.CmpMem8Imm8(X64Reg.RDX, parkedWrite, 0);
                    int loopIgnoresIt = x.JnzRel32Placeholder();
                    x.MovMem64Imm32(X64Reg.R11, 0, 0);
                    x.PatchRel32(notParked, x.Position);
                    x.PatchRel32(loopIgnoresIt, x.Position);
                }
                if (vu0UntouchedNotParked >= 0)
                    x.PatchRel32(vu0UntouchedNotParked, x.Position);
            }

            x.PatchRel32(vu0Idle, x.Position);
        }

        // ALU instructions whose emitters compute only in the plan's working register (T0)
        // and write their result through GprCache: 1 = the result is Rt (immediate form),
        // 2 = the result is Rd. For these, a result something ahead reads is produced
        // straight in its cache register.
        private static readonly byte[] HostResultAlu = BuildHostResultAlu();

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
