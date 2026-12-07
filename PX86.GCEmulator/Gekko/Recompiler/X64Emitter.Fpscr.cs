using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        private void EmitUpdateFpscrSummary()
        {
            // EAX contains the architectural FPSCR. Generate the exact VX and
            // FEX equations with integer ALU instructions instead of emitting
            // five separate test/conditional-jump trees on every FP operation.
            // VX = ((FPSCR & 0x01F80700) != 0).
            Bytes(0x89, 0xc2);                                  // mov edx,eax
            Bytes(0x81, 0xe2); Dword(0x01F80700);              // and edx,exceptionMask
            Bytes(0xf7, 0xda);                                  // neg edx: CF=nonzero
            Bytes(0x19, 0xd2);                                  // sbb edx,edx -> 0/-1
            Bytes(0x81, 0xe2); Dword(0x20000000);              // mask VX
            Imm(0x25, unchecked((int)~0x20000000u));            // clear old VX
            Bytes(0x09, 0xd0);                                  // or eax,edx

            // FEX = OR of (VX,OX,UX,ZX,XX) AND (VE,OE,UE,ZE,XE).
            // The five exception flags occupy bits 29..25 and their enable
            // partners occupy bits 7..3, exactly 22 positions below.
            Bytes(0x89, 0xc2);                                  // mov edx,eax
            Bytes(0xc1, 0xea, 22);                              // shr edx,22
            Bytes(0x21, 0xc2);                                  // and edx,eax
            Bytes(0x81, 0xe2); Dword(0x000000f8);              // only paired flags
            Bytes(0xf7, 0xda);                                  // neg edx: CF=nonzero
            Bytes(0x19, 0xd2);                                  // sbb edx,edx
            Bytes(0x81, 0xe2); Dword(0x40000000);              // mask FEX
            Imm(0x25, unchecked((int)~0x40000000u));            // clear old FEX
            Bytes(0x09, 0xd0);                                  // or eax,edx
        }

        private int NearFromTest(byte cc, params byte[] test)
        {
            Bytes(test);
            return Near(cc);
        }

        private void EmitRecordCr1FromFpscr()
        {
            LoadEax(1202);
            Bytes(0xc1, 0xe8, 0x04); // shr eax,4
            Imm(0x25, 0x0F000000);
            LoadEdx(1200);
            Bytes(0x81, 0xe2); Dword(unchecked((int)0xF0FFFFFF));
            Bytes(0x09, 0xd0);
            StoreCrEax();
        }

        private bool EmitFloatingStatus(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_MFFS:
                case Assembly.OpIndexes.ASM_MCRFS:
                case Assembly.OpIndexes.ASM_MTFSB0:
                case Assembly.OpIndexes.ASM_MTFSB1:
                case Assembly.OpIndexes.ASM_MTFSF:
                case Assembly.OpIndexes.ASM_MTFSFI:
                    break;
                default: return false;
            }

            EmitFpUnitEnabled(pc, retiredBefore);
            EmitMaterializeFprf();
            if (op.Index == Assembly.OpIndexes.ASM_MFFS)
            {
                LoadEax(1202);
                Bytes(0x48, 0xba); Qword(unchecked((long)0xFFF8000000000000ul));
                Bytes(0x48, 0x09, 0xd0);              // or rax,rdx
                Bytes(0x48, 0x89, 0x81); Dword(128 + op.Rd * 16);
                if (op.Record != 0) EmitRecordCr1FromFpscr();
                return true;
            }

            if (op.Index == Assembly.OpIndexes.ASM_MCRFS)
            {
                int source = 28 - (op.Ra >> 2) * 4;
                int destination = 28 - (op.Rd >> 2) * 4;
                LoadEax(1202);
                if (source != 0) Bytes(0xc1, 0xe8, (byte)source);
                Imm(0x25, 15);
                if (destination != 0) Bytes(0xc1, 0xe0, (byte)destination);
                LoadEdx(1200);
                Bytes(0x81, 0xe2); Dword(unchecked((int)~(15u << destination)));
                Bytes(0x09, 0xd0);
                StoreCrEax();
                LoadEax(1202);
                Imm(0x25, unchecked((int)~((15u << source) & 0x9FF80700u)));
            }
            else if (op.Index is Assembly.OpIndexes.ASM_MTFSB0 or Assembly.OpIndexes.ASM_MTFSB1)
            {
                LoadEax(1202);
                uint mask = 1u << (31 - op.Rd);
                if (op.Index == Assembly.OpIndexes.ASM_MTFSB0)
                    Imm(0x25, unchecked((int)~mask));
                else Imm(0x0d, unchecked((int)mask));
            }
            else if (op.Index == Assembly.OpIndexes.ASM_MTFSF)
            {
                uint fields = (uint)(((op.Rd & 15) << 4) | (op.Ra >> 1));
                uint mask = 0;
                for (int field = 0; field < 8; field++)
                    if ((fields & (1u << field)) != 0) mask |= 15u << (field * 4);
                LoadEax(1202);
                Imm(0x25, unchecked((int)~mask));
                Bytes(0x8b, 0x91); Dword(128 + op.Rb * 16); // low word of FPR[FRB]
                Bytes(0x81, 0xe2); Dword(unchecked((int)mask));
                Bytes(0x09, 0xd0);
            }
            else
            {
                int shift = 28 - (op.Rd >> 2) * 4;
                LoadEax(1202);
                Imm(0x25, unchecked((int)~(15u << shift)));
                Imm(0x0d, (op.Rb >> 1) << shift);
            }
            EmitUpdateFpscrSummary();
            StoreEax(1202);
            // FPSCR.RN/NI may have changed: the next FP run uses the new mode.
            EmitRefreshGuestMxcsr();
            if (op.Record != 0 && op.Index != Assembly.OpIndexes.ASM_MCRFS)
                EmitRecordCr1FromFpscr();
            return true;
        }
    }
}
