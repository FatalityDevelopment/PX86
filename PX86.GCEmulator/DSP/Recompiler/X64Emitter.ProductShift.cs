using System;
using System.Collections.Generic;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // LRRI / LSL16'LS / MULXAC'S / ASR16'L with alternating accumulators.
        // AR0 supplies AX0.h, AR3 stores the previous result, AR1 or AR2
        // supplies AC.l and the next AC.m. SXM and linear WR are entry facts.
        internal void EmitProductStream(int index, int input, int first, int groups,
            bool observe, bool memory, bool head, List<(int Site, int PreciseOffset)> checks, int precise)
        {
            MaterializeLazyFlags();
            FlushRetirement();
            EmitBoundary(true, observe, memory, head);
            cachedAccumulators = 0;

            // Check every span before the first write. A non-RAM operand
            // resumes the precise variant at the original LRRI.
            GuestRead(1, 0);
            CmpImm(1, 0x1000 - groups);
            checks.Add((Jcc(7), precise));
            GuestRead(2, 3);
            CmpImm(2, 0x1000 - groups * 2);
            checks.Add((Jcc(7), precise));
            GuestRead(0, input);
            CmpImm(0, 0x1000 - groups * 2);
            checks.Add((Jcc(7), precise));

            // Only the incoming middle word can saturate. Later ASR16
            // results fit in signed 24 bits. Preserve the input address.
            Mov32(11, 0);
            ReadDSPParallelValue(31 - first);
            Mov32(9, 0);
            Mov32(0, 11);
            LoadDSPProduct(8);
            GuestRead(10, 30 + first);
            ShlImm(10, 16);

            for (int i = 0; i < groups; i++)
            {
                // Preserve bus order even when the streams overlap.
                byte offset = (byte)(i * 4);
                Bytes(0x45, 0x0F, 0xB7, 0x5C, 0x46, offset); // movzx r11d,[r14+rax*2+offset]
                Or32(10, 11);
                Mov32(11, 9);
                if (i == 0) GuestRead(9, 29 - first);
                else SarImm(11, 16);
                Bytes(0x66, 0x45, 0x89, 0x5C, 0x56, offset); // store AC.m
                Bytes(0x4D, 0x0F, 0xBF, 0x5C, 0x4E, (byte)(i * 2)); // movsx r11,[r14+rcx*2+i*2]
                Bytes(0x66, 0x45, 0x89, 0x4C, 0x56, (byte)(offset + 2)); // store AC.l

                // LSL16 cleared the low word, so the low product word
                // cannot carry. ASR16 retains bits 16..39 of the sum.
                ShrImm(8, 16, true);
                Add32(10, 8);
                ShlImm(10, 8);
                SarImm(10, 8);
                Mov32(9, 10);
                LoadDspMultiplyOperand(8, 25, true);
                Imul64(8, 11);
                if ((ModeValue & 0x2000) == 0) ShlImm(8, 1, true);

                Bytes(0x45, 0x0F, 0xBF, 0x54, 0x46, (byte)(offset + 2)); // next AC.m
                if (i + 1 < groups) ShlImm(10, 16);
            }

            GuestWrite(26, 11);
            Mov64Imm(11, 0xFFFFFFFFFFL);
            And64(8, 11);
            Store64(12, 20 * 2, 8);
            cachedAccumulators = ProductNormalized;
            AddImm(0, groups * 2);
            GuestWrite(input, 0);
            AddImm(1, groups);
            GuestWrite(0, 1);
            AddImm(2, groups * 2);
            GuestWrite(3, 2);

            int last = first ^ ((groups - 1) & 1);
            GuestWriteImmediate(29 - last, 0);
            GuestWrite(31 - last, 10);
            SarImm(10, 31);
            GuestWrite(17 - last, 10);
            SignExtend32To64(10, 9);
            StoreDSPAccumulator(last);
            EmitLazyStatusStore(0);
            deferredRetirement = groups * 4;
            deferredSuccessor = index + deferredRetirement;
        }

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
