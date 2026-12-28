using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // Bit-preserving floating-register operations can be compiled exactly
        // without approximating FPSCR arithmetic status. Unsupported floating
        // arithmetic is deliberately not routed to an interpreter.
        private bool EmitFloatingMove(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool paired = op.Index is Assembly.OpIndexes.ASM_PS_MR or
                Assembly.OpIndexes.ASM_PS_ABS or Assembly.OpIndexes.ASM_PS_NABS or
                Assembly.OpIndexes.ASM_PS_NEG or Assembly.OpIndexes.ASM_PS_MERGE00 or
                Assembly.OpIndexes.ASM_PS_MERGE01 or Assembly.OpIndexes.ASM_PS_MERGE10 or
                Assembly.OpIndexes.ASM_PS_MERGE11;
            if (!paired && op.Index is not (Assembly.OpIndexes.ASM_FMR or Assembly.OpIndexes.ASM_FABS or
                Assembly.OpIndexes.ASM_FNABS or Assembly.OpIndexes.ASM_FNEG)) return false;

            EmitFpAccess(pc, retiredBefore, paired);

            // FPR[register].ps0 is an IEEE-754 64-bit value at word 32 + 4*N.
            // PowerPC FMR/FABS/FNABS/FNEG leave the paired-single ps1 intact.
            int firstReg = op.Rb;
            int firstLane = 0, secondLane = 8;
            if (op.Index is Assembly.OpIndexes.ASM_PS_MERGE00 or Assembly.OpIndexes.ASM_PS_MERGE01 or
                Assembly.OpIndexes.ASM_PS_MERGE10 or Assembly.OpIndexes.ASM_PS_MERGE11)
            {
                firstReg = op.Ra;
                firstLane = op.Index is Assembly.OpIndexes.ASM_PS_MERGE10 or Assembly.OpIndexes.ASM_PS_MERGE11 ? 8 : 0;
                secondLane = op.Index is Assembly.OpIndexes.ASM_PS_MERGE01 or Assembly.OpIndexes.ASM_PS_MERGE11 ? 8 : 0;
            }
            // PS_MR and the four merges move raw bits. Read both
            // operands before writing either lane, including when FD aliases
            // an input. One paired store feeds subsequent packed arithmetic.
            if (paired && op.Index is not (Assembly.OpIndexes.ASM_PS_ABS or
                Assembly.OpIndexes.ASM_PS_NABS or Assembly.OpIndexes.ASM_PS_NEG))
            {
                LoadFprPair(0, firstReg);
                int lanes = (firstLane >> 3) | (secondLane >> 2);
                if (firstReg != op.Rb)
                {
                    LoadFprPair(1, op.Rb);
                    Bytes(0x66, 0x0f, 0xc6, 0xc1, (byte)lanes);           // shufpd xmm0,xmm1,lanes
                }
                else if (lanes != 2)
                    Bytes(0x66, 0x0f, 0xc6, 0xc0, (byte)lanes);           // shufpd xmm0,xmm0,lanes
                Bytes(0x66, 0x0f, 0x11, 0x81); Dword(128 + op.Rd * 16);
                KeepFpr(0, op.Rd, pair: true);
            }
            else
            {
                if (paired) LoadFprPair(0, op.Rb); else EmitFprXmm(0, op.Rb);
                switch (op.Index)
                {
                    case Assembly.OpIndexes.ASM_FABS:
                    case Assembly.OpIndexes.ASM_PS_ABS:
                        Bytes(0x66, 0x0f, 0x54, 0x05); RipConstant(QuantAbsConstant); // andpd
                        break;
                    case Assembly.OpIndexes.ASM_FNABS:
                    case Assembly.OpIndexes.ASM_PS_NABS:
                        Bytes(0x66, 0x0f, 0x56, 0x05); RipConstant(DoubleSigns);      // orpd
                        break;
                    case Assembly.OpIndexes.ASM_FNEG:
                    case Assembly.OpIndexes.ASM_PS_NEG:
                        Bytes(0x66, 0x0f, 0x57, 0x05); RipConstant(DoubleSigns);      // xorpd
                        break;
                }
                if (paired) { Bytes(0x66, 0x0f, 0x11, 0x81); Dword(128 + op.Rd * 16); }
                else EmitXmmFpr(0, op.Rd);
                KeepFpr(0, op.Rd, paired);
            }
            if (op.Record != 0)
            {
                EndFpRun();
                Bytes(0x8b, 0x81); Dword(1202 * 4); // eax = FPSCR
                Bytes(0xc1, 0xe8, 28);              // shr eax,28
                StoreCrFieldAl(1);
            }
            return true;
        }

        private static int ExceptionCauseOffset()
        {
            Gekko.RuntimeState s = default;
            unsafe { return (int)((byte*)&s.ExceptionCause - (byte*)&s); }
        }
    }
}
