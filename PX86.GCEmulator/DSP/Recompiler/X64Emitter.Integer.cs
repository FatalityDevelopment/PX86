using System;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        private bool EmitPrimaryInteger(ref ICacheEntry op, ushort pc, out bool terminal)
        {
            terminal = false;
            int d = Register(op.Reg0), s = Register(op.Reg1);
            switch (op.Index)
            {
                case O.ASM_NOP:
                case O.ASM_NX:
                    return true;
                case O.ASM_HALT:
                    Load32(0, 15, HWController.DSPInterface.CONTROL * 4);
                    OrImm(0, 4);
                    Store32(15, HWController.DSPInterface.CONTROL * 4, 0);
                    terminal = true;
                    return true;
                case O.ASM_M0:
                case O.ASM_M2:
                case O.ASM_SET15:
                case O.ASM_CLR15:
                case O.ASM_SET16:
                case O.ASM_SET40:
                case O.ASM_SBSET:
                case O.ASM_SBCLR:
                {
                    int bit = op.Index switch
                    {
                        O.ASM_M0 or O.ASM_M2 => 0x2000,
                        O.ASM_SET15 or O.ASM_CLR15 => 0x8000,
                        O.ASM_SET16 or O.ASM_SET40 => 0x4000,
                        _ => unchecked((ushort)op.Reg0)
                    };
                    // SR is a pinned 16-bit register. Modify it in place;
                    // loading EAX, masking and storing is unnecessary.
                    if (op.Index is O.ASM_M0 or O.ASM_SET15 or O.ASM_SET40 or O.ASM_SBSET)
                        Or16ImmMemory(12, DSP.SR * 2, bit);
                    else
                        And16ImmMemory(12, DSP.SR * 2, ~bit);
                    return true;
                }
                case O.ASM_CLRP:
                    Mov64Imm(0, 0x0010_00FF_FFF0_0000L);   // PRODM2:PRODH:PRODM:PRODL
                    Store64(12, 20 * 2, 0);
                    return true;
                case O.ASM_CLR:
                    GuestWriteImmediate(16 + d, 0);
                    GuestWriteImmediate(30 + d, 0);
                    GuestWriteImmediate(28 + d, 0);
                    if (flagsDead) return true;
                    BeginStatusWrite();
                    GuestRead(0, DSP.SR);
                    AndImm(0, ~0x3F);
                    OrImm(0, 0x24);
                    GuestWrite(DSP.SR, 0);
                    EndStatusWrite();
                    return true;
                case O.ASM_ANDF:
                case O.ASM_ANDCF:
                {
                    // These instructions change only SR.TB (bit 6). Test
                    // AC.m directly instead of materializing a boolean,
                    // shifting it, merging a full SR word, then storing it.
                    // ANDF: TB=(AC.m & mask)==0
                    // ANDCF: TB=(AC.m & mask)==mask
                    int mask = op.Immediate & 0xFFFF;
                    if (mask == 0)
                    {
                        Or16ImmMemory(12, DSP.SR * 2, 0x40);
                        return true;
                    }
                    And16ImmMemory(12, DSP.SR * 2, ~0x40);
                    if (op.Index == O.ASM_ANDF)
                        Test16ImmMemory(12, (30 + d) * 2, mask);
                    else if (mask == 0xFFFF)
                        Cmp16ImmMemory(12, (30 + d) * 2, mask);
                    else
                    {
                        GuestRead(0, 30 + d);
                        AndImm(0, mask);
                        CmpImm(0, mask);
                    }
                    int notMatched = Jcc(5); // JNE: no SR.TB
                    Or16ImmMemory(12, DSP.SR * 2, 0x40);
                    Patch(notMatched, Length);
                    return true;
                }
                case O.ASM_ADDARN:
                case O.ASM_SUBARN:
                    if (WrapKnown) StepRegister16(d, op.Index == O.ASM_ADDARN ? 2 : 3, s);
                    else
                    {
                        CalculateDSPAddressNext(d, op.Index == O.ASM_ADDARN ? 2 : 3, s);
                        GuestWrite(d, 0);
                    }
                    return true;
                case O.ASM_IAR:
                case O.ASM_DAR:
                    if (WrapKnown) StepRegister16(d, op.Index == O.ASM_IAR ? 0 : 1, -1);
                    else
                    {
                        CalculateDSPAddressNext(d, op.Index == O.ASM_IAR ? 0 : 1);
                        GuestWrite(d, 0);
                    }
                    return true;
                case O.ASM_LRI:
                case O.ASM_LRIS:
                    // Only the special DSP registers have write-bus side
                    // effects. Ordinary decoded register destinations need
                    // one immediate memory store, not MOV+STORE.
                    if (d < 12 || d == 20 || d == 21 || d == 23 || (d >= 24 && d <= 29))
                        GuestWriteImmediate(d, op.Immediate);
                    else
                    {
                        Mov32Imm(0, op.Immediate);
                        WriteDSPRegister(d);
                    }
                    return true;
                case O.ASM_MRR:
                    ReadDSPRegister(s);
                    WriteDSPRegister(d);
                    return true;
                case O.ASM_NOT:
                case O.ASM_ANDI:
                case O.ASM_ORI:
                case O.ASM_XORI:
                case O.ASM_ANDR:
                case O.ASM_ORR:
                case O.ASM_XORR:
                case O.ASM_ANDC:
                case O.ASM_ORC:
                case O.ASM_XORC:
                {
                    // All destination bits are AC.m's low 16 bits. Use
                    // native word-sized memory ALU instructions rather than
                    // loading the old value and re-storing the new value.
                    // The subsequent flag emitter reads the updated AC.m.
                    int destination = (30 + d) * 2;
                    if (op.Index == O.ASM_NOT)
                        Not16Memory(12, destination);
                    else if (op.Index == O.ASM_ANDI)
                        And16ImmMemory(12, destination, op.Immediate);
                    else if (op.Index == O.ASM_ORI)
                        Or16ImmMemory(12, destination, op.Immediate);
                    else if (op.Index == O.ASM_XORI)
                        Xor16ImmMemory(12, destination, op.Immediate);
                    else
                    {
                        bool accSource = op.Index is O.ASM_ANDC or O.ASM_ORC or O.ASM_XORC;
                        if (accSource && s == d)
                        {
                            if (op.Index == O.ASM_XORC)
                                GuestWriteImmediate(30 + d, 0);
                            // AND/OR with an identical source is a no-op.
                        }
                        else
                        {
                            GuestRead(1, accSource ? 30 + s : 26 + s);
                            if (op.Index is O.ASM_ANDR or O.ASM_ANDC)
                                And16RegMemory(12, destination, 1);
                            else if (op.Index is O.ASM_ORR or O.ASM_ORC)
                                Or16RegMemory(12, destination, 1);
                            else Xor16RegMemory(12, destination, 1);
                        }
                    }
                    EmitACMiddleFlags(d);
                    return true;
                }
                default:
                    return false;
            }
        }

        // Full accumulator = sign-extended 8-bit AC.h, AC.m, AC.l.
        // The load mode bit 0x4000 is respected for both primary/parallel reads.
        // Input: guest register number. Output EAX (16 bits); primary stack
        // side effects happen only when the source is an architectural ST reg.
        private void ReadDSPRegister(int number)
        {
            if (number is 16 or 17)
                Load8(0, 12, number * 2, signed: true);
            else
                GuestRead(0, number);
            if (number is >= 12 and <= 15)
            {
                // MRR reads ST before popping into the ST-visible register.
                Store32(3, JITx86_DSP.OffsetColdValue, 0);
                PopDSPStack(number - 12);
                GuestWrite(number, 0);
                Load32(0, 3, JITx86_DSP.OffsetColdValue);
            }
            else if (number is 18 or 22) AndImm(0, 0xFF);
            else if (number == 19) AndImm(0, 0xFEFF);
            else if (number is 30 or 31)
            {
                // Saturation only in 40-bit load/store mode. 64-bit signed
                // AC value is tested against the signed 32-bit limits.
                if (KnownMode(0x4000, out bool sxm)) { if (sxm) EmitSaturatedACMiddle(number); }
                else
                {
                    ReadSRMode(1); TestImm(1, 0x4000);
                    int noSat = Jcc(4);
                    EmitSaturatedACMiddle(number);
                    Patch(noSat, Length);
                }
            }
        }

        // Input EAX = new register value; special stack/AC/SR semantics are
        // emitted inline, with no managed register helper.
        private void WriteDSPRegister(int number)
        {
            if (number is >= 12 and <= 15)
            {
                Store32(3, JITx86_DSP.OffsetColdValue, 0);
                GuestRead(0, number);
                PushDSPStack(number - 12);
                Load32(0, 3, JITx86_DSP.OffsetColdValue);
            }
            else if (number is 16 or 17)
            {
                ShlImm(0, 24); SarImm(0, 24);
            }
            else if (number is 18 or 22) AndImm(0, 0xFF);
            else if (number == 19) { AndImm(0, 0xFEFF); ModeKnown = 0; }
            else if (number is 30 or 31)
            {
                // Keep EAX (the source value) live while writing the AC.h
                // sign extension and AC.l zero lane. The old code spilled and
                // reloaded EAX twice and sign-extended it unnecessarily.
                if (KnownMode(0x4000, out bool sxm))
                {
                    if (sxm)
                    {
                        GuestWriteImmediate(number - 2, 0);
                        Mov32(2, 0); ShlImm(2, 16); SarImm(2, 31);
                        GuestWrite(number - 14, 2);
                    }
                }
                else
                {
                    ReadSRMode(1); TestImm(1, 0x4000);
                    int noExtend = Jcc(4);
                    GuestWriteImmediate(number - 2, 0);
                    Mov32(2, 0); ShlImm(2, 16); SarImm(2, 31);
                    GuestWrite(number - 14, 2);
                    Patch(noExtend, Length);
                }
            }
            GuestWrite(number, 0);
        }

        // The 40-bit accumulator fits in signed 32 bits exactly when its
        // signed AC.h byte equals the sign extension of AC.m bit 15.
        // AC.l cannot alter either range boundary: the positive limit has
        // low word FFFF and the negative limit has low word 0000.
        // Preserve EAX, which already holds the original AC.m bus value;
        // R8/R9 are volatile native scratch. This emits no host CALL and
        // makes no temporary ChainState loads or stores.
        private void EmitSaturatedACMiddle(int number)
        {
            // AC.h occupies the signed low byte of a pinned ushort register.
            Load8(8, 12, (number - 14) * 2, signed: true);
            GuestRead(9, number, true); // signed 16-bit AC.m
            SarImm(9, 15); // expected sign extension, 0 or -1
            Cmp32(8, 9);
            int fitsSigned32 = Jcc(4); // JE: return the original AC.m
            Test32(8, 8);
            int positiveOverflow = Jcc(9); // JNS
            Mov32Imm(0, 0x8000); // negative saturation
            int done = Jmp();
            Patch(positiveOverflow, Length);
            Mov32Imm(0, 0x7FFF); // positive saturation
            Patch(done, Length);
            Patch(fitsSigned32, Length);
        }

        private void LoadAC64(int ac, int destination)
        {
            // MOVQ reads the signed-40 result without reassembling its three
            // register words. Partial writes invalidate it in NoteWrite.
            if ((cachedAccumulators & (1u << ac)) != 0)
            {
                Byte(0x66); Rex(true, 6 + ac, 0, destination);
                Bytes(0x0f, 0x7e); Modrm(3, 6 + ac, destination);
                return;
            }
            // The accumulator is assembled in destination. Using R10 as the
            // scratch register when destination == R10 destroys its high
            // word. Variable-shift opcodes pass R10 as their destination.
            // R11 is volatile and distinct from the accumulator in that case.
            int scratch = destination == 10 ? 11 : 10;
            // The signed AC.h byte is already byte-addressable. This
            // replaces MOVSX16/SHL/SAR/SHL with MOVSX8/SHL.
            Load8(destination, 12, (16 + ac) * 2, signed: true);
            ShlImm(destination, 32, true);
            GuestRead(scratch, 30 + ac);
            ShlImm(scratch, 16, true);
            Or64(destination, scratch);
            GuestRead(scratch, 28 + ac);
            Or64(destination, scratch);
        }

        private void EmitACMiddleFlags(int ac)
        {
            if (flagsDead) return;
            // SR bits 0..5 are overwritten, upper status bits preserved.
            // AC.m contributes Z/S/TB; full 40-bit AC contributes AS.
            GuestRead(0, 30 + ac, true);
            Mov32(10, 0); // preserve AC.m while LAHF overwrites AH
            Test32(0, 0);
            Byte(0x9F); // lahf: ZF -> AH[6], SF -> AH[7]
            ShrImm(0, 12);
            AndImm(0, 0x0C); // exact DSP Z/S flag positions
            Mov32(1, 0);
            Mov32(2, 10); ShlImm(2, 1); Xor32(2, 10);
            TestImm(2, 0x8000);
            int differentMiddleSign = Jcc(5); // JNE
            OrImm(1, 0x20);
            Patch(differentMiddleSign, Length);
            // Signed-32 overflow of the 40-bit AC depends only on AC.h
            // and AC.m's sign bit; no need to construct the full 40-bit AC.
            Load8(8, 12, (16 + ac) * 2, signed: true);
            Mov32(9, 10); SarImm(9, 15);
            Cmp32(8, 9);
            int fitsMiddle = Jcc(4); // JE
            OrImm(1, 0x10);
            Patch(fitsMiddle, Length);
            BeginStatusWrite();
            GuestRead(0, DSP.SR); AndImm(0, ~0x3F); Or32(0, 1);
            GuestWrite(DSP.SR, 0);
            EndStatusWrite();
        }
    }
}
