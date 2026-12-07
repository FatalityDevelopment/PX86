using System;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // DSP multiplier and product pipeline. These are x64 arithmetic instructions,
        // not calls to _ASM_* or an intermediate language compiler. Product consumption
        // always precedes replacement of PRODL/PRODM/PRODH/PRODM2.
        private bool EmitPrimaryProduct(ref ICacheEntry op, ushort pc, out bool terminal)
        {
            terminal = false;
            int destination = Register(op.Reg0);
            bool accumulate = op.Index is O.ASM_MADD or O.ASM_MADDC or O.ASM_MADDX;
            bool subtract = op.Index is O.ASM_MSUB or O.ASM_MSUBC or O.ASM_MSUBX;
            bool replaceAccumulator = op.Index is
                O.ASM_MULAC or O.ASM_MULMV or O.ASM_MULMVZ or
                O.ASM_MULXAC or O.ASM_MULXMV or O.ASM_MULXMVZ or
                O.ASM_MULCAC or O.ASM_MULCMV or O.ASM_MULCMVZ;
            bool addToAccumulator = op.Index is O.ASM_MULAC or O.ASM_MULXAC or O.ASM_MULCAC;
            bool roundAccumulator = op.Index is O.ASM_MULMVZ or O.ASM_MULXMVZ or O.ASM_MULCMVZ;
            bool unsignedX = op.Index is O.ASM_MULX or O.ASM_MULXAC or O.ASM_MULXMV or O.ASM_MULXMVZ;
            bool recognized = op.Index is
                O.ASM_MUL or O.ASM_MULAXH or O.ASM_MULC or O.ASM_MULX or
                O.ASM_MADD or O.ASM_MADDC or O.ASM_MADDX or
                O.ASM_MSUB or O.ASM_MSUBC or O.ASM_MSUBX or
                O.ASM_MULAC or O.ASM_MULMV or O.ASM_MULMVZ or
                O.ASM_MULXAC or O.ASM_MULXMV or O.ASM_MULXMVZ or
                O.ASM_MULCAC or O.ASM_MULCMV or O.ASM_MULCMVZ;
            if (!recognized) return false;

            if (replaceAccumulator)
            {
                LoadDSPProduct(8);
                WrapDSPProduct(8);
                if (addToAccumulator)
                {
                    LoadAC64(destination, 9);
                    Mov64(10, 9);
                    Add64(10, 8);
                    WrapDSPAccumulator40();
                }
                else Mov64(10, 8);
                if (roundAccumulator) { RoundDSPAccumulator(10); WrapDSPAccumulator40(); }
                // R10 remains live through the multiply below: its operands
                // and product use R8/R9, and the mode check uses ECX.
            }

            // Source signedness for MULX: SR.UM (0x8000) AND the respective
            // decoded flags bit, exactly as the original DSP instruction body.
            LoadDspMultiplyOperand(8, Register(op.Reg1), unsignedX && (op.Flags & 1) != 0);
            LoadDspMultiplyOperand(9, Register(op.Reg2), unsignedX && (op.Flags & 2) != 0);
            Imul64(8, 9);
            if (KnownMode(0x2000, out bool am)) { if (!am) ShlImm(8, 1, true); }
            else
            {
                ReadSRMode(1);
                TestImm(1, 0x2000); // AM=0 doubles the product
                int amMode = Jcc(5);
                ShlImm(8, 1, true);
                Patch(amMode, Length);
            }

            if (accumulate || subtract)
            {
                Mov64(9, 8);
                LoadDSPProduct(8);
                WrapDSPProduct(8);
                if (subtract) Sub64(8, 9);
                else Add64(8, 9);
            }
            // Store the low 40 bits to four original product words.
            // PRODL, PRODM, PRODH (low byte) and PRODM2 = 0 are the four
            // adjacent words of (product & 0xFF_FFFF_FFFF): one 64-bit store.
            Mov64Imm(9, 0xFFFFFFFFFFL);
            And64(9, 8);
            Store64(12, 20 * 2, 9);
            cachedAccumulators |= ProductNormalized;

            if (replaceAccumulator)
            {
                StoreDSPAccumulator(destination);
                SetDSPAccumulatorFlags(0);
            }
            return true;
        }

        private void LoadDspMultiplyOperand(int target, int register, bool canBeUnsigned)
        {
            if (canBeUnsigned && KnownMode(0x8000, out bool su))
            {
                if (su) GuestRead(target, register);       // unsigned operand
                else Load16Sx64(target, 12, register * 2);
                return;
            }
            Load16Sx64(target, 12, register * 2);   // movsx r64,word
            if (!canBeUnsigned) return;
            ReadSRMode(1);
            TestImm(1, 0x8000);
            int signed = Jcc(4);
            GuestRead(target, register);
            Patch(signed, Length);
        }

        // All six register-controlled 40-bit shifts. The 7-bit signed shift
        // count treats both 0 and 0x40 as zero, matching DSP.RunX.
        private bool EmitPrimaryVariableShift(ref ICacheEntry op, ushort pc, out bool terminal)
        {
            terminal = false;
            bool logical = op.Index is O.ASM_LSRN or O.ASM_LSRNR or O.ASM_LSRNRX;
            bool arithmetic = op.Index is O.ASM_ASRN or O.ASM_ASRNR or O.ASM_ASRNRX;
            if (!logical && !arithmetic) return false;
            bool rightWhenNegative = op.Index is O.ASM_LSRNR or O.ASM_ASRNR or O.ASM_LSRNRX or O.ASM_ASRNRX;
            int destination = Register(op.Reg0);
            LoadAC64(destination, 10);
            if (logical)
            {
                Mov64Imm(9, 0xFFFFFFFFFFL);
                And64(10, 9);
            }
            GuestRead(1, Register(op.Reg1));
            Mov32(2, 1); AndImm(2, 63);
            Test32(2, 2);
            int zero = Jcc(4);
            TestImm(1, 64);
            int positive = Jcc(4);
            // Negative count (bit 6 set) reverses the shift direction.
            // The DSP shift count is signed seven-bit, with 0x40 treated
            // as zero. For 0x41..0x7f, the magnitude is 64 - lowSixBits,
            // NOT lowSixBits. The latter reverses the shift direction but
            // shifts by the wrong number of bits (e.g. 0x41 means -63).
            Mov32(1, 2);
            Neg32(1);
            AddImm(1, 64);
            if (rightWhenNegative)
            {
                if (logical) ShrCl(10, true);
                else SarCl(10, true);
            }
            else ShlCl(10, true);
            int finish = Jmp();
            Patch(positive, Length);
            Mov32(1, 2);
            if (rightWhenNegative) ShlCl(10, true);
            else if (logical) ShrCl(10, true);
            else SarCl(10, true);
            Patch(finish, Length);
            Patch(zero, Length);
            WrapDSPAccumulator40();
            StoreDSPAccumulator(destination);
            SetDSPAccumulatorFlags(0);
            return true;
        }
    }
}
