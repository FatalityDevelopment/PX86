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
                Bytes(0x66, 0x0f, 0x10, 0x81); Dword(128 + firstReg * 16); // movupd xmm0,[FA]
                int lanes = (firstLane >> 3) | (secondLane >> 2);
                if (firstReg != op.Rb)
                {
                    Bytes(0x66, 0x0f, 0x10, 0x89); Dword(128 + op.Rb * 16);
                    Bytes(0x66, 0x0f, 0xc6, 0xc1, (byte)lanes);           // shufpd xmm0,xmm1,lanes
                }
                else if (lanes != 2)
                    Bytes(0x66, 0x0f, 0xc6, 0xc0, (byte)lanes);           // shufpd xmm0,xmm0,lanes
                Bytes(0x66, 0x0f, 0x11, 0x81); Dword(128 + op.Rd * 16);
            }
            else
            {
                Bytes(0x48, 0x8b, 0x81); Dword(128 + firstReg * 16 + firstLane);
                if (paired)
                {
                    Bytes(0x48, 0x8b, 0x91); Dword(128 + op.Rb * 16 + secondLane);
                }
                switch (op.Index)
                {
                    case Assembly.OpIndexes.ASM_FABS:
                    case Assembly.OpIndexes.ASM_PS_ABS:
                        Bytes(0x48, 0x0f, 0xba, 0xf0, 0x3f); // btr rax,63
                        if (paired) Bytes(0x48, 0x0f, 0xba, 0xf2, 0x3f); // btr rdx,63
                        break;
                    case Assembly.OpIndexes.ASM_FNABS:
                    case Assembly.OpIndexes.ASM_PS_NABS:
                        Bytes(0x48, 0x0f, 0xba, 0xe8, 0x3f); // bts rax,63
                        if (paired) Bytes(0x48, 0x0f, 0xba, 0xea, 0x3f); // bts rdx,63
                        break;
                    case Assembly.OpIndexes.ASM_FNEG:
                    case Assembly.OpIndexes.ASM_PS_NEG:
                        Bytes(0x48, 0x0f, 0xba, 0xf8, 0x3f); // btc rax,63
                        if (paired) Bytes(0x48, 0x0f, 0xba, 0xfa, 0x3f); // btc rdx,63
                        break;
                }
                Bytes(0x48, 0x89, 0x81); Dword(128 + op.Rd * 16);
                if (paired)
                {
                    Bytes(0x48, 0x89, 0x91); Dword(136 + op.Rd * 16);
                }
            }
            if (op.Record != 0)
            {
                EndFpRun();
                Bytes(0x8b, 0x81); Dword(1202 * 4); // eax = FPSCR
                Bytes(0xc1, 0xe8, 0x04);            // shr eax,4
                Imm(0x25, 0x0f000000);
                LoadEdx(1200);                       // edx = CR
                Bytes(0x81, 0xe2); Dword(unchecked((int)0xf0ffffff));
                Bytes(0x09, 0xd0);                   // or eax,edx
                StoreCrEax();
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
