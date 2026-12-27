using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using U = global::PX86.MicroUpperAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    // smartV2 (vu0 mode 3) upper-half emitters: VU1 smartV2's, on VU0's register file.
    // The VU0 differences are where things live -- VU0 keeps its committed flags in the
    // register file and its FMAC pipe in RuntimeState -- not what the instructions do.
    public static unsafe partial class VU0_V2
    {
        private static bool SupportsUpper(int op) => op >= 0 && op <= U.ASM_UPPER_SUBz;

        // Which VF register the upper half writes, or 0 for none. Uses the
        // interpreter's own classification so both cores agree on every pair.
        private static int UpperTarget(in VU0.VU_ICacheEntry p)
        {
            VU0.VU_ICacheEntry local = p;
            return VU0.UpperVectorWrite(p.UpperIndex, ref local);
        }

        // ADD/SUB/MUL/MADD/MSUB and their broadcast, I and Q forms share one shape:
        // a left operand, a right operand, optionally the accumulator, and MAC flags.
        private static int ArithmeticVariant(int op, out int operation)
        {
            if (op >= U.ASM_UPPER_SUB) { operation = 1; return op - U.ASM_UPPER_SUB; }
            if (op >= U.ASM_UPPER_MUL && op <= U.ASM_UPPER_MULz) { operation = 2; return op - U.ASM_UPPER_MUL; }
            if (op >= U.ASM_UPPER_MSUB && op <= U.ASM_UPPER_MSUBz) { operation = 4; return op - U.ASM_UPPER_MSUB; }
            if (op >= U.ASM_UPPER_MADD && op <= U.ASM_UPPER_MADDz) { operation = 3; return op - U.ASM_UPPER_MADD; }
            operation = 0;
            return op - U.ASM_UPPER_ADD;
        }

        private static bool EmitUpper(X64Emitter x, in VU0.VU_ICacheEntry p, bool needsMacStatusFlags)
        {
            switch (p.UpperIndex)
            {
                case U.ASM_UPPER_NOP:
                    return true;

                case U.ASM_UPPER_ABS:
                    if (p.U_FT == 0 || p.U_DEST == 0) return true;
                    LoadVf(x, 0, p.U_FS);
                    x.PslldImm(0, 1);
                    x.PsrldImm(0, 1);
                    StoreVector(x, p.U_FT, p.U_DEST);
                    return true;

                case U.ASM_UPPER_CLIP:
                    EmitClip(x, in p);
                    return true;

                case >= U.ASM_UPPER_FTOI0 and <= U.ASM_UPPER_ITOF4:
                    EmitConversion(x, in p);
                    return true;

                case >= U.ASM_UPPER_MAX and <= U.ASM_UPPER_MINIz:
                    EmitMinMax(x, in p);
                    return true;

                default:
                    if (!SupportsUpper(p.UpperIndex))
                        return false;
                    EmitArithmetic(x, in p, needsMacStatusFlags);
                    return true;
            }
        }

        private static void BroadcastBits(X64Emitter x, byte target, uint bits)
        {
            x.MovReg32Imm32(RAX, unchecked((int)bits));
            x.MovdXmmFromReg32(target, RAX);
            x.Pshufd(target, target, 0);
        }

        // The VU has no Inf or NaN: an exponent-255 value is just a number beyond the
        // largest normal and saturates to +/-max BY ITS SIGN -- as the interpreter and
        // the EE's macro clamp (ClampVuFloatBits) do. MINPS/MAXPS cannot: they read any
        // exponent-255 pattern as NaN and return +max, so a negative one (integer bits a
        // game feeds through float ops, e.g. 0xFFFFxxxx) flipped to +max and
        // vertices landed at 0x7FFFFFFF instead of 0x80000000. As integers, PMINSD
        // against 0x7F7FFFFF caps the positives and PMINUD against 0xFF7FFFFF the
        // negatives, each leaving the other sign alone. With every operand and result
        // clamped, x86 never produces a NaN of its own (no Inf ever reaches an op).
        // MXCSR carries DAZ + FTZ, so arithmetic reads denormals as zero.
        private static void ClampVector(X64Emitter x, byte value)
        {
            x.PminsdMem(value, Reg.Routines, Routine.ConstMaxFloat);
            x.PminudMem(value, Reg.Routines, Routine.ConstMinFloat);
        }

        // The FMAC adder aligns the smaller-exponent addend to the larger one's LSB by
        // truncation -- no guard bits -- and only then adds, rounding toward zero. x86
        // rounds the exact sum instead, which differs whenever the signs differ and the
        // smaller addend has bits below that LSB (VU1's AlignAddends describes the GIF tag case).
        // Per lane, d = max(e_other - e_self, 0) and the keep mask is cvttps2dq(-2^d):
        // the bits at or above the other addend's LSB, all ones for the larger addend,
        // 0x80000000 from d = 31 up. An addend wholly below the other's LSB (d >= 24)
        // becomes zero. Both addends must be clamped (no exponent 255).
        private static void AlignAddends(X64Emitter x, byte a, byte b, byte t1, byte t2, byte t3)
        {
            if (VuFastMath)
                return;
            if (X64Emitter.UseAvx)
            {
                x.AlignAddendsAvx(a, b, t1, t2, t3, Reg.Routines, SmartV2ConstAlign, SmartV2ConstAlign + (X64Emitter.UseAvx2 ? 16 : 32),
                    SmartV2ConstAlign + 48, SmartV2ConstAlign + 64);
                return;
            }
            x.MovdquReg(t1, a);
            x.PandMem(t1, Reg.Routines, SmartV2ConstAlign);
            x.MovdquReg(t2, b);
            x.PandMem(t2, Reg.Routines, SmartV2ConstAlign);
            x.MovdquReg(t3, t1);
            x.Psubd(t3, t2);
            x.Psubd(t2, t1);
            x.PmaxsdMem(t2, Reg.Routines, SmartV2ConstAlign + 48);
            x.PmaxsdMem(t3, Reg.Routines, SmartV2ConstAlign + 48);
            x.MovdquLoad(t1, Reg.Routines, SmartV2ConstAlign + 16);
            x.Pcmpgtd(t1, t2);
            x.PandXmm(a, t1);
            x.PadddMem(t2, Reg.Routines, SmartV2ConstAlign + 32);
            x.Cvttps2dq(t2, t2);
            x.PandXmm(a, t2);
            x.MovdquLoad(t1, Reg.Routines, SmartV2ConstAlign + 16);
            x.Pcmpgtd(t1, t3);
            x.PandXmm(b, t1);
            x.PadddMem(t3, Reg.Routines, SmartV2ConstAlign + 32);
            x.Cvttps2dq(t3, t3);
            x.PandXmm(b, t3);
        }

        private static void LoadArithmeticRhs(X64Emitter x, in VU0.VU_ICacheEntry p, int variant, byte target)
        {
            int rhs = variant >= 8 ? variant - 6 : variant;
            if (rhs is 2 or 3)
            {
                // I and Q are scalar and cold next to VF traffic: loaded and broadcast only
                // at the instructions that consume them.
                x.MovdXmmFromMem32(target, Reg.Vu, rhs == 2 ? Vu.I : Vu.Q);
                x.Pshufd(target, target, 0);
            }
            else if (rhs >= 4 && p.U_FT == 0)
            {
                // VF00 is (0, 0, 0, 1) always: a broadcast of it is a constant.
                x.MovdquLoad(target, Reg.Routines, rhs == 4 ? SmartV2ConstOne : SmartV2ConstZero);
            }
            else if (rhs >= 4 && _smartVfCache[p.U_FT] >= 0)
            {
                // Broadcast straight out of the cached register.
                x.Pshufd(target, (byte)_smartVfCache[p.U_FT], (byte)((rhs == 4 ? 3 : rhs - 5) * 0x55));
            }
            else
            {
                LoadVf(x, target, p.U_FT);
                if (rhs >= 4) x.Pshufd(target, target, (byte)((rhs == 4 ? 3 : rhs - 5) * 0x55));
            }
        }

        // smartV2's operands and operation in VEX forms: cached VF registers and ACC are read
        // in place instead of copied first, and the aligned adder masks only the smaller
        // addend. The same clamps and the same bits as the SSE sequence; the raw result is
        // left in XMM0.
        private static void EmitArithmeticAvx(X64Emitter x, in VU0.VU_ICacheEntry p, bool cross, ref int operation,
            bool accumulator, int variant, int rhsKind, int mask, bool reuseFs)
        {
            uint used = VuLaneBits(mask);
            bool fsInRange = VuFastMath || ((_smartClampedVf >> p.U_FS) & 1) != 0 || LanesInRange(p.U_FS, used);
            bool rhsInRange = VuFastMath || rhsKind == 3 ||
                (rhsKind != 2 && (((_smartClampedVf >> p.U_FT) & 1) != 0 ||
                    LanesInRange(p.U_FT, cross || rhsKind <= 1 ? used : 1u << (rhsKind == 4 ? 3 : rhsKind - 5))));

            byte fs = OperandVf(x, 0, p.U_FS), rhs;
            if (cross)
            {
                // y z x w and z x y w.
                byte ft = OperandVf(x, 1, p.U_FT);
                x.Pshufd(0, fs, 0xC9);
                x.Pshufd(1, ft, 0xD2);
                fs = 0;
                rhs = 1;
                operation = accumulator ? 2 : 4;
            }
            else if (reuseFs)
                rhs = fs;
            else if (rhsKind <= 1)
                rhs = OperandVf(x, 1, p.U_FT);
            else
            {
                LoadArithmeticRhs(x, in p, variant, 1);
                rhs = 1;
            }

            if (!fsInRange)
            {
                ClampVectorAvx(x, 0, fs);
                if (reuseFs) rhs = 0;
                fs = 0;
            }
            if (reuseFs && rhsKind >= 4)
            {
                x.Pshufd(1, fs, (byte)((rhsKind == 4 ? 3 : rhsKind - 5) * 0x55));
                rhs = 1;
            }
            // A clamped FS is clamped in every lane, so a right side taken from it is too.
            if (!rhsInRange && !(reuseFs && !fsInRange))
            {
                ClampVectorAvx(x, 1, rhs);
                rhs = 1;
            }

            // An addend that is +0 in every lane written leaves the other one whole under
            // alignment and is itself +0 after it: the plain sum.
            bool wNotWritten = (mask & 1) == 0;
            bool plain = VuFastMath || (!cross && (operation == 0 || operation == 1) &&
                ((p.U_FT == 0 && (rhsKind is >= 5 and <= 7 || (rhsKind <= 1 && wNotWritten))) ||
                 (p.U_FS == 0 && wNotWritten)));
            // ACC is never out of range: every writer of it stores a clamped result.
            switch (operation)
            {
                case 0: AddAligned(x, 0, fs, rhs, plain); break;
                case 1: SubAligned(x, 0, fs, rhs, plain); break;
                case 2: x.Vmulps(0, fs, rhs); break;
                case 3:
                    x.Vmulps(0, fs, rhs);
                    AddAligned(x, 0, 0, Reg.AccXmm, plain);
                    break;
                default:
                    x.Vmulps(0, fs, rhs);
                    SubAligned(x, 0, Reg.AccXmm, 0, plain);
                    break;
            }
        }

        // A whole VF operand: the register it is cached in, or scratch loaded from memory.
        private static byte OperandVf(X64Emitter x, byte scratch, int register)
        {
            if (_smartVfCache[register] >= 0)
                return (byte)_smartVfCache[register];
            LoadVf(x, scratch, register);
            return scratch;
        }

        private static void ClampVectorAvx(X64Emitter x, byte target, byte source)
        {
            x.VpminsdMem(target, source, Reg.Routines, Routine.ConstMaxFloat);
            x.VpminudMem(target, target, Reg.Routines, Routine.ConstMinFloat);
        }

        private static void AddAligned(X64Emitter x, byte target, byte a, byte b, bool plain)
        {
            if (plain) x.Vaddps(target, a, b);
            else x.AddAlignedAvx(target, a, b, 2, 3, 4, Reg.Routines, SmartV2ConstAlign, SmartV2ConstAlign + (X64Emitter.UseAvx2 ? 16 : 32), SmartV2ConstAlign + 64);
        }

        private static void SubAligned(X64Emitter x, byte target, byte a, byte b, bool plain)
        {
            if (plain) x.Vsubps(target, a, b);
            else x.SubAlignedAvx(target, a, b, 2, 3, 4, Reg.Routines, SmartV2ConstAlign, SmartV2ConstAlign + (X64Emitter.UseAvx2 ? 16 : 32), SmartV2ConstAlign + 64);
        }

        private static void EmitArithmetic(X64Emitter x, in VU0.VU_ICacheEntry p, bool needsMacStatusFlags)
        {
            bool cross = p.UpperIndex is U.ASM_UPPER_OPMULA or U.ASM_UPPER_OPMSUB;
            int variant = ArithmeticVariant(p.UpperIndex, out int operation);
            bool accumulator = cross ? p.UpperIndex == U.ASM_UPPER_OPMULA : variant >= 1 && variant <= 7;
            // The outer product never touches W, so its MAC bits stay clear there.
            int mask = cross ? 14 : p.U_DEST;
            int rhsKind = cross ? 0 : (variant >= 8 ? variant - 6 : variant);
            // A same-VF RHS (MUL vf1, vf1, vf1x) is the FS bits again: taken from the FS
            // register instead of a second load (VF00's broadcast stays a constant).
            bool reuseFs = !cross && rhsKind != 2 && rhsKind != 3 && p.U_FS == p.U_FT &&
                !(rhsKind >= 4 && p.U_FT == 0);
            if (mask != 0)
            {
                if (X64Emitter.UseAvx)
                    EmitArithmeticAvx(x, in p, cross, ref operation, accumulator, variant, rhsKind, mask, reuseFs);
                else
                {
                    if (cross)
                    {
                        // y z x w and z x y w, shuffled straight out of cached registers.
                        if (_smartVfCache[p.U_FS] >= 0)
                            x.Pshufd(0, (byte)_smartVfCache[p.U_FS], 0xC9);
                        else { LoadVf(x, 0, p.U_FS); x.Pshufd(0, 0, 0xC9); }
                        if (_smartVfCache[p.U_FT] >= 0)
                            x.Pshufd(1, (byte)_smartVfCache[p.U_FT], 0xD2);
                        else { LoadVf(x, 1, p.U_FT); x.Pshufd(1, 1, 0xD2); }
                        operation = accumulator ? 2 : 4;
                    }
                    else
                    {
                        LoadVf(x, 0, p.U_FS);
                        if (!reuseFs) LoadArithmeticRhs(x, in p, variant, 1);
                    }

                    // Clamping is the CD recompiler's and the interpreter's: every operand, ACC
                    // and the result, so no Inf or NaN is ever stored or fed to an op. The VU has
                    // neither -- it saturates to +/-max keeping the sign, and max - max is 0 --
                    // and an x86 Inf - Inf or 0 * Inf gives a negative default NaN whose clamp
                    // picks a sign at random. VF registers an earlier op of this run is known to
                    // have left in range need no second clamp; Q is clamped where it is produced.
                    bool fsInRange = ((_smartClampedVf >> p.U_FS) & 1) != 0;
                    bool rhsInRange = rhsKind == 3 || (rhsKind != 2 && ((_smartClampedVf >> p.U_FT) & 1) != 0);
                    // Fast VU math (opt-in, inexact): no operand clamps at all.
                    if (VuFastMath)
                        fsInRange = rhsInRange = true;
                    // Only the lanes read into a kept result -- DEST (x, y, z for the cross forms)
                    // or the one broadcast lane -- need be in range.
                    uint used = VuLaneBits(mask);
                    if (!fsInRange)
                        fsInRange = LanesInRange(p.U_FS, used);
                    if (!rhsInRange && rhsKind != 2)
                        rhsInRange = LanesInRange(p.U_FT, cross || rhsKind <= 1 ? used : 1u << (rhsKind == 4 ? 3 : rhsKind - 5));
                    if (reuseFs)
                    {
                        // Copied around FS's clamp: a clamped FS is clamped in every lane (and the
                        // clamp is lane-wise), so the copy needs none; an unclamped one is the raw
                        // bits a load would give.
                        if (!fsInRange) ClampVector(x, 0);
                        if (rhsKind >= 4) x.Pshufd(1, 0, (byte)((rhsKind == 4 ? 3 : rhsKind - 5) * 0x55));
                        else x.MovdquReg(1, 0);
                        if (fsInRange && !rhsInRange) ClampVector(x, 1);
                    }
                    else
                    {
                        if (!fsInRange) ClampVector(x, 0);
                        if (!rhsInRange) ClampVector(x, 1);
                    }
                    // An addend that is +0 in every lane written leaves the other one whole under
                    // alignment and is itself +0 after it, so the aligned sum is the plain one
                    // (VF00's x/y/z: the ADDx/SUBx "move" idioms) -- as VU1's EmitArithmetic.
                    bool wNotWritten = (mask & 1) == 0;
                    bool zeroAddend = !cross && (operation == 0 || operation == 1) &&
                        ((p.U_FT == 0 && (rhsKind is >= 5 and <= 7 || (rhsKind <= 1 && wNotWritten))) ||
                         (p.U_FS == 0 && wNotWritten));
                    // ACC needs no clamp: every writer of it -- these recompilers, the CD
                    // recompiler, the interpreters and the EE's macro forms -- stores a clamped
                    // result, and nothing moves raw bits into it, so it never holds exponent 255.
                    switch (operation)
                    {
                        case 0: if (!zeroAddend) AlignAddends(x, 0, 1, 2, 3, 4); x.Addps(0, 1); break;
                        case 1: if (!zeroAddend) AlignAddends(x, 0, 1, 2, 3, 4); x.Subps(0, 1); break;
                        case 2: x.Mulps(0, 1); break;
                        case 3:
                            // MADD: product + ACC (addition commutes bit-exactly).
                            x.Mulps(0, 1);
                            x.MovdquReg(2, Reg.AccXmm);
                            AlignAddends(x, 0, 2, 1, 3, 4);
                            x.Addps(0, 2);
                            break;
                        default:
                            x.MovdquReg(2, Reg.AccXmm);
                            x.Mulps(0, 1);
                            AlignAddends(x, 2, 0, 1, 3, 4);
                            x.Subps(2, 0);
                            x.MovdquReg(0, 2);
                            break;
                    }
                }

                // The packed compares, the STATUS derivation and the ring write are the
                // most expensive thing an arithmetic pair does, and are skipped outright
                // when nothing can observe the result. They read the raw result, before
                // its clamp.
                // No result clamp: every operand is in range (clamped or known) and the
                // chain runs with MXCSR 0xFFC0 -- round toward zero, overflow masked,
                // FTZ/DAZ -- where a masked overflow delivers +/-FLT_MAX, never Inf, and
                // finite operands make no NaN (same as VU1's EmitArithmetic).
                if (needsMacStatusFlags)
                    EmitMacBits(x, mask, 0);
                if (accumulator)
                {
                    // ACC lives in its register for the whole run and is written back
                    // only when leaving (SmartMaterialize).
                    if (mask == 15) x.MovdquReg(Reg.AccXmm, 0);
                    else x.Blendps(Reg.AccXmm, 0, BlendMask(mask));
                }
                else StoreVector(x, p.U_FD, mask);
            }
            else if (needsMacStatusFlags)
            {
                x.Xor32RegReg(R8, R8);
                x.Xor32RegReg(RDX, RDX);
            }

            if (needsMacStatusFlags)
            {
                if (_smartStickyOnly)
                {
                    // Sticky STATUS is cumulative, but this producer was proven to be
                    // superseded before any reader can observe its current MAC/STATUS.
                    // Keep only its sticky contribution: EmitMacBits left the nibble in RDX.
                    x.Shl32Imm(RDX, 6);
                    x.Or32MemReg(Reg.Vu, Vu.STATUS, RDX);
                }
                else
                {
                    PublishMacStatus(x);
                }
            }
        }

        // The MAC word for the result into R8 and the STATUS nibble into RDX: Z|S|U|O as
        // dword masks (the raw result's own sign survives the signed saturating packs),
        // packed to one byte per lane per condition -- exactly the MAC nibble layout -- so
        // ONE PMOVMSKB is the MAC word, and each condition's dword being non-zero is its
        // STATUS bit. The chain runs with MXCSR FTZ + DAZ, so an FMAC result is never
        // denormal: underflow can never be set and zero is exactly |result| == 0. Every
        // mask is a canonical 0 / -1 dword (the sign by PSRAD), so the saturating packs
        // keep them exact: Z|S|O|O bytes, and the lane table zeroes the second O copy,
        // which sits where U belongs.
        private static void EmitMacBits(X64Emitter x, int mask, byte result)
        {
            x.Pshufd(2, result, 0x1B);
            bool compact = X64Emitter.UseAvx && !VuFastMath;
            if (compact)
            {
                // In-range operands under round-toward-zero never give more than +/-FLT_MAX
                // (a masked overflow delivers it), so O is never set either: Z|S|0|0 bytes. The
                // sign byte keeps bit 7 of the value itself, which is all the lane table takes.
                x.VcmpeqpsMem(4, 2, Reg.Routines, SmartV2ConstZero);
                x.Packssdw(4, 2);
                x.VpacksswbMem(4, 4, Reg.Routines, SmartV2ConstZero);
            }
            else
            {
                x.MovdquReg(3, 2);
                x.PandMem(3, Reg.Routines, SmartConstAbsMask);
                x.PxorXmm(4, 4); x.Pcmpeqd(4, 3);                                         // zero
                x.PcmpgtdMem(3, Reg.Routines, Routine.ConstMaxFloat);                     // overflow
                x.PsradImm(2, 31);                                                         // sign
                x.Packssdw(4, 2);                                                          // Z, S
                x.Packssdw(3, 3);                                                          // O, O
                x.Packsswb(4, 3);
            }
            x.PandMem(4, Reg.Routines, SmartV2ConstMacLanes + mask * 16);
            // A sticky-only producer never reads the MAC word.
            if (!_smartStickyOnly)
                x.Pmovmskb(R8, 4);
            if (compact) x.VpcmpeqdMem(5, 4, Reg.Routines, SmartV2ConstZero);
            else { x.PxorXmm(5, 5); x.Pcmpeqd(5, 4); }
            x.Movmskps(RDX, 5); x.Xor32Imm(RDX, 0xF);
        }

        // Publishes MAC and STATUS for this pair and queues them in the four-deep flag
        // pipe, readable four cycles later. R8 holds the MAC word, RDX the STATUS nibble.
        // VU0's committed flags live in its register file, where the macro path seeds and
        // reads them.
        private static void PublishMacStatus(X64Emitter x)
        {
            x.MovMem32(Reg.Vu, Vu.MAC, R8);
            // The nibble is in RDX; nibble * 0x41 is the nibble and its sticky copy in one
            // instruction (the two never overlap). The new STATUS is built in RDX -- the
            // pipe slot's value -- and stored once.
            x.Imul32RegRegImm32(RAX, RDX, 0x41);
            x.Mov32(RDX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RDX, 0xFF0);
            x.Or32RegReg(RDX, RAX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RDX);
            // Every writer of NextFlagWrite stores it masked. R11 keeps FlagCycle for the
            // evict test and the new slot's ready cycle.
            x.Mov32(R9, Reg.Vu, Vu.NextFlagWrite);
            x.Mov64(R11, Reg.Vu, Vu.FlagCycle);
            x.Mov64BaseIndexScale8Disp32(RAX, Reg.Vu, R9, Vu.FlagReady);
            x.Cmp64RegReg(RAX, R11);
            int notReady = x.JgRel32Placeholder();
            x.Cmp64(RAX, Reg.Vu, Vu.CommittedFlagReady);
            int older = x.JleRel32Placeholder();
            x.MovMem64(Reg.Vu, Vu.CommittedFlagReady, RAX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, R9, Vu.MacPipe);
            x.MovMem32(Reg.Vu, Vu.CommittedMac, RCX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, R9, Vu.StatusPipe);
            x.MovMem32(Reg.Vu, Vu.CommittedStatus, RCX);
            x.PatchRel32(notReady, x.Position);
            x.PatchRel32(older, x.Position);
            x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.MacPipe, R8);
            x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.StatusPipe, RDX);
            x.Lea64(RAX, R11, 4);
            x.MovMem64BaseIndexScale8Disp32(Reg.Vu, R9, Vu.FlagReady, RAX);
            x.Add32Imm(R9, 1); x.And32Imm(R9, 3);
            x.MovMem32(Reg.Vu, Vu.NextFlagWrite, R9);
        }

        private static void EmitConversion(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            if (p.U_FT == 0 || p.U_DEST == 0) return;
            bool toFloat = p.UpperIndex >= U.ASM_UPPER_ITOF0;
            int kind = p.UpperIndex - (toFloat ? U.ASM_UPPER_ITOF0 : U.ASM_UPPER_FTOI0);
            int fraction = kind switch { 1 => 12, 2 => 15, 3 => 4, _ => 0 };

            // FTOI0 reads its source in place when it is held in a register: there is no
            // scale to apply, so XMM0 would only be a copy.
            byte src = 0;
            if (!toFloat && fraction == 0 && _smartVfCache[p.U_FS] >= 0)
                src = (byte)_smartVfCache[p.U_FS];
            else
                LoadVf(x, 0, p.U_FS);
            if (toFloat) x.Cvtdq2ps(0, 0);
            if (fraction != 0)
            {
                int scale = (toFloat ? 3 : 0) + (fraction == 4 ? 0 : fraction == 12 ? 1 : 2);
                x.MulpsMem(0, Reg.Routines, SmartConstScale + scale * 16);
            }
            if (!toFloat)
            {
                // Out-of-range magnitudes saturate to the signed 32-bit limit rather
                // than producing the x86 integer indefinite value. CVTTPS2DQ already gives
                // 0x80000000 -- the negative limit -- for every out-of-range or NaN lane, so
                // only a positive lane past 2^31 needs fixing: its bits, as a signed
                // integer, exceed 0x4EFFFFFF exactly then, and XOR with that all-ones
                // compare turns 0x80000000 into 0x7FFFFFFF.
                x.Cvttps2dq(1, src);
                x.MovdquReg(3, src);
                x.PcmpgtdMem(3, Reg.Routines, SmartConstFtoiLimit);
                x.PxorXmm(1, 3);
                StoreVectorFrom(x, p.U_FT, p.U_DEST, 1);
                return;
            }
            StoreVector(x, p.U_FT, p.U_DEST);
        }

        // MAX/MINI compare as sign-magnitude integers, which is what the VU does and
        // what makes them safe on denormals the FPU would flush.
        private static void EmitMinMax(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            if (p.U_FD == 0 || p.U_DEST == 0) return;
            bool min = p.UpperIndex >= U.ASM_UPPER_MINI;
            int variant = p.UpperIndex - (min ? U.ASM_UPPER_MINI : U.ASM_UPPER_MAX);

            LoadVf(x, 0, p.U_FS);
            if (variant == 1)
            {
                x.MovdXmmFromMem32(1, Reg.Vu, Vu.I);
                x.Pshufd(1, 1, 0);
            }
            else if (variant >= 2 && _smartVfCache[p.U_FT] >= 0)
                x.Pshufd(1, (byte)_smartVfCache[p.U_FT], (byte)((variant == 2 ? 3 : variant - 3) * 0x55));
            else
            {
                LoadVf(x, 1, p.U_FT);
                if (variant >= 2) x.Pshufd(1, 1, (byte)((variant == 2 ? 3 : variant - 3) * 0x55));
            }

            if (X64Emitter.UseAvx)
            {
                // The select's sign bit: a > b as signed integers, inverted where both are
                // negative.
                x.Vpand(3, 0, 1);
                x.Vpcmpgtd(4, 0, 1);
                x.Vpxor(4, 4, 3);
                if (min) x.Vblendvps(0, 0, 1, 4);
                else x.Vblendvps(0, 1, 0, 4);
                StoreVector(x, p.U_FD, p.U_DEST);
                return;
            }
            x.MovdquReg(3, 0); x.PandXmm(3, 1); x.PsradImm(3, 31);
            x.MovdquReg(4, 0); x.Pcmpgtd(4, 1); x.PxorXmm(4, 3);
            if (min) { x.Pcmpeqd(5, 5); x.PxorXmm(4, 5); }
            x.PandXmm(0, 4); x.PandnXmm(4, 1); x.PorXmm(0, 4);
            StoreVector(x, p.U_FD, p.U_DEST);
        }

        // CLIP compares |x| |y| |z| against the W of FT, shifting six new bits into the
        // 24-bit clipping history: all three lanes at once -- FS > |W| and (FS ^ sign) >
        // |W| as two packed signed compares -- and the six bits interleaved through a
        // 64-entry table in the chain image: index = over | under << 3.
        private static void EmitClip(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            if (_smartVfCache[p.U_FT] >= 0)
                x.Pextrd(RCX, (byte)_smartVfCache[p.U_FT], 3);
            else
                x.Mov32(RCX, Reg.Vu, Vu.VF + p.U_FT * 16 + 12);
            x.And32Imm(RCX, 0x7FFFFFFF);
            x.Test32Imm(RCX, 0x7F800000);
            int normal = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RCX, 0x007FFFFF);
            x.PatchRel32(normal, x.Position);

            x.MovdXmmFromReg32(1, RCX);
            x.Pshufd(1, 1, 0);
            LoadVf(x, 0, p.U_FS);
            x.MovdquReg(2, 0);
            x.Pcmpgtd(2, 1);
            x.PxorMem(0, Reg.Routines, SmartConstSign);
            x.Pcmpgtd(0, 1);
            x.Movmskps(RAX, 2);
            x.And32Imm(RAX, 7);
            x.Movmskps(RCX, 0);
            x.And32Imm(RCX, 7);
            x.Shl32Imm(RCX, 3);
            x.Or32RegReg(RCX, RAX);
            // movzx r8d, byte ptr [r14 + rcx + SmartClipTable]
            x.Code.Add(0x45); x.Code.Add(0x0F); x.Code.Add(0xB6); x.Code.Add(0x84); x.Code.Add(0x0E);
            x.Code.AddI32(SmartClipTable);

            x.Mov32(RAX, Reg.Vu, Vu.CLIP);
            x.Shl32Imm(RAX, 6);
            x.Or32RegReg(R8, RAX);
            x.And32Imm(R8, 0xFFFFFF);
            // Only latches observe it: the history register, not the pipe.
            if (_smartSkipClipRing) x.MovMem32(Reg.Vu, Vu.CLIP, R8);
            else PublishClip(x);
        }

        // The flag rings are four deep and rotated by NextFlagWrite/NextClipWrite, so
        // writing a slot evicts the entry four writes old. Eviction is the only moment a
        // ready value can be lost, and every reader scans the live slots before falling
        // back to the committed value, so capturing the outgoing entry here leaves the
        // candidate set exactly the same.
        private static void FoldEvictedFlagSlot(X64Emitter x, X64Reg slot)
        {
            x.Mov64BaseIndexScale8Disp32(RAX, Reg.Vu, slot, Vu.FlagReady);
            x.Cmp64(RAX, Reg.Vu, Vu.FlagCycle);
            int notReady = x.JgRel32Placeholder();
            x.Cmp64(RAX, Reg.Vu, Vu.CommittedFlagReady);
            int older = x.JleRel32Placeholder();
            x.MovMem64(Reg.Vu, Vu.CommittedFlagReady, RAX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, slot, Vu.MacPipe);
            x.MovMem32(Reg.Vu, Vu.CommittedMac, RCX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, slot, Vu.StatusPipe);
            x.MovMem32(Reg.Vu, Vu.CommittedStatus, RCX);
            x.PatchRel32(notReady, x.Position);
            x.PatchRel32(older, x.Position);
        }

        private static void FoldEvictedClipSlot(X64Emitter x, X64Reg slot)
        {
            x.Mov64BaseIndexScale8Disp32(RAX, Reg.Vu, slot, Vu.ClipReady);
            x.Cmp64(RAX, Reg.Vu, Vu.FlagCycle);
            int notReady = x.JgRel32Placeholder();
            x.Cmp64(RAX, Reg.Vu, Vu.CommittedClipReady);
            int older = x.JleRel32Placeholder();
            x.MovMem64(Reg.Vu, Vu.CommittedClipReady, RAX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, slot, Vu.ClipPipe);
            x.MovMem32(Reg.Vu, Vu.CommittedClip, RCX);
            x.PatchRel32(notReady, x.Position);
            x.PatchRel32(older, x.Position);
        }

        private static void PublishClip(X64Emitter x)
        {
            x.MovMem32(Reg.Vu, Vu.CLIP, R8);
            x.Mov32(R9, Reg.Vu, Vu.NextClipWrite); x.And32Imm(R9, 3);
            FoldEvictedClipSlot(x, R9);
            x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.ClipPipe, R8);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle); x.Add64Imm(RAX, 4);
            x.MovMem64BaseIndexScale8Disp32(Reg.Vu, R9, Vu.ClipReady, RAX);
            x.Add32Imm(R9, 1); x.And32Imm(R9, 3);
            x.MovMem32(Reg.Vu, Vu.NextClipWrite, R9);
        }
    }
}
