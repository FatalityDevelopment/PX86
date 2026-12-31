using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using U = global::PX86.MicroUpperAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        private static bool SupportsUpper(int op) => op >= 0 && op <= U.ASM_UPPER_SUBz;

        // Which VF register the upper half writes, or 0 for none. Uses the
        // interpreter's own classification so both cores agree on every pair.
        private static int UpperTarget(in VU1.VU_ICacheEntry p)
        {
            VU1.VU_ICacheEntry local = p;
            return VU1.UpperVectorWrite(p.UpperIndex, ref local);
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

        private static bool EmitUpper(X64Emitter x, in VU1.VU_ICacheEntry p, bool needsMacStatusFlags)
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
            x.PminsdMem(value, Reg.Routines, _smartV2Emit ? SmartV2NearMaxFloat : Routine.ConstMaxFloat);
            x.PminudMem(value, Reg.Routines, _smartV2Emit ? SmartV2NearMinFloat : Routine.ConstMinFloat);
        }

        // The FMAC adder aligns the smaller-exponent addend to the larger one's LSB by
        // truncation -- no guard bits -- and only then adds, rounding toward zero. x86
        // rounds the exact sum instead, which differs whenever the signs differ and the
        // smaller addend has bits below that LSB. Microcode relies on it: it can build
        // GIF tags' NREG/PRIM word as ((C - x) - C) + x + k with C = 1.5 * 2^39, and only
        // the aligned subtraction gives NREG 3 (x86 gave 2 and the GIF read vertices as
        // A+D register writes). Per lane, d = max(e_other - e_self, 0) and the keep mask
        // is cvttps2dq(-2^d): the bits at or above the other addend's LSB, all ones for
        // the larger addend, 0x80000000 from d = 31 up. An addend wholly below the other's
        // LSB (d >= 24) becomes zero. Both addends must be clamped (no exponent 255).
        private static void AlignAddends(X64Emitter x, byte a, byte b, byte t1, byte t2, byte t3)
        {
            if (VuFastMath && _smartV2Emit)
                return;
            if (X64Emitter.UseAvx)
            {
                x.AlignAddendsAvx(a, b, t1, t2, t3, Reg.Routines, Routine.ConstAlign, Routine.ConstAlign + (X64Emitter.UseAvx2 ? 16 : 32),
                    Routine.ConstAlign + 48, Routine.ConstAlign + 64);
                return;
            }
            x.MovdquReg(t1, a);
            x.PandMem(t1, Reg.Routines, Routine.ConstAlign);
            x.MovdquReg(t2, b);
            x.PandMem(t2, Reg.Routines, Routine.ConstAlign);
            x.MovdquReg(t3, t1);
            x.Psubd(t3, t2);
            x.Psubd(t2, t1);
            x.PmaxsdMem(t2, Reg.Routines, Routine.ConstAlign + 48);
            x.PmaxsdMem(t3, Reg.Routines, Routine.ConstAlign + 48);
            x.MovdquLoad(t1, Reg.Routines, Routine.ConstAlign + 16);
            x.Pcmpgtd(t1, t2);
            x.PandXmm(a, t1);
            x.PadddMem(t2, Reg.Routines, Routine.ConstAlign + 32);
            x.Cvttps2dq(t2, t2);
            x.PandXmm(a, t2);
            x.MovdquLoad(t1, Reg.Routines, Routine.ConstAlign + 16);
            x.Pcmpgtd(t1, t3);
            x.PandXmm(b, t1);
            x.PadddMem(t3, Reg.Routines, Routine.ConstAlign + 32);
            x.Cvttps2dq(t3, t3);
            x.PandXmm(b, t3);
        }

        private static void LoadArithmeticRhs(X64Emitter x, in VU1.VU_ICacheEntry p, int variant, byte target)
        {
            int rhs = variant >= 8 ? variant - 6 : variant;
            if (rhs is 2 or 3)
            {
                if (_smartEmit)
                {
                    // SmartVU1 spends XMM7/XMM8 on two more hot VF registers. I and Q
                    // are scalar and comparatively cold, so load/broadcast them only at
                    // the instructions that actually consume them.
                    LoadBroadcast(x, target, Reg.Vu, rhs == 2 ? Vu.I : Vu.Q);
                }
                else
                {
                    x.Pshufd(target, rhs == 2 ? Reg.IXmm : Reg.QXmm, 0);
                }
            }
            else if (rhs >= 4 && _smartV2Emit && p.U_FT == 0)
            {
                // VF00 is (0, 0, 0, 1) always: a broadcast of it is a constant.
                x.MovdquLoad(target, Reg.Routines, rhs == 4 ? SmartV2ConstOne : SmartV2ConstZero);
            }
            else if (rhs >= 4 && _smartEmit && _smartVfCache[p.U_FT] >= 0)
            {
                // Broadcast straight out of the cached register.
                x.Pshufd(target, (byte)_smartVfCache[p.U_FT], (byte)((rhs == 4 ? 3 : rhs - 5) * 0x55));
            }
            else if (rhs >= 4 && _smartV2Emit)
                LoadBroadcast(x, target, VfBase(p.U_FT), VfDisp(p.U_FT) + (rhs == 4 ? 3 : rhs - 5) * 4);
            else
            {
                LoadVf(x, target, p.U_FT);
                if (rhs >= 4) x.Pshufd(target, target, (byte)((rhs == 4 ? 3 : rhs - 5) * 0x55));
            }
        }

        private static void LoadBroadcast(X64Emitter x, byte target, X64Reg at, int disp)
        {
            if (_smartV2Emit && X64Emitter.UseAvx)
            {
                x.VbroadcastssMem(target, at, disp);
                return;
            }
            x.MovdXmmFromMem32(target, at, disp);
            x.Pshufd(target, target, 0);
        }

        // smartV2's operands and operation in VEX forms: cached VF registers and ACC are read
        // in place instead of copied first, and the aligned adder masks only the smaller
        // addend. The same clamps and the same bits as the SSE sequence; the raw result is
        // left in the target register, which is written last.
        private static void EmitArithmeticAvx(X64Emitter x, in VU1.VU_ICacheEntry p, bool cross, ref int operation,
            bool accumulator, int variant, int rhsKind, int mask, bool reuseFs, byte target)
        {
            uint used = VuLaneBits(mask);
            bool fsInRange = VuFastMath || ((_smartClampedVf >> p.U_FS) & 1) != 0 || LanesInRange(p.U_FS, used);
            bool rhsInRange = VuFastMath || rhsKind == 3 ||
                (rhsKind != 2 && (((_smartClampedVf >> p.U_FT) & 1) != 0 ||
                    LanesInRange(p.U_FT, cross || rhsKind <= 1 ? used : 1u << (rhsKind == 4 ? 3 : rhsKind - 5))));

            // A product with an in-range operand still in memory reads it there.
            if (!cross && !reuseFs && (operation == 2 || operation >= 3 && !(rhsKind == 4 && p.U_FT == 0)))
            {
                bool fsHeld = _smartVfCache[p.U_FS] >= 0, ftHeld = _smartVfCache[p.U_FT] >= 0;
                int from = -1;
                byte other = 0;
                if (rhsKind <= 1 && !ftHeld && rhsInRange && (fsHeld || !fsInRange))
                {
                    from = p.U_FT;
                    other = OperandVf(x, 0, p.U_FS);
                    if (!fsInRange)
                    {
                        ClampVectorAvx(x, 0, other);
                        other = 0;
                    }
                }
                else if (!fsHeld && fsInRange)
                {
                    from = p.U_FS;
                    if (rhsKind <= 1) other = OperandVf(x, 1, p.U_FT);
                    else
                    {
                        LoadArithmeticRhs(x, in p, variant, 1);
                        other = 1;
                    }
                    if (!rhsInRange)
                    {
                        ClampVectorAvx(x, 1, other);
                        other = 1;
                    }
                }
                if (from >= 0)
                {
                    x.VmulpsMem(operation == 2 ? target : (byte)0, other, VfBase(from), VfDisp(from));
                    if (operation == 3) AddAligned(x, target, 0, Reg.AccXmm, VuFastMath);
                    else if (operation == 4) SubAligned(x, target, Reg.AccXmm, 0, VuFastMath);
                    return;
                }
            }

            byte fs = OperandVf(x, 0, p.U_FS), rhs;
            // MADDw/MSUBw by VF00 (w = 1.0): the product is FS itself. Only a denormal FS
            // differs from it (the multiply flushes it to its signed zero), and the aligned
            // adder reads the two alike: both have exponent 0, and it adds under DAZ.
            if (!cross && rhsKind == 4 && p.U_FT == 0 && operation >= 3 && !VuFastMath)
            {
                if (!fsInRange)
                {
                    ClampVectorAvx(x, 0, fs);
                    fs = 0;
                }
                if (operation == 3) AddAligned(x, target, fs, Reg.AccXmm, false);
                else SubAligned(x, target, Reg.AccXmm, fs, false);
                return;
            }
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
                case 0: AddAligned(x, target, fs, rhs, plain); break;
                case 1: SubAligned(x, target, fs, rhs, plain); break;
                case 2: x.Vmulps(target, fs, rhs); break;
                case 3:
                    x.Vmulps(0, fs, rhs);
                    AddAligned(x, target, 0, Reg.AccXmm, plain);
                    break;
                default:
                    x.Vmulps(0, fs, rhs);
                    SubAligned(x, target, Reg.AccXmm, 0, plain);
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
            x.VpminsdMem(target, source, Reg.Routines, SmartV2NearMaxFloat);
            x.VpminudMem(target, target, Reg.Routines, SmartV2NearMinFloat);
        }

        private static void AddAligned(X64Emitter x, byte target, byte a, byte b, bool plain)
        {
            if (plain) x.Vaddps(target, a, b);
            else x.AddAlignedAvx(target, a, b, 2, 3, 4, Reg.Routines, SmartV2NearExponent, SmartV2NearAlignShift, SmartV2NearShiftMax);
        }

        private static void SubAligned(X64Emitter x, byte target, byte a, byte b, bool plain)
        {
            if (plain) x.Vsubps(target, a, b);
            else x.SubAlignedAvx(target, a, b, 2, 3, 4, Reg.Routines, SmartV2NearExponent, SmartV2NearAlignShift, SmartV2NearShiftMax);
        }

        private static void EmitArithmetic(X64Emitter x, in VU1.VU_ICacheEntry p, bool needsMacStatusFlags)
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
                !(_smartV2Emit && rhsKind >= 4 && p.U_FT == 0);
            if (mask != 0)
            {
                bool avx = _smartV2Emit && X64Emitter.UseAvx;
                // A whole result nothing else reads goes straight to the register that holds
                // its destination.
                int direct = !avx || mask != 15 || needsMacStatusFlags ? -1
                    : accumulator ? Reg.AccXmm : p.U_FD != 0 ? _smartVfCache[p.U_FD] : -1;
                if (avx)
                    EmitArithmeticAvx(x, in p, cross, ref operation, accumulator, variant, rhsKind, mask, reuseFs,
                        direct >= 0 ? (byte)direct : (byte)0);
                else
                {
                    if (cross)
                    {
                        // y z x w and z x y w, shuffled straight out of cached registers.
                        if (_smartEmit && _smartVfCache[p.U_FS] >= 0)
                            x.Pshufd(0, (byte)_smartVfCache[p.U_FS], 0xC9);
                        else { LoadVf(x, 0, p.U_FS); x.Pshufd(0, 0, 0xC9); }
                        if (_smartEmit && _smartVfCache[p.U_FT] >= 0)
                            x.Pshufd(1, (byte)_smartVfCache[p.U_FT], 0xD2);
                        else { LoadVf(x, 1, p.U_FT); x.Pshufd(1, 1, 0xD2); }
                        operation = accumulator ? 2 : 4;
                    }
                    else
                    {
                        LoadVf(x, 0, p.U_FS);
                        if (!reuseFs) LoadArithmeticRhs(x, in p, variant, 1);
                    }

                    // Every backend clamps the same way: every operand, ACC and the result, so no
                    // Inf or NaN is ever stored or fed to an op. The VU has neither -- it saturates
                    // to +/-max keeping the sign, and max - max is 0 -- and an x86 Inf - Inf or
                    // 0 * Inf gives a negative default NaN whose clamp picks a sign at random.
                    // smartVU/smartV2 know at compile time which VF registers an earlier op left
                    // in range, and skip clamping those again. Q is clamped where it is produced.
                    bool fsInRange = _smartEmit && ((_smartClampedVf >> p.U_FS) & 1) != 0;
                    bool rhsInRange = _smartEmit &&
                        (rhsKind == 3 || (rhsKind != 2 && ((_smartClampedVf >> p.U_FT) & 1) != 0));
                    // Fast VU math (opt-in, inexact): no operand clamps at all.
                    if (VuFastMath && _smartV2Emit)
                        fsInRange = rhsInRange = true;
                    // smartV2: only the lanes this op reads into a kept result -- its DEST lanes
                    // (x, y, z for the cross forms), or the one broadcast lane -- need be in range;
                    // whatever the others hold is blended away and flags only cover DEST.
                    if (_smartV2Emit)
                    {
                        uint used = VuLaneBits(mask);
                        if (!fsInRange)
                            fsInRange = LanesInRange(p.U_FS, used);
                        if (!rhsInRange && rhsKind != 2)
                            rhsInRange = LanesInRange(p.U_FT, cross || rhsKind <= 1 ? used : 1u << (rhsKind == 4 ? 3 : rhsKind - 5));
                    }
                    if (reuseFs)
                    {
                        // Copied before FS's lane-limited range proof is relied on: a clamped FS
                        // is clamped in every lane (and the clamp is lane-wise), so the copy needs
                        // none; an unclamped one is the raw bits a load would give.
                        byte lane = (byte)((rhsKind == 4 ? 3 : rhsKind - 5) * 0x55);
                        if (!fsInRange) ClampVector(x, 0);
                        if (rhsKind >= 4) x.Pshufd(1, 0, lane);
                        else x.MovdquReg(1, 0);
                        if (fsInRange && !rhsInRange) ClampVector(x, 1);
                    }
                    else
                    {
                        if (!fsInRange) ClampVector(x, 0);
                        if (!rhsInRange) ClampVector(x, 1);
                    }
                    // smartV2: an addend that is +0 in every lane written leaves the other one
                    // whole under alignment and is itself +0 after it, so the aligned sum is the
                    // plain one (VF00's x/y/z: the ADDx/SUBx "move" idioms, ADDq vf, vf0, q).
                    // ACC is clamped already when every path here last wrote it in full.
                    bool wNotWritten = (mask & 1) == 0;
                    bool zeroAddend = _smartV2Emit && !cross && (operation == 0 || operation == 1) &&
                        ((p.U_FT == 0 && (rhsKind is >= 5 and <= 7 || (rhsKind <= 1 && wNotWritten))) ||
                         (p.U_FS == 0 && wNotWritten));
                    // ACC is never out of range: every writer of it (the recompilers, the
                    // interpreters, the EE's macro forms) stores a clamped result and nothing moves
                    // raw bits into it -- so smartV2 skips its clamp outright.
                    bool accInRange = _smartV2Emit;
                    switch (operation)
                    {
                        case 0: if (!zeroAddend) AlignAddends(x, 0, 1, 2, 3, 4); x.Addps(0, 1); break;
                        case 1: if (!zeroAddend) AlignAddends(x, 0, 1, 2, 3, 4); x.Subps(0, 1); break;
                        case 2: x.Mulps(0, 1); break;
                        case 3:
                            // MADD: product + ACC (addition commutes bit-exactly).
                            x.Mulps(0, 1);
                            x.MovdquReg(2, Reg.AccXmm);
                            if (!accInRange) ClampVector(x, 2);
                            AlignAddends(x, 0, 2, 1, 3, 4);
                            x.Addps(0, 2);
                            break;
                        default:
                            x.MovdquReg(2, Reg.AccXmm);
                            if (!accInRange) ClampVector(x, 2);
                            x.Mulps(0, 1);
                            AlignAddends(x, 2, 0, 1, 3, 4);
                            x.Subps(2, 0);
                            x.MovdquReg(0, 2);
                            break;
                    }
                }

                // The packed compares, the STATUS derivation, the ring write and the
                // evict fold come to roughly fifty instructions -- the most expensive
                // thing an arithmetic pair does -- and are skipped outright when
                // nothing in the program can observe the result. They read the raw
                // result, before its clamp.
                // No result clamp: every operand above is in range (clamped or known), and
                // the VU chains run with MXCSR 0xFFC0 -- round toward zero, overflow masked,
                // FTZ/DAZ. A masked overflow under round-toward-zero delivers +/-FLT_MAX,
                // never Inf, and finite operands make no NaN, so the result is already in
                // range and a PMINSD/PMINUD pair here would never change a bit.
                bool byWay = needsMacStatusFlags && _smartV2Emit && _smartFlagWays != FlagWaysBoth && SmartV2CompactMac;
                if (needsMacStatusFlags && !byWay)
                    EmitMacBits(x, mask, 0);
                if (direct >= 0) { }
                else if (accumulator && _smartEmit)
                {
                    // smartVU keeps ACC in its register mirror for the whole run and writes
                    // it back only when leaving (SmartMaterialize).
                    if (mask == 15) x.MovdquReg(Reg.AccXmm, 0);
                    else x.Blendps(Reg.AccXmm, 0, BlendMask(mask));
                }
                else if (accumulator)
                {
                    if (mask == 15) x.MovdquReg(Reg.AccXmm, 0);
                    else x.Blendps(Reg.AccXmm, 0, BlendMask(mask));
                    x.MovdquStore(Reg.Vu, Vu.ACC, Reg.AccXmm);
                }
                else StoreVector(x, p.U_FD, mask);
                if (byWay)
                {
                    if (_smartFlagsAfterLower && _smartFlagWays != FlagWaysNone)
                        _smartLateFlags = mask;
                    else
                        EmitFlagsByWay(x, mask);
                    return;
                }
            }
            else if (needsMacStatusFlags)
            {
                x.Xor32RegReg(R8, R8);
                if (_smartV2Emit)
                    x.Xor32RegReg(RDX, RDX);
            }

            if (needsMacStatusFlags)
            {
                if (_smartEmit && _smartStickyOnly)
                {
                    // Sticky STATUS is cumulative, but this producer was proven to be
                    // superseded before any reader can observe its current MAC/STATUS.
                    // Keep only its sticky contribution and skip MAC/STATUS memory writes,
                    // the four-deep ring, ready-cycle stamping and eviction folding.
                    AccumulateStickyStatus(x);
                }
                else if (!(_smartEmit && _smartSkipFlagRing))
                {
                    PublishMacStatus(x);
                }
            }
        }

        // MAC and STATUS of the result in XMM0, where only one way out of the branch sees them: out
        // of line on that way. The other way owes STATUS its sticky Z and S alone, which this
        // changes only while one of them is still clear.
        private static void EmitFlagsByWay(X64Emitter x, int mask)
        {
            bool stopOnly = _smartFlagsAtStopOnly, fold = _smartFoldFlags, inline = _smartFlagClockInline;
            int now = _smartFlagNow;
            void Publish()
            {
                _smartMacDemand = 0xFFFF;
                _smartFlagsAtStopOnly = stopOnly;
                _smartFoldFlags = fold;
                _smartFlagClockInline = inline;
                _smartFlagNow = now;
                EmitMacBits(x, mask, 0);
                PublishMacStatus(x);
            }
            const int StickyZS = 0xC0;
            int seen = -1;
            if (_smartFlagWays != FlagWaysNone)
            {
                x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                seen = _smartFlagWays == FlagWaysTaken ? x.JnzRel32Placeholder() : x.JzRel32Placeholder();
            }
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RAX, StickyZS);
            x.Cmp32Imm(RAX, StickyZS);
            int sticky = x.JnzRel32Placeholder();
            int on = x.Position;
            x.AddColdPath(sticky, _ =>
            {
                if (seen >= 0) x.PatchRel32(seen, x.Position);
                Publish();
                x.PatchRel32(x.JmpRel32Placeholder(), on);
            });
        }

        // Builds the MAC word for the result in XMM0 into R8: sign, zero, underflow
        // and overflow, one nibble per condition. The lanes are reversed once so
        // MOVMSKPS produces the VU's xyzw bit order directly.
        private static void EmitMacBits(X64Emitter x, int mask, byte result)
        {
            if (_smartV2Emit && _smartMacDemand != 0xFFFF && !_smartStickyOnly && _smartSkipFlagRing &&
                _smartUpperLatch >= 0)
            {
                // smartV2, a producer only latched FMANDs with constant masks read: build
                // just the bits they keep. Bits of unwritten lanes are zero; U never sets.
                int need = _smartMacDemand & mask * 0x1111 & 0xF0FF;
                if (need == 0)
                {
                    x.Xor32RegReg(R8, R8);
                    return;
                }
                int group = (need & ~0xF0) == 0 ? 4 : (need & ~0xF) == 0 ? 0 : -1;
                if (group >= 0)
                {
                    // S is the sign (MOVMSKPS of the value), Z is == 0 (CMPEQPS against
                    // zero; FTZ leaves no denormal result, and NaN compares unequal).
                    int bits = (need >> group) & 0xF;
                    bool single = (bits & (bits - 1)) == 0;
                    byte src = result;
                    if (!single)
                    {
                        x.Pshufd(2, result, 0x1B);
                        src = 2;
                    }
                    if (group == 0)
                    {
                        x.PxorXmm(3, 3);
                        x.Cmpps(3, src, 0);
                        src = 3;
                    }
                    x.Movmskps(R8, src);
                    if (single)
                    {
                        // MAC bit (group + k) is lane 3 - k; MOVMSKPS put lane l at bit l.
                        int k = System.Numerics.BitOperations.TrailingZeroCount(bits);
                        int lane = 3 - k;
                        int shift = group + k - lane;
                        if (shift > 0) x.Shl32Imm(R8, (byte)shift);
                        else if (shift < 0) x.Shr32Imm(R8, (byte)-shift);
                    }
                    else if (group != 0)
                        x.Shl32Imm(R8, (byte)group);
                    x.And32Imm(R8, need);
                    return;
                }
            }
            if (_smartV2Emit)
            {
                // smartV2: the same four conditions, packed. Z|S|U|O as dword masks (the
                // raw result's own sign survives the signed saturating packs), packed to one
                // byte per lane per condition -- exactly the MAC nibble layout -- so ONE
                // PMOVMSKB is the MAC word, and each condition's dword being non-zero is its
                // STATUS bit: R8 = MAC, RDX = STATUS bits 0..3.
                // The chain runs with MXCSR FTZ + DAZ, so an FMAC result is never denormal:
                // underflow can never be set and zero is exactly |result| == 0. Every mask
                // is a canonical 0 / -1 dword (the sign by PSRAD), so the saturating packs
                // keep them exact: Z|S|O|O bytes, and the lane table zeroes the second O
                // copy, which sits where U belongs.
                x.Pshufd(2, result, 0x1B);
                if (SmartV2CompactMac)
                {
                    // In-range operands under round-toward-zero never give more than +/-FLT_MAX
                    // (a masked overflow delivers it), so O is never set either: Z|S|0|0 bytes. The
                    // sign byte keeps bit 7 of the value itself, which is all the lane table takes.
                    x.VcmpeqpsMem(4, 2, Reg.Routines, SmartV2ConstZero);
                    x.Packssdw(4, 2);
                    x.VpacksswbMem(4, 4, Reg.Routines, SmartV2ConstZero);
                    // STATUS follows from the MAC word: whoever takes it reads the table.
                    x.Pmovmskb(R8, 4);
                    if (mask != 15)
                        x.And32Imm(R8, mask * 0x11);
                    return;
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
                // A sticky-only producer with no latch never reads the MAC word.
                if (!_smartStickyOnly || _smartUpperLatch >= 0)
                    x.Pmovmskb(R8, 4);
                // A latch-only producer (no ring, no sticky) never reads STATUS.
                if (_smartStickyOnly || !_smartSkipFlagRing)
                {
                    x.PxorXmm(5, 5); x.Pcmpeqd(5, 4);
                    x.Movmskps(RDX, 5); x.Xor32Imm(RDX, 0xF);
                }
                return;
            }
            x.Pshufd(2, 0, 0x1B);
            x.Movmskps(R8, 2); x.Shl32Imm(R8, 4);                       // sign
            // Build |result| once and reuse it for all three magnitude tests.
            // The old path rebuilt the same absolute vector a second time just for
            // overflow, which is pure overhead on every flag-producing arithmetic op.
            x.MovdquReg(3, 2);
            if (_smartEmit) x.PandMem(3, Reg.Routines, SmartConstAbsMask);
            else x.PandMem(3, Reg.Routines, Routine.ConstAbsMask);
            x.MovdquLoad(4, Reg.Routines, Routine.ConstMinNormal); x.Pcmpgtd(4, 3);
            x.Movmskps(RCX, 4); x.Or32RegReg(R8, RCX);                  // zero (also denormal)
            x.PxorXmm(5, 5); x.Pcmpeqd(5, 3); x.PandnXmm(5, 4);
            x.Movmskps(RCX, 5); x.Shl32Imm(RCX, 8); x.Or32RegReg(R8, RCX); // underflow
            x.PcmpgtdMem(3, Reg.Routines, Routine.ConstMaxFloat);
            x.Movmskps(RCX, 3); x.Shl32Imm(RCX, 12); x.Or32RegReg(R8, RCX); // overflow
            x.And32Imm(R8, mask * 0x1111);
        }

        // Collapse the four MAC nibbles in R8 to STATUS current bits 0..3 in RDX.
        // This is shared by the full publisher and the sticky-only fast path.
        private static void CollapseMacToStatusNibble(X64Emitter x)
        {
            x.MovReg32Reg32(RDX, R8);
            x.MovReg32Reg32(RAX, R8); x.Shr32Imm(RAX, 1); x.Or32RegReg(RDX, RAX);
            x.MovReg32Reg32(RAX, RDX); x.Shr32Imm(RAX, 2); x.Or32RegReg(RDX, RAX);
            x.And32Imm(RDX, 0x1111);
            x.MovReg32Imm32(RAX, 0x1248); x.Imul32RegReg(RDX, RAX);
            x.Shr32Imm(RDX, 12); x.And32Imm(RDX, 0xF);
        }

        // A producer needed only for sticky STATUS never enters the runtime flag pipe.
        // Its current bits have already been superseded before any reader can see them;
        // only bits 6..9 must survive. Updating STATUS here is safe because no current-flag
        // reader can reach this producer directly, and the next published slot naturally
        // carries these accumulated sticky bits after its own four-cycle latency.
        private static void AccumulateStickyStatus(X64Emitter x)
        {
            if (_smartV2Emit)
            {
                // smartV2: EmitMacBits left the STATUS nibble in RDX, or the MAC word in R8.
                if (SmartV2CompactMac)
                    x.Movzx32FromMem16BaseIndexScale2Disp32(RDX, Reg.Routines, R8, SmartV2ConstSticky);
                else
                    x.Shl32Imm(RDX, 6);
                x.Or32MemReg(Reg.Vu, Vu.STATUS, RDX);
                return;
            }
            CollapseMacToStatusNibble(x);
            x.Shl32Imm(RDX, 6);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.Or32RegReg(RAX, RDX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RAX);
        }

        // Publishes MAC and STATUS for this pair and queues them in the four-deep
        // flag pipe, readable four cycles later. R8 holds the MAC word.
        private static void PublishMacStatus(X64Emitter x)
        {
            x.MovMem32(Reg.Vu, Vu.MAC, R8);

            // STATUS low nibble mirrors "any lane set" per condition; bits 6-9 are the
            // sticky copies, which only ever accumulate.
            if (_smartV2Emit)
            {
                // smartV2: the nibble is already in RDX; nibble * 0x41 is the nibble and
                // its sticky copy in one instruction (the two never overlap). The new STATUS
                // is built in RDX -- the pipe slot's value -- and stored once (two in-place
                // read-modify-writes and a reload were a store-forwarding chain per producer).
                if (SmartV2CompactMac)
                    x.Movzx32FromMem16BaseIndexScale2Disp32(RAX, Reg.Routines, R8, SmartV2ConstStatus);
                else
                    x.Imul32RegRegImm32(RAX, RDX, 0x41);
                x.Mov32(RDX, Reg.Vu, Vu.STATUS);
                x.And32Imm(RDX, 0xFF0);
                x.Or32RegReg(RDX, RAX);
                x.MovMem32(Reg.Vu, Vu.STATUS, RDX);
                if (_smartFlagsAtStopOnly)
                    return;
                // Every writer of NextFlagWrite stores it masked. The evicted slot was written
                // at least four cycles ago (one write a cycle): it is ready, and the newest
                // value the ring no longer holds, so it becomes the committed one untested.
                // Three writes at most are in flight for a later pair, so only a read in this
                // same pair can find every slot in flight and need it.
                x.Mov32(R9, Reg.Vu, Vu.NextFlagWrite);
                if (_smartFoldFlags)
                {
                    x.Mov64BaseIndexScale8Disp32(RAX, Reg.Vu, R9, Vu.FlagReady);
                    x.MovMem64(Reg.State, St.CommittedFlagReady, RAX);
                    x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, R9, Vu.MacPipe);
                    x.MovMem32(Reg.State, St.CommittedMac, RCX);
                    x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, R9, Vu.StatusPipe);
                    x.MovMem32(Reg.State, St.CommittedStatus, RCX);
                }
                x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.MacPipe, R8);
                x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.StatusPipe, RDX);
                if (_smartFlagClockInline)
                {
                    x.Mov64(RAX, Reg.State, St.SmartFlagReadyBase);
                    x.Sub64RegReg(RAX, R10);
                    if (_smartFlagNow != 0) x.Add64Imm(RAX, _smartFlagNow);
                }
                else
                {
                    x.Mov64(RAX, Reg.Vu, Vu.FlagCycle); x.Add64Imm(RAX, 4);
                }
                x.MovMem64BaseIndexScale8Disp32(Reg.Vu, R9, Vu.FlagReady, RAX);
                x.Add32Imm(R9, 1); x.And32Imm(R9, 3);
                x.MovMem32(Reg.Vu, Vu.NextFlagWrite, R9);
                return;
            }
            else
            {
                CollapseMacToStatusNibble(x);
                x.MovReg32Reg32(RAX, RDX); x.Shl32Imm(RAX, 6); x.Or32RegReg(RDX, RAX);
                x.Mov32(RAX, Reg.Vu, Vu.STATUS); x.And32Imm(RAX, 0xFF0); x.Or32RegReg(RDX, RAX);
            }
            x.MovMem32(Reg.Vu, Vu.STATUS, RDX);

            x.Mov32(R9, Reg.Vu, Vu.NextFlagWrite); x.And32Imm(R9, 3);
            FoldEvictedFlagSlot(x, R9);
            x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.MacPipe, R8);
            x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.StatusPipe, RDX);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle); x.Add64Imm(RAX, 4);
            x.MovMem64BaseIndexScale8Disp32(Reg.Vu, R9, Vu.FlagReady, RAX);
            x.Add32Imm(R9, 1); x.And32Imm(R9, 3);
            x.MovMem32(Reg.Vu, Vu.NextFlagWrite, R9);
        }

        // smartV2: MAC and STATUS as the newest pipe entry, ready for the next pair or with the
        // newest entry there if that is later. Emitted in the delay pair of a computed jump with
        // no flag write of its own image still in flight.
        private static void PublishSettledFlags(X64Emitter x, int nowOffset)
        {
            x.Mov32(R9, Reg.Vu, Vu.NextFlagWrite);
            x.Mov32(RAX, Reg.Vu, Vu.MAC);
            x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.MacPipe, RAX);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.StatusPipe, RAX);
            x.Mov64(RAX, Reg.State, St.SmartEventLimit);
            x.Sub64RegReg(RAX, R10);
            x.Add64(RAX, Reg.State, St.SmartFlagDelta);
            x.Add64Imm(RAX, nowOffset + 1);
            x.MovReg32Reg32(RCX, R9);
            x.Add32Imm(RCX, 3); x.And32Imm(RCX, 3);
            x.Mov64BaseIndexScale8Disp32(RCX, Reg.Vu, RCX, Vu.FlagReady);
            x.Cmp64RegReg(RAX, RCX);
            x.Cmovl64RegReg(RAX, RCX);
            x.MovMem64BaseIndexScale8Disp32(Reg.Vu, R9, Vu.FlagReady, RAX);
            x.Add32Imm(R9, 1); x.And32Imm(R9, 3);
            x.MovMem32(Reg.Vu, Vu.NextFlagWrite, R9);
        }

        private static void EmitConversion(X64Emitter x, in VU1.VU_ICacheEntry p)
        {
            if (p.U_FT == 0 || p.U_DEST == 0) return;
            bool toFloat = p.UpperIndex >= U.ASM_UPPER_ITOF0;
            int kind = p.UpperIndex - (toFloat ? U.ASM_UPPER_ITOF0 : U.ASM_UPPER_FTOI0);
            int fraction = kind switch { 1 => 12, 2 => 15, 3 => 4, _ => 0 };

            // FTOI0 reads its source in place when smartVU holds it in a register: there is
            // no scale to apply, so XMM0 would only be a copy.
            byte src = 0;
            if (_smartV2Emit && X64Emitter.UseAvx)
            {
                src = OperandVf(x, 0, p.U_FS);
                int held = p.U_DEST == 15 ? _smartVfCache[p.U_FT] : -1;
                byte result = held >= 0 ? (byte)held : (byte)0;
                int scaleAt = SmartConstScale + ((toFloat ? 3 : 0) + (fraction == 4 ? 0 : fraction == 12 ? 1 : 2)) * 16;
                if (toFloat)
                {
                    x.Cvtdq2ps(result, src);
                    if (fraction != 0) x.VmulpsMem(result, result, Reg.Routines, scaleAt);
                }
                else
                {
                    if (fraction != 0)
                    {
                        x.VmulpsMem(0, src, Reg.Routines, scaleAt);
                        src = 0;
                    }
                    // As below: a positive lane past 2^31 is the only one to put right.
                    x.Cvttps2dq(1, src);
                    x.VpcmpgtdMem(3, src, Reg.Routines, SmartConstFtoiLimit);
                    x.Vpxor(result, 1, 3);
                }
                if (held < 0) StoreVector(x, p.U_FT, p.U_DEST);
                return;
            }
            if (_smartEmit && SmartPeepholeEnabled && !toFloat && fraction == 0 && _smartVfCache[p.U_FS] >= 0)
                src = (byte)_smartVfCache[p.U_FS];
            else
                LoadVf(x, 0, p.U_FS);
            if (toFloat) x.Cvtdq2ps(0, 0);
            if (fraction != 0)
            {
                int scale = (toFloat ? 3 : 0) + (fraction == 4 ? 0 : fraction == 12 ? 1 : 2);
                if (_smartEmit)
                    x.MulpsMem(0, Reg.Routines, SmartConstScale + scale * 16);
                else
                    x.MulpsMem(0, Reg.Routines, Routine.ConstScale + scale * 16);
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
                x.PcmpgtdMem(3, Reg.Routines, _smartEmit ? SmartConstFtoiLimit : Routine.ConstFtoiLimit);
                x.PxorXmm(1, 3);
                if (_smartEmit && SmartPeepholeEnabled)
                {
                    StoreVectorFrom(x, p.U_FT, p.U_DEST, 1);
                    return;
                }
                x.MovdquReg(0, 1);
            }
            StoreVector(x, p.U_FT, p.U_DEST);
        }

        // MAX/MINI compare as sign-magnitude integers, which is what the VU does and
        // what makes them safe on denormals the FPU would flush.
        private static void EmitMinMax(X64Emitter x, in VU1.VU_ICacheEntry p)
        {
            if (p.U_FD == 0 || p.U_DEST == 0) return;
            bool min = p.UpperIndex >= U.ASM_UPPER_MINI;
            int variant = p.UpperIndex - (min ? U.ASM_UPPER_MINI : U.ASM_UPPER_MAX);

            bool avx = _smartV2Emit && X64Emitter.UseAvx;
            byte a = 0, b = 1;
            if (avx) a = OperandVf(x, 0, p.U_FS);
            else LoadVf(x, 0, p.U_FS);
            if (avx && variant == 0)
                b = OperandVf(x, 1, p.U_FT);
            else if (variant == 1)
            {
                if (_smartEmit)
                {
                    LoadBroadcast(x, 1, Reg.Vu, Vu.I);
                }
                else
                {
                    x.Pshufd(1, Reg.IXmm, 0);
                }
            }
            else
            {
                if (variant >= 2 && _smartEmit && _smartVfCache[p.U_FT] >= 0)
                    x.Pshufd(1, (byte)_smartVfCache[p.U_FT], (byte)((variant == 2 ? 3 : variant - 3) * 0x55));
                else if (variant >= 2 && _smartV2Emit)
                    LoadBroadcast(x, 1, VfBase(p.U_FT), VfDisp(p.U_FT) + (variant == 2 ? 3 : variant - 3) * 4);
                else
                {
                    LoadVf(x, 1, p.U_FT);
                    if (variant >= 2) x.Pshufd(1, 1, (byte)((variant == 2 ? 3 : variant - 3) * 0x55));
                }
            }

            if (X64Emitter.UseAvx)
            {
                // The select's sign bit: a > b as signed integers, inverted where both are
                // negative.
                int held = avx && p.U_DEST == 15 ? _smartVfCache[p.U_FD] : -1;
                byte result = held >= 0 ? (byte)held : (byte)0;
                x.Vpand(3, a, b);
                x.Vpcmpgtd(4, a, b);
                x.Vpxor(4, 4, 3);
                if (min) x.Vblendvps(result, a, b, 4);
                else x.Vblendvps(result, b, a, 4);
                if (held < 0) StoreVector(x, p.U_FD, p.U_DEST);
                return;
            }
            x.MovdquReg(3, 0); x.PandXmm(3, 1); x.PsradImm(3, 31);
            x.MovdquReg(4, 0); x.Pcmpgtd(4, 1); x.PxorXmm(4, 3);
            if (min) { x.Pcmpeqd(5, 5); x.PxorXmm(4, 5); }
            x.PandXmm(0, 4); x.PandnXmm(4, 1); x.PorXmm(0, 4);
            StoreVector(x, p.U_FD, p.U_DEST);
        }

        // CLIP compares |x| |y| |z| against the W of FT, shifting six new bits into
        // the 24-bit clipping history.
        private static void EmitClip(X64Emitter x, in VU1.VU_ICacheEntry p)
        {
            if (_smartV2Emit)
            {
                // |W| in every lane. A denormal (or zero) W compares as the largest denormal,
                // which is the integer maximum of the two: any other |W| is above it.
                if (_smartVfCache[p.U_FT] >= 0)
                    x.Pshufd(1, (byte)_smartVfCache[p.U_FT], 0xFF);
                else
                {
                    LoadBroadcast(x, 1, VfBase(p.U_FT), VfDisp(p.U_FT) + 12);
                }
                x.PandMem(1, Reg.Routines, SmartConstAbsMask);
                x.PmaxsdMem(1, Reg.Routines, SmartV2NearMaxDenormal);
            }
            else
            {
            if (_smartEmit && _smartVfCache[p.U_FT] >= 0)
                x.Pextrd(RCX, (byte)_smartVfCache[p.U_FT], 3);
            else
                x.Mov32(RCX, VfBase(p.U_FT), VfDisp(p.U_FT) + 12);
            x.And32Imm(RCX, 0x7FFFFFFF);
            x.Test32Imm(RCX, 0x7F800000);
            int normal = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RCX, 0x007FFFFF);
            x.PatchRel32(normal, x.Position);
            }

            if (_smartEmit)
            {
                // smartVU: all three lanes at once. The same signed-integer compares
                // as below -- FS > |W| and (FS ^ sign) > |W| -- as two packed compares,
                // and the six bits interleaved through a 64-entry table in the smart
                // image: index = over | under << 3.
                if (!_smartV2Emit)
                {
                    x.MovdXmmFromReg32(1, RCX);
                    x.Pshufd(1, 1, 0);
                }
                LoadVf(x, 0, p.U_FS);
                x.MovdquReg(2, 0);
                x.Pcmpgtd(2, 1);
                x.PxorMem(0, Reg.Routines, _smartV2Emit ? SmartV2NearSign : SmartConstSign);
                x.Pcmpgtd(0, 1);
                x.Movmskps(RAX, 2);
                x.And32Imm(RAX, 7);
                x.Movmskps(RCX, 0);
                x.And32Imm(RCX, 7);
                x.Shl32Imm(RCX, 3);
                x.Or32RegReg(RCX, RAX);
                x.Movzx32FromMem8BaseIndexDisp(R8, Reg.Routines, RCX, SmartClipTable);
            }
            else
            {
            x.Xor32RegReg(R8, R8);
            for (int lane = 0; lane < 3; lane++)
            {
                x.Mov32(RDX, VfBase(p.U_FS), VfDisp(p.U_FS) + lane * 4);
                for (int sign = 0; sign < 2; sign++)
                {
                    if (sign != 0) x.Xor32Imm(RDX, unchecked((int)0x80000000));
                    x.Cmp32RegReg(RDX, RCX);
                    x.SetccReg8(0x9F, RAX);
                    x.Movzx32FromReg8(RAX, RAX);
                    x.Shl32Imm(RAX, (byte)(lane * 2 + sign));
                    x.Or32RegReg(R8, RAX);
                }
            }
            }
            x.Mov32(RAX, Reg.Vu, Vu.CLIP);
            x.Shl32Imm(RAX, 6);
            x.Or32RegReg(R8, RAX);
            x.And32Imm(R8, 0xFFFFFF);
            // Only latches observe it: the history register, not the pipe.
            if (_smartEmit && _smartSkipClipRing) x.MovMem32(Reg.Vu, Vu.CLIP, R8);
            else PublishClip(x);
        }


        // The flag rings are four deep and rotated by NextFlagWrite/NextClipWrite, so
        // writing a slot evicts the entry four writes old. AdvanceCycle used to publish
        // every ready entry on EVERY pair -- a four-slot unrolled scan, roughly 64
        // instructions -- to serve the three instructions in the whole set that ever
        // read a committed flag (the CLIP, MAC and STATUS readers in Lower).
        //
        // Eviction is the only moment a ready value can be lost, and ReadVisibleFlag
        // already scans the live slots, so capturing the outgoing entry here leaves the
        // candidate set -- committed plus the four live slots -- exactly the same. The
        // cost moves off every pair and onto the pairs that actually produce flags, and
        // it is one slot instead of four.
        //
        // Eviction is FIFO by write order and each write stamps FlagCycle + 4 with
        // FlagCycle non-decreasing, so an evicted entry is never newer than a live one
        // and the reader's newest-ready choice is unchanged.
        private static void FoldEvictedFlagSlot(X64Emitter x, X64Reg slot)
        {
            x.Mov64BaseIndexScale8Disp32(RAX, Reg.Vu, slot, Vu.FlagReady);
            x.Cmp64(RAX, Reg.Vu, Vu.FlagCycle);
            int notReady = x.JgRel32Placeholder();
            x.Cmp64(RAX, Reg.State, St.CommittedFlagReady);
            int older = x.JleRel32Placeholder();
            x.MovMem64(Reg.State, St.CommittedFlagReady, RAX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, slot, Vu.MacPipe);
            x.MovMem32(Reg.State, St.CommittedMac, RCX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, slot, Vu.StatusPipe);
            x.MovMem32(Reg.State, St.CommittedStatus, RCX);
            x.PatchRel32(notReady, x.Position);
            x.PatchRel32(older, x.Position);
        }

        private static void FoldEvictedClipSlot(X64Emitter x, X64Reg slot)
        {
            if (_smartV2Emit && !_smartFoldClip)
                return;
            x.Mov64BaseIndexScale8Disp32(RAX, Reg.Vu, slot, Vu.ClipReady);
            if (_smartV2Emit)
            {
                // Always ready and never superseded, as in PublishMacStatus.
                x.MovMem64(Reg.State, St.CommittedClipReady, RAX);
                x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, slot, Vu.ClipPipe);
                x.MovMem32(Reg.State, St.CommittedClip, RCX);
                return;
            }
            x.Cmp64(RAX, Reg.Vu, Vu.FlagCycle);
            int notReady = x.JgRel32Placeholder();
            x.Cmp64(RAX, Reg.State, St.CommittedClipReady);
            int older = x.JleRel32Placeholder();
            x.MovMem64(Reg.State, St.CommittedClipReady, RAX);
            x.Mov32BaseIndexScale4Disp32(RCX, Reg.Vu, slot, Vu.ClipPipe);
            x.MovMem32(Reg.State, St.CommittedClip, RCX);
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
