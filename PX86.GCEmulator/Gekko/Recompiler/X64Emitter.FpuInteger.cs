using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        private bool EmitFpuInteger(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            if (op.Index is not (Assembly.OpIndexes.ASM_FCTIW or Assembly.OpIndexes.ASM_FCTIWZ))
                return false;
            EmitFpAccess(pc, retiredBefore, false);
            if (op.Index == Assembly.OpIndexes.ASM_FCTIWZ)
            {
                // Truncation does not depend on FPSCR.RN. For a normal input
                // with |x| < 2^31 the conversion cannot be invalid, DAZ cannot
                // apply, and it is inexact exactly when converting the integer
                // back differs. All other inputs take the original sequence.
                bool inRun = fpRunActive;
                if (inRun) EmitFpInexactFirst();
                EmitFprXmm(0, op.Rb);
                Bytes(0x66, 0x49, 0x0f, 0x7e, 0xc1);   // movq r9,xmm0
                Bytes(0x49, 0xd1, 0xe1);               // shl r9,1 (drop sign)
                Bytes(0x49, 0xc1, 0xe9, 53);           // r9 = biased exponent
                Bytes(0x41, 0x83, 0xe9, 1);            // sub r9d,1
                Bytes(0x41, 0x81, 0xf9); Dword(1053); // exponent 1..1053
                int precise = Near(0x83);              // jae (zero/subnormal/large/NaN)
                int convert = length;
                Bytes(0xf2, 0x0f, 0x2c, 0xc0);         // cvttsd2si eax,xmm0
                Bytes(0x41, 0x89, 0xc0);               // r8d = result
                Bytes(0xf2, 0x0f, 0x2a, 0xc8);         // cvtsi2sd xmm1,eax
                Bytes(0x45, 0x31, 0xd2);               // xor r10d,r10d
                Bytes(0x66, 0x0f, 0x2e, 0xc1);         // ucomisd xmm0,xmm1
                Bytes(0x41, 0x0f, 0x95, 0xc2);         // setne r10b: inexact
                Bytes(0x49, 0xb9); Qword(unchecked((long)0xFFF8000000000000UL));
                Bytes(0x4d, 0x09, 0xc1);               // or r9,r8
                Bytes(0x45, 0x85, 0xc0);               // zero result keeps the input sign in bit 32
                int nonZero = Near(0x85);
                Bytes(0x66, 0x49, 0x0f, 0x7e, 0xc3);   // movq r11,xmm0
                Bytes(0x49, 0x0f, 0xba, 0xe3, 63);     // bt r11,63
                int positive = Near(0x83);
                Bytes(0x49, 0x0f, 0xba, 0xe9, 32);     // bts r9,32
                Patch(positive, length); Patch(nonZero, length);
                Bytes(0x4c, 0x89, 0x89); Dword(128 + op.Rd * 16);
                LoadEax(1202);
                Imm(0x25, unchecked((int)~0x00060000u));
                Bytes(0x41, 0x69, 0xd2); Dword(0x02020000); // imul edx,r10d,XX|FI
                Bytes(0x09, 0xd0);
                EmitUpdateFpscrSummary();
                StoreEax(1202);
                EmitFpEnabledException(pc, retiredBefore);
                if (op.Record != 0) EmitRecordCr1FromFpscr();
                int continuation = length;
                Assembly.ICacheEntry full = op;
                DeferStub(precise, () =>
                {
                    // Either zero converts there as well.
                    Bytes(0x66, 0x49, 0x0f, 0x7e, 0xc1);   // movq r9,xmm0
                    Bytes(0x4d, 0x01, 0xc9);               // add r9,r9
                    Patch(Near(0x84), convert);
                    if (inRun) StmxcsrRbx(MxcsrSavedOffset);
                    EmitFpuIntegerFull(ref full, pc, retiredBefore);
                    if (inRun) LdmxcsrRbx(MxcsrSavedOffset);
                    int back = LongJump(); Patch(back, continuation);
                });
                return true;
            }
            EmitFpuIntegerFull(ref op, pc, retiredBefore);
            return true;
        }

        private void EmitFpuIntegerFull(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            EmitFpBeginStatus();
            EmitFprXmm(0, op.Rb);
            // Native conversion obeys the guest rounding direction chosen by
            // EmitFpBeginStatus; FCTIWZ always truncates independently of FPSCR.RN.
            if (op.Index == Assembly.OpIndexes.ASM_FCTIWZ)
                Bytes(0xf2, 0x0f, 0x2c, 0xc0); // cvttsd2si eax,xmm0
            else
                Bytes(0xf2, 0x0f, 0x2d, 0xc0); // cvtsd2si eax,xmm0
            Bytes(0x41, 0x89, 0xc0); // r8d = converted integer
            // Snapshot operation status and restore the caller's host MXCSR.
            Bytes(0x0f, 0xae, 0x5c, 0x24, 4);
            Bytes(0x0f, 0xae, 0x14, 0x24);
            Bytes(0x8b, 0x54, 0x24, 4);
            Bytes(0xf7, 0xc2); Dword(1); // invalid conversion
            int valid = Near(0x84);
            // Overflow to a positive integer saturates at int.MaxValue; NaN
            // and negative overflow yield int.MinValue (matching Gekko).
            Bytes(0x66, 0x0f, 0x57, 0xc9); // xorpd xmm1,xmm1
            Bytes(0x66, 0x0f, 0x2e, 0xc1); // ucomisd xmm0,xmm1
            int notPositive = Near(0x86); // jbe
            int unordered = Near(0x8a);
            Bytes(0x41, 0xb8); Dword(int.MaxValue);
            Patch(notPositive, length); Patch(unordered, length);
            Patch(valid, length);
            // FPR integer word representation: FFF8000000000000 | uint32(value).
            Bytes(0x49, 0xba); Qword(unchecked((long)0xFFF8000000000000UL));
            Bytes(0x4d, 0x09, 0xc2); // or r10,r8
            // Preserve the sign of negative zero in bit 32.
            Bytes(0x45, 0x85, 0xc0); // test r8d,r8d
            int nonZero = Near(0x85);
            Bytes(0x66, 0x49, 0x0f, 0x7e, 0xc1); // movq r9,xmm0
            Bytes(0x49, 0x0f, 0xba, 0xe1, 63); // bt r9,63
            int positiveZero = Near(0x83); // jnc
            Bytes(0x49, 0x0f, 0xba, 0xea, 32); // bts r10,32
            Patch(positiveZero, length); Patch(nonZero, length);
            Bytes(0x4c, 0x89, 0x91); Dword(128 + op.Rd * 16);
            LoadEax(1202);
            Imm(0x25, unchecked((int)~0x00060000u));
            Bytes(0x8b, 0x54, 0x24, 4);
            Bytes(0xf7, 0xc2); Dword(1);
            int noInvalid = Near(0x84);
            Imm(0x0d, 0x00000100); // VXCVI
            Patch(noInvalid, length);
            Bytes(0xf7, 0xc2); Dword(0x20);
            int noInexact = Near(0x84);
            Imm(0x0d, 0x02020000); // XX + FI
            Patch(noInexact, length);
            EmitUpdateFpscrSummary();
            StoreEax(1202);
            EmitFpEnabledException(pc, retiredBefore);
            if (op.Record != 0) EmitRecordCr1FromFpscr();
        }
    }
}
