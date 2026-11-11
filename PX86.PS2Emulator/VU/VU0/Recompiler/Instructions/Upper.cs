using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using U = global::PX86.MicroUpperAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_JITx86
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
                    x.MovdquLoad(0, Reg.Vu, Vu.VF + p.U_FS * 16);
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

        private static void LoadArithmeticRhs(X64Emitter x, in VU0.VU_ICacheEntry p, int variant)
        {
            int rhs = variant >= 8 ? variant - 6 : variant;
            if (rhs is 2 or 3)
            {
                x.Pshufd(1, rhs == 2 ? Reg.IXmm : Reg.QXmm, 0);
            }
            else
            {
                x.MovdquLoad(1, Reg.Vu, Vu.VF + p.U_FT * 16);
                if (rhs >= 4) x.Pshufd(1, 1, (byte)((rhs == 4 ? 3 : rhs - 5) * 0x55));
            }
        }

        private static void EmitArithmetic(X64Emitter x, in VU0.VU_ICacheEntry p, bool needsMacStatusFlags)
        {
            bool cross = p.UpperIndex is U.ASM_UPPER_OPMULA or U.ASM_UPPER_OPMSUB;
            int variant = ArithmeticVariant(p.UpperIndex, out int operation);
            bool accumulator = cross ? p.UpperIndex == U.ASM_UPPER_OPMULA : variant >= 1 && variant <= 7;
            // The outer product never touches W, so its MAC bits stay clear there.
            int mask = cross ? 14 : p.U_DEST;

            if (mask != 0)
            {
                x.MovdquLoad(0, Reg.Vu, Vu.VF + p.U_FS * 16);
                if (cross)
                {
                    x.MovdquLoad(1, Reg.Vu, Vu.VF + p.U_FT * 16);
                    x.Pshufd(0, 0, 0xC9); // y z x w
                    x.Pshufd(1, 1, 0xD2); // z x y w
                    operation = accumulator ? 2 : 4;
                }
                else
                {
                    LoadArithmeticRhs(x, in p, variant);
                }

                ClampVector(x, 0);
                ClampVector(x, 1);
                switch (operation)
                {
                    case 0: AlignAddends(x, 0, 1, 2, 3, 4); x.Addps(0, 1); break;
                    case 1: AlignAddends(x, 0, 1, 2, 3, 4); x.Subps(0, 1); break;
                    case 2: x.Mulps(0, 1); break;
                    default:
                        x.MovdquReg(2, Reg.AccXmm);
                        ClampVector(x, 2);
                        x.Mulps(0, 1);
                        AlignAddends(x, 2, 0, 1, 3, 4);
                        if (operation == 3) x.Addps(2, 0); else x.Subps(2, 0);
                        x.MovdquReg(0, 2);
                        break;
                }

                // The packed compares, the STATUS derivation, the ring write and the
                // evict fold come to roughly fifty instructions -- the most expensive
                // thing an arithmetic pair does -- and are skipped outright when
                // nothing that runs afterwards can observe the result.
                if (needsMacStatusFlags)
                    EmitMacBits(x, mask);
                ClampVector(x, 0);
                if (accumulator)
                {
                    StoreVectorAt(x, Reg.Vu, Vu.ACC, mask);
                    // Full-width accumulator writes are by far the common case in
                    // transform microcode. Keep the resident mirror current with one
                    // register move. Partial writes are rare; reload to preserve the
                    // untouched lanes exactly rather than materializing a blend mask.
                    if (mask == 15) x.MovdquReg(Reg.AccXmm, 0);
                    else x.MovdquLoad(Reg.AccXmm, Reg.Vu, Vu.ACC);
                }
                else StoreVector(x, p.U_FD, mask);
            }
            else if (needsMacStatusFlags)
            {
                x.Xor32RegReg(R8, R8);
            }

            if (needsMacStatusFlags)
                PublishMacStatus(x);
        }

        // Builds the MAC word for the result in XMM0 into R8: sign, zero, underflow
        // and overflow, one nibble per condition. The lanes are reversed once so
        // MOVMSKPS produces the VU's xyzw bit order directly.
        private static void EmitMacBits(X64Emitter x, int mask)
        {
            x.Pshufd(2, 0, 0x1B);
            x.Movmskps(R8, 2); x.Shl32Imm(R8, 4);                       // sign
            x.MovdquReg(3, 2); x.PandMem(3, Reg.Routines, Routine.ConstAbsMask);
            x.MovdquLoad(4, Reg.Routines, Routine.ConstMinNormal); x.Pcmpgtd(4, 3);
            x.Movmskps(RCX, 4); x.Or32RegReg(R8, RCX);                  // zero (also denormal)
            x.PxorXmm(5, 5); x.Pcmpeqd(3, 5); x.PandnXmm(3, 4);
            x.Movmskps(RCX, 3); x.Shl32Imm(RCX, 8); x.Or32RegReg(R8, RCX); // underflow
            x.MovdquReg(3, 2); x.PandMem(3, Reg.Routines, Routine.ConstAbsMask);
            x.PcmpgtdMem(3, Reg.Routines, Routine.ConstMaxFloat);
            x.Movmskps(RCX, 3); x.Shl32Imm(RCX, 12); x.Or32RegReg(R8, RCX); // overflow
            x.And32Imm(R8, mask * 0x1111);
        }

        // Publishes MAC and STATUS for this pair and queues them in the four-deep
        // flag pipe, readable four cycles later. R8 holds the MAC word.
        private static void PublishMacStatus(X64Emitter x)
        {
            x.MovMem32(Reg.Vu, Vu.MAC, R8);

            // STATUS low nibble mirrors "any lane set" per condition; bits 6-9 are the
            // sticky copies, which only ever accumulate.
            // Collapse the low bit of each non-zero MAC nibble into STATUS[3:0]
            // without four TEST/SETcc/MOVZX chains.  The multiply gathers bits
            // 0/4/8/12 into 12/13/14/15 with no carries after the OR-down.
            x.MovReg32Reg32(RDX, R8);
            x.MovReg32Reg32(RAX, R8); x.Shr32Imm(RAX, 1); x.Or32RegReg(RDX, RAX);
            x.MovReg32Reg32(RAX, RDX); x.Shr32Imm(RAX, 2); x.Or32RegReg(RDX, RAX);
            x.And32Imm(RDX, 0x1111);
            x.MovReg32Imm32(RAX, 0x1248); x.Imul32RegReg(RDX, RAX);
            x.Shr32Imm(RDX, 12); x.And32Imm(RDX, 0xF);
            x.MovReg32Reg32(RAX, RDX); x.Shl32Imm(RAX, 6); x.Or32RegReg(RDX, RAX);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS); x.And32Imm(RAX, 0xFF0); x.Or32RegReg(RDX, RAX);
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

        private static void EmitConversion(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            if (p.U_FT == 0 || p.U_DEST == 0) return;
            bool toFloat = p.UpperIndex >= U.ASM_UPPER_ITOF0;
            int kind = p.UpperIndex - (toFloat ? U.ASM_UPPER_ITOF0 : U.ASM_UPPER_FTOI0);
            int fraction = kind switch { 1 => 12, 2 => 15, 3 => 4, _ => 0 };

            x.MovdquLoad(0, Reg.Vu, Vu.VF + p.U_FS * 16);
            if (toFloat) x.Cvtdq2ps(0, 0);
            if (fraction != 0)
            {
                int scale = (toFloat ? 3 : 0) + (fraction == 4 ? 0 : fraction == 12 ? 1 : 2);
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
                x.Cvttps2dq(1, 0);
                x.MovdquReg(3, 0);
                x.PcmpgtdMem(3, Reg.Routines, Routine.ConstFtoiLimit);
                x.PxorXmm(1, 3); x.MovdquReg(0, 1);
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

            x.MovdquLoad(0, Reg.Vu, Vu.VF + p.U_FS * 16);
            if (variant == 1)
            {
                x.Pshufd(1, Reg.IXmm, 0);
            }
            else
            {
                x.MovdquLoad(1, Reg.Vu, Vu.VF + p.U_FT * 16);
                if (variant >= 2) x.Pshufd(1, 1, (byte)((variant == 2 ? 3 : variant - 3) * 0x55));
            }

            x.MovdquReg(3, 0); x.PandXmm(3, 1); x.PsradImm(3, 31);
            x.MovdquReg(4, 0); x.Pcmpgtd(4, 1); x.PxorXmm(4, 3);
            if (min) { x.Pcmpeqd(5, 5); x.PxorXmm(4, 5); }
            x.PandXmm(0, 4); x.PandnXmm(4, 1); x.PorXmm(0, 4);
            StoreVector(x, p.U_FD, p.U_DEST);
        }

        // CLIP compares |x| |y| |z| against the W of FT, shifting six new bits into
        // the 24-bit clipping history.
        private static void EmitClip(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            x.Mov32(RCX, Reg.Vu, Vu.VF + p.U_FT * 16 + 12);
            x.And32Imm(RCX, 0x7FFFFFFF);
            x.Test32Imm(RCX, 0x7F800000);
            int normal = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RCX, 0x007FFFFF);
            x.PatchRel32(normal, x.Position);

            x.Xor32RegReg(R8, R8);
            for (int lane = 0; lane < 3; lane++)
            {
                x.Mov32(RDX, Reg.Vu, Vu.VF + p.U_FS * 16 + lane * 4);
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
            x.Mov32(RAX, Reg.Vu, Vu.CLIP);
            x.Shl32Imm(RAX, 6);
            x.Or32RegReg(R8, RAX);
            x.And32Imm(R8, 0xFFFFFF);
            PublishClip(x);
        }


        // The flag rings are four deep and rotated by NextFlagWrite/NextClipWrite, so
        // writing a slot evicts the entry four writes old. AdvanceCycle used to publish
        // every ready entry on EVERY pair -- a four-slot unrolled scan, roughly 64
        // instructions -- to serve the three instructions in the whole set that ever
        // read a committed flag (the CLIP, MAC and STATUS readers in Lower).
        //
        // Eviction is the only moment a ready value can be lost, and every reader in
        // the codebase already scans the live slots before falling back to the
        // committed value (ReadVisibleFlag here, FindReadyFlagInstance in the
        // interpreter), so capturing the outgoing entry here leaves the candidate set
        // -- committed plus the four live slots -- exactly the same.
        //
        // These write the VU register file rather than the RuntimeState: VU0's
        // committed flags are what the macro path seeds and reads.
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
