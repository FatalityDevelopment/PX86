using System;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // The accumulator is signed 40-bit and its low two words are kept
        // unsigned. Results are split into the existing DSP register file.
        // R8 = left, R9 = right, R10 = result, R11/EAX/ECX/EDX = scratch.
        private void LoadDSPAuxiliary(int source, int dest)
        {
            Load16Sx64(dest, 12, (26 + source) * 2);
            ShlImm(dest, 16, true);
            GuestRead(10, 24 + source);
            Or64(dest, 10);
        }
        // PRODL | PRODM << 16 | PRODH << 32 plus PRODM2 << 16, exact modulo
        // 2^40 (every caller wraps to 40 bits next): one 64-bit load of the
        // four adjacent product words. R10 scratch.
        private void LoadDSPProduct(int dest)
        {
            // After this block's own 40-bit product store PRODM2 is zero:
            // the 64-bit load alone is the product.
            if ((cachedAccumulators & ProductNormalized) != 0) { Load64(dest, 12, 20 * 2); return; }
            Load64(dest, 12, 20 * 2);
            GuestRead(10, 23);          // PRODM2 (bits 48..63 of the load)
            ShlImm(10, 16);
            Add64(dest, 10);
        }
        private void StoreDSPAccumulator(int destination)
        {
            Mov64(11, 10); SarImm(11, 32, true);
            GuestWrite(16 + destination, 11);
            Mov64(11, 10); ShrImm(11, 16, true);
            GuestWrite(30 + destination, 11);
            GuestWrite(28 + destination, 10);
            // movq xmm6/7,r10; the backing above remains authoritative.
            Bytes(0x66, 0x49, 0x0f, 0x6e, (byte)(0xf2 + destination * 8));
            cachedAccumulators |= 1u << destination;
        }
        private void WrapDSPAccumulator40()
        {
            ShlImm(10, 24, true);
            SarImm(10, 24, true);
        }

        // Exact DSP accumulator status bits, from original DSP interpreter.
        // Bits 6..15 are preserved; bit 7 is a sticky overflow history.
        // `carryMode`: 1 add, 2 subtract, 0 no arithmetic carry/overflow.
        // R8/9 contain the unwrapped operands; R10 is the guest result.
        private void SetDSPAccumulatorFlags(int carryMode)
        {
            if (flagsDead || flagsLazy)
            {
                // Lazy: R8/R9/R10 stay live to the next boundary, whose
                // hardware-event exit computes the complete status.
                if (flagsLazy) lazyFlagsCarry = carryMode;
                // Bits 0..5 are rewritten by the next instruction; a signed
                // overflow still sets the sticky bit 7.
                EmitStickyOverflow(carryMode);
                return;
            }
            if (lazyStatus)
            {
                // Status may be read later, or overwritten first: record it.
                EmitStickyOverflow(carryMode);
                EmitLazyStatusStore(carryMode);
                return;
            }
            EmitAccumulatorStatus(carryMode);
        }
        private void EmitStickyOverflow(int carryMode)
        {
            if (carryMode == 0) return;
            Mov64(11, 8);
            Xor64(11, carryMode == 1 ? 10 : 9);
            Mov64(2, carryMode == 1 ? 9 : 8);
            Xor64(2, 10);
            And64(11, 2);
            int noOverflow = Jcc(9); // JNS (AND set SF)
            Or16ImmMemory(12, DSP.SR * 2, 0x80);
            Patch(noOverflow, Length);
        }

        private void EmitAccumulatorStatus(int carryMode)
        {
            BeginStatusWrite();
            EmitAccumulatorStatusCore(carryMode);
            EndStatusWrite();
        }
        private void EmitAccumulatorStatusCore(int carryMode)
        {
            GuestRead(1, DSP.SR);
            AndImm(1, ~0x3F);
            if (carryMode != 0)
            {
                Cmp64(8, 10);
                // The original 64-bit unsigned predicate is unchanged. A
                // conditional OR eliminates three instructions on the common
                // no-carry edge, with no call or new temporary register.
                int noCarry = Jcc(carryMode == 1 ? 6 : 2); // not A / not AE
                OrImm(1, 1);
                Patch(noCarry, Length);
                Mov64(11, 8);
                Xor64(11, carryMode == 1 ? 10 : 9);
                Mov64(2, carryMode == 1 ? 9 : 8);
                Xor64(2, 10);
                And64(11, 2);
                int noOverflow = Jcc(9); // JNS: signed overflow bit clear
                OrImm(1, 0x82); // overflow + sticky overflow history
                Patch(noOverflow, Length);
            }
            // LAHF captures ZF in AH[6] and SF in AH[7]. After SHR 12,
            // they are the DSP Z/S bits (SR[2]/SR[3]) exactly. EAX is a
            // scratch register here; R10 retains the complete 40-bit result.
            Test64(10);
            Byte(0x9F); // lahf
            ShrImm(0, 12);
            AndImm(0, 0x0C);
            Or32(1, 0);
            // One MOVSXD replaces a MOV/SHL/SAR sequence. AS tests
            // whether the exact signed-40 result fits in signed 32 bits.
            SignExtend32To64(11, 10);
            Cmp64(10, 11);
            int fits32 = Jcc(4); // JE: no signed-32 accumulator overflow
            OrImm(1, 0x10);
            Patch(fits32, Length);
            // TB: result bits 31 and 30 equal <=> bit 31 of (low32 +
            // 0x40000000) is clear (00 -> 01, 11 -> 00; 01/10 -> 1x).
            Bytes(0x45, 0x8D, 0x9A); Dword(0x40000000); // lea r11d,[r10+0x40000000]
            Test32(11, 11);
            int transitions = Jcc(8); // JS: adjacent sign bits differ
            OrImm(1, 0x20);
            Patch(transitions, Length);
            GuestWrite(DSP.SR, 1);
        }

        private bool EmitPrimaryMultiply(ref ICacheEntry op, ushort pc, out bool terminal)
        {
            terminal = false;
            int d = Register(op.Reg0), s = Register(op.Reg1);
            int carry = 0;
            bool writeResult = true;
            switch (op.Index)
            {
                case O.ASM_ADD:
                case O.ASM_ADDAX:
                case O.ASM_ADDAXL:
                case O.ASM_ADDI:
                case O.ASM_ADDIS:
                case O.ASM_ADDR:
                case O.ASM_SUB:
                case O.ASM_SUBAX:
                case O.ASM_SUBR:
                case O.ASM_INC:
                case O.ASM_INCM:
                case O.ASM_DEC:
                case O.ASM_DECM:
                case O.ASM_CMP:
                case O.ASM_CMPAXH:
                case O.ASM_CMPI:
                case O.ASM_CMPIS:
                case O.ASM_ADDP:
                case O.ASM_SUBP:
                {
                    LoadAC64(d, 8);
                    switch (op.Index)
                    {
                        case O.ASM_ADD: case O.ASM_SUB: case O.ASM_CMP:
                            LoadAC64(s, 9); break;
                        case O.ASM_ADDAX: case O.ASM_SUBAX:
                            LoadDSPAuxiliary(s, 9); break;
                        case O.ASM_ADDAXL:
                            GuestRead(9, 24 + s); break;
                        case O.ASM_ADDR: case O.ASM_SUBR: case O.ASM_CMPAXH:
                            Load16Sx64(9, 12, s * 2);
                            ShlImm(9, 16, true); break;
                        case O.ASM_ADDI: case O.ASM_ADDIS: case O.ASM_CMPI: case O.ASM_CMPIS:
                            Mov64Imm(9, (long)(short)op.Immediate << 16); break;
                        case O.ASM_INC: case O.ASM_DEC:
                            Mov32Imm(9, 1); break;
                        case O.ASM_INCM: case O.ASM_DECM:
                            Mov32Imm(9, 0x10000); break;
                        case O.ASM_ADDP: case O.ASM_SUBP:
                            LoadDSPProduct(9); WrapDSPProduct(9); break;
                    }
                    Mov64(10, 8);
                    bool subtraction = op.Index is O.ASM_SUB or O.ASM_SUBAX or O.ASM_SUBR or
                        O.ASM_DEC or O.ASM_DECM or O.ASM_CMP or O.ASM_CMPAXH or
                        O.ASM_CMPI or O.ASM_CMPIS or O.ASM_SUBP;
                    if (subtraction) Sub64(10, 9);
                    else Add64(10, 9);
                    WrapDSPAccumulator40();
                    carry = subtraction ? 2 : 1;
                    writeResult = op.Index is not (O.ASM_CMP or O.ASM_CMPAXH or O.ASM_CMPI or O.ASM_CMPIS);
                    break;
                }
                case O.ASM_MOV:
                    LoadAC64(s, 8);
                    Mov64(10, 8);
                    break;
                case O.ASM_MOVAX:
                    LoadDSPAuxiliary(s, 9);
                    Mov64(10, 9);
                    break;
                case O.ASM_MOVR:
                    Load16Sx64(10, 12, s * 2);
                    ShlImm(10, 16, true);
                    break;
                case O.ASM_TSTAXH:
                {
                    if (flagsDead) return true;
                    GuestRead(10, d, true);
                    BeginStatusWrite();
                    GuestRead(1, DSP.SR); AndImm(1, ~0x3F);
                    Test32(10, 10);
                    // Capture sign before SHL modifies EFLAGS.
                    Setcc(4, 2); Setcc(8, 11);
                    MovzxLow8(2, 2); ShlImm(2, 2); Or32(1, 2);
                    MovzxLow8(11, 11); ShlImm(11, 3); Or32(1, 11);
                    Mov32(11, 10); ShlImm(11, 1); Xor32(11, 10);
                    TestImm(11, 0x8000);
                    Setcc(4, 2); MovzxLow8(2, 2); ShlImm(2, 5); Or32(1, 2);
                    GuestWrite(DSP.SR, 1);
                    EndStatusWrite();
                    return true;
                }
                case O.ASM_TST:
                    LoadAC64(d, 8);
                    Mov64(10, 8);
                    writeResult = false;
                    break;
                case O.ASM_MOVP:
                case O.ASM_MOVNP:
                case O.ASM_MOVPZ:
                case O.ASM_TSTPROD:
                case O.ASM_ADDPAXZ:
                {
                    LoadDSPProduct(9);
                    // Product has a signed 40-bit range. Its middle words
                    // can overflow that range before the accumulator consumes
                    // it; the interpreter wraps it before MOVP/MOVNP/MOVPZ.
                    WrapDSPProduct(9);
                    Mov64(10, 9);
                    if (op.Index == O.ASM_MOVNP) Neg64(10);
                    if (op.Index is O.ASM_MOVPZ or O.ASM_ADDPAXZ)
                        RoundDSPAccumulator(10);
                    if (op.Index == O.ASM_ADDPAXZ)
                    {
                        GuestRead(11, 26 + s, true);
                        SignExtend32To64(11, 11);
                        ShlImm(11, 16, true); Add64(10, 11);
                    }
                    // MOVNP can negate the signed-40 minimum, and rounding
                    // can cross a signed-40 boundary. The interpreter wraps
                    // both before writing AC and classifying its status.
                    WrapDSPAccumulator40();
                    writeResult = op.Index != O.ASM_TSTPROD;
                    break;
                }
                case O.ASM_LSL16:
                    // Only AC.m[7:0] and AC.l survive a 40-bit left shift
                    // by one word. Build the signed result directly.
                    Load8(10, 12, (30 + d) * 2, signed: true);
                    ShlImm(10, 32, true);
                    GuestRead(11, 28 + d);
                    ShlImm(11, 16, true);
                    Or64(10, 11);
                    break;
                case O.ASM_ASR16:
                    // LoadAC64 already sign extends the 40-bit operand.
                    LoadAC64(d, 10);
                    SarImm(10, 16, true);
                    break;
                case O.ASM_NEG:
                case O.ASM_ABS:
                case O.ASM_CLRL:
                case O.ASM_LSL:
                case O.ASM_ASL:
                case O.ASM_LSR:
                case O.ASM_ASR:
                case O.ASM_LSR16:
                {
                    LoadAC64(d, 8);
                    Mov64(10, 8);
                    if (op.Index == O.ASM_NEG) { Neg64(10); WrapDSPAccumulator40(); }
                    else if (op.Index == O.ASM_ABS)
                    {
                        Test64(10); int positive = Jcc(9);
                        Neg64(10); Patch(positive, Length);
                        WrapDSPAccumulator40();
                    }
                    else if (op.Index == O.ASM_CLRL) RoundDSPAccumulator(10);
                    else
                    {
                        int shift = op.Index switch
                        {
                            O.ASM_LSR16 => 16,
                            _ => op.Immediate & 63
                        };
                        if (op.Index is O.ASM_LSL or O.ASM_ASL)
                            ShlImm(10, shift, true);
                        else if (op.Index is O.ASM_LSR or O.ASM_LSR16)
                        {
                            Mov64Imm(11, 0xFFFFFFFFFFL); And64(10, 11);
                            ShrImm(10, shift, true);
                        }
                        else SarImm(10, shift, true);
                        WrapDSPAccumulator40();
                    }
                    break;
                }
                default:
                    return false;
            }
            if (writeResult) StoreDSPAccumulator(d);
            SetDSPAccumulatorFlags(carry);
            if (op.Index == O.ASM_ADDPAXZ && !flagsDead)
            {
                // ADDPAXZ is a rounded product plus AX.h, but the carry bit
                // compares the *unrounded* 40-bit product with the final
                // wrapped 40-bit result (unsigned), unlike an ordinary MOV.
                Cmp64(9, 10);
                Setcc(7, 2); // unsigned product > result
                MovzxLow8(2, 2);
                GuestRead(1, DSP.SR);
                Or32(1, 2);
                GuestWrite(DSP.SR, 1);
            }
            if (op.Index == O.ASM_NEG)
            {
                // NEG has distinct carry/overflow, unlike ordinary SUB.
                // Preserve the normal Z/S/AS/TB set by the common path.
                GuestRead(1, DSP.SR);
                Test64(8);
                Setcc(4, 2); MovzxLow8(2, 2); Or32(1, 2);
                Mov64Imm(11, -0x8000000000L);
                Cmp64(8, 11);
                Setcc(4, 2); MovzxLow8(2, 2);
                ImulImm(2, 0x82); Or32(1, 2);
                GuestWrite(DSP.SR, 1);
            }
            return true;
        }

        private void WrapDSPProduct(int reg)
        {
            ShlImm(reg, 24, true); SarImm(reg, 24, true);
        }

        private void RoundDSPAccumulator(int reg)
        {
            Mov64(11, reg);
            SarImm(11, 16, true);
            AndImm(11, 1, true);
            AddImm(reg, 0x7FFF, true);
            Add64(reg, 11);
            Mov64Imm(11, -65536);
            And64(reg, 11);
        }
    }
}
