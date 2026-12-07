using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        private bool EmitFloatingCompare(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool paired = op.Index is Assembly.OpIndexes.ASM_PS_CMPO0 or Assembly.OpIndexes.ASM_PS_CMPO1 or
                Assembly.OpIndexes.ASM_PS_CMPU0 or Assembly.OpIndexes.ASM_PS_CMPU1;
            bool ordered = op.Index is Assembly.OpIndexes.ASM_FCMPO or
                Assembly.OpIndexes.ASM_PS_CMPO0 or Assembly.OpIndexes.ASM_PS_CMPO1;
            if (!paired && op.Index is not (Assembly.OpIndexes.ASM_FCMPO or Assembly.OpIndexes.ASM_FCMPU))
                return false;

            EmitFpAccess(pc, retiredBefore, paired);
            // Without per-op trap checks MSR.FE0/FE1 is guarded clear once per
            // section: no FP-enabled exception can be taken here.
            bool traps = JITx86_Gekko.FpTrapChecks;
            if (!traps) EmitFeGuard(pc, retiredBefore);
            // A pending FPRF is classified first (the compare replaces FPCC,
            // keeps C). Inside an FP run (never with trap checks) the compares
            // run under the host MXCSR (no DAZ, no IE from a SNaN).
            bool inRun = fpRunActive;
            EmitMaterializeFprfForCompare();
            int lane = op.Index is Assembly.OpIndexes.ASM_PS_CMPO1 or Assembly.OpIndexes.ASM_PS_CMPU1 ? 8 : 0;
            int a = 128 + op.Ra * 16 + lane, b = 128 + op.Rb * 16 + lane;
            int field = op.Rd >> 2, shiftField = 28 - field * 4;
            // Ordered operands (no NaN): FCMPU/FCMPO change only the CR field
            // and FPSCR.FPCC; no VXSNAN/VXVC, FX or summary bit can change.
            // A NaN operand takes the complete original sequence out of line.
            if (inRun) { StmxcsrRbx(MxcsrSavedOffset); LdmxcsrRbx(HostMxcsrOffset); }
            Bytes(0xf2, 0x0f, 0x10, 0x81); Dword(a); // movsd xmm0,[FRA]
            Bytes(0x66, 0x0f, 0x2e, 0x81); Dword(b); // ucomisd xmm0,[FRB]
            if (inRun) LdmxcsrRbx(MxcsrSavedOffset);  // flags unaffected
            int nanOperand = Near(0x8a);              // jp
            Bytes(0xba); Dword(4 << shiftField);      // GT
            CmovCrBits(0x42, field);                  // cmovb edx,LT
            CmovCrBits(0x44, 16 + field);             // cmovz edx,EQ
            Bytes(0x81, 0xA1); Dword(1200 * 4); Dword(unchecked((int)~(15u << shiftField)));
            Bytes(0x09, 0x91); Dword(1200 * 4);       // or [CR],edx
            Bytes(0x89, 0xd0);                        // FPCC = the same nibble at bit 12
            if (shiftField > 12) Bytes(0xc1, 0xe8, (byte)(shiftField - 12));
            else if (shiftField < 12) Bytes(0xc1, 0xe0, (byte)(12 - shiftField));
            Bytes(0x81, 0xA1); Dword(1202 * 4); Dword(unchecked((int)~0x0000F000u));
            Bytes(0x09, 0x81); Dword(1202 * 4);       // or [FPSCR],eax
            int fastDone = -1, fastNoTrap = -1;
            if (traps)
            {
                Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x900); // MSR.FE0/FE1
                fastDone = Near(0x84);
                Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(0x40000000); // FEX
                fastNoTrap = Near(0x84);
                EmitFault(Gekko.EXC_Program, 0x00100000u, pc, retiredBefore);
            }
            int continuation = length;
            if (traps) { Patch(fastDone, continuation); Patch(fastNoTrap, continuation); }
            if (!traps)
            {
                // NaN operand: the shared handler (the result is unordered).
                ulong meta = ((ulong)pc << 32) | (ordered ? 1ul << 15 : 0) | ((ulong)(uint)field << 12) |
                    ((ulong)(uint)((b - 128) >> 3) << 6) | (uint)((a - 128) >> 3);
                DeferStub(nanOperand, () => EmitSlowStub(meta, continuation, HandlerFpCompareNaN));
                return true;
            }
            Assembly.ICacheEntry full = op;
            DeferStub(nanOperand, () =>
            {
                if (inRun) { StmxcsrRbx(MxcsrSavedOffset); LdmxcsrRbx(HostMxcsrOffset); }
                EmitFloatingCompareFull(ref full, a, b, ordered, pc, retiredBefore, traps);
                if (inRun) LdmxcsrRbx(MxcsrSavedOffset);
                int back = LongJump(); Patch(back, continuation);
            });
            return true;
        }

        // FCMPU/FCMPO/PS_CMP* with a NaN operand, without FP trap checks: the
        // complete compare for an unordered result (CR field and FPCC = FU,
        // VXSNAN per signalling operand, VXVC for an ordered compare unless a
        // signalling NaN meets VE, FX and the summary bits). No FP operation:
        // the run's MXCSR is untouched. Metadata: [5:0] FRA, [11:6] FRB (FPR
        // index * 2 + lane), [14:12] CR field, [15] ordered.
        private void EmitFpCompareNaNHandler()
        {
            Bytes(0x4c, 0x89, 0x93); Dword(HandlerContinuationOffset);
            Bytes(0x49, 0x89, 0xca);                                  // mov r10,rcx: bank
            Bytes(0x44, 0x89, 0xd8);                                  // eax = metadata
            Bytes(0xc1, 0xe8, 12); Bytes(0x83, 0xe0, 7);              // CR field
            Bytes(0x8d, 0x0c, 0x85); Dword(0);                        // ecx = field*4
            Bytes(0xf7, 0xd9); Bytes(0x83, 0xc1, 28);                 // cl = 28 - field*4
            Bytes(0xba); Dword(15); Bytes(0xd3, 0xe2); Bytes(0xf7, 0xd2);
            Bytes(0x41, 0x21, 0x92); Dword(1200 * 4);                 // and [r10+CR],~field
            Bytes(0xba); Dword(1); Bytes(0xd3, 0xe2);
            Bytes(0x41, 0x09, 0x92); Dword(1200 * 4);                 // or [r10+CR],FU
            Bytes(0x4c, 0x89, 0xd1);                                  // mov rcx,r10
            Bytes(0x81, 0xa1); Dword(1202 * 4); Dword(unchecked((int)~0x0000F000u));
            Bytes(0x81, 0x89); Dword(1202 * 4); Dword(0x1000);         // FPCC = FU
            Bytes(0x45, 0x31, 0xc9);                                  // xor r9d,r9d
            for (int shift = 0; shift <= 6; shift += 6)
            {
                Bytes(0x44, 0x89, 0xd8);
                if (shift != 0) Bytes(0xc1, 0xe8, (byte)shift);
                Bytes(0x83, 0xe0, 63);
                Bytes(0x48, 0x8b, 0x84, 0xc1); Dword(128);            // rax = [rcx+rax*8+FPR]
                Bytes(0x48, 0x01, 0xc0);                              // shl rax,1
                Bytes(0x48, 0xba); Qword(unchecked((long)0xFFE0000000000000ul));
                Bytes(0x48, 0x39, 0xd0);
                int notNaN = Near(0x86);                              // jbe
                Bytes(0x48, 0x0f, 0xba, 0xe0, 0x34);                  // bt rax,52: quiet
                int quiet = Near(0x82);
                Bytes(0x41, 0x81, 0xc9); Dword(0x01000000);           // VXSNAN
                Patch(notNaN, length); Patch(quiet, length);
            }
            Bytes(0x41, 0xf7, 0xc3); Dword(1 << 15);                  // ordered?
            int unorderedForm = Near(0x84);
            Bytes(0x41, 0xf7, 0xc1); Dword(0x01000000);
            int setInvalid = Near(0x84);                              // no signalling NaN
            Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(0x80);          // VE
            int suppressInvalid = Near(0x85);
            Patch(setInvalid, length);
            Bytes(0x41, 0x81, 0xc9); Dword(0x00080000);               // VXVC
            Patch(suppressInvalid, length); Patch(unorderedForm, length);
            Bytes(0x8b, 0x81); Dword(1202 * 4);                       // eax = FPSCR
            Bytes(0x41, 0x89, 0xc2); Bytes(0x41, 0xf7, 0xd2); Bytes(0x45, 0x21, 0xca);
            int noNew = Near(0x84);
            Imm(0x0d, unchecked((int)0x80000000));                    // FX
            Patch(noNew, length);
            Bytes(0x44, 0x09, 0xc8);                                  // or eax,r9d
            EmitUpdateFpscrSummary();
            Bytes(0x89, 0x81); Dword(1202 * 4);                       // FPSCR = eax
            EmitHandlerReturn();
        }

        private void EmitFloatingCompareFull(ref Assembly.ICacheEntry op, int a, int b, bool ordered, uint pc, int retiredBefore, bool traps = true)
        {
            Bytes(0xf2, 0x0f, 0x10, 0x81); Dword(a); // movsd xmm0,[FRA]
            Bytes(0x66, 0x0f, 0x2e, 0x81); Dword(b); // ucomisd xmm0,[FRB]
            int unordered = Near(0x8a), lower = Near(0x82), greater = Near(0x87);
            Bytes(0xba); Dword(2); // EQ
            int fieldDoneEq = LongJump();
            Patch(lower, length);
            Bytes(0xba); Dword(8); // LT
            int fieldDoneLt = LongJump();
            Patch(greater, length);
            Bytes(0xba); Dword(4); // GT
            int fieldDoneGt = LongJump();
            Patch(unordered, length);
            Bytes(0xba); Dword(1); // unordered
            Patch(fieldDoneEq, length); Patch(fieldDoneLt, length); Patch(fieldDoneGt, length);
            // Field in EDX; capture comparison result in the requested CR nibble.
            int shift = 28 - (op.Rd >> 2) * 4;
            Bytes(0x89, 0xd0); // mov eax,edx
            if (shift != 0) Bytes(0xc1, 0xe0, (byte)shift);
            Bytes(0x8b, 0x91); Dword(1200 * 4);
            Bytes(0x81, 0xe2); Dword(unchecked((int)~(15u << shift)));
            Bytes(0x09, 0xd0);
            StoreCrEax();
            // FPRF comparison field lives in FPSCR bits 12..15.
            Bytes(0x8b, 0x81); Dword(1202 * 4);
            Imm(0x25, unchecked((int)~0x0000F000u));
            // Recover the compare nibble from the CR field just written.
            Bytes(0x8b, 0x91); Dword(1200 * 4);
            if (shift != 0) Bytes(0xc1, 0xea, (byte)shift);
            Bytes(0x81, 0xe2); Dword(15);
            Bytes(0xc1, 0xe2, 12);
            Bytes(0x09, 0xd0);
            StoreEax(1202);

            // NaN check is unsigned absbits > +infinity; bit 51 distinguishes
            // quiet from signalling NaN. R9D collects VXSNAN/VXVC.
            Bytes(0x45, 0x31, 0xc9); // xor r9d,r9d
            for (int off = 0; off < 2; off++)
            {
                Bytes(0x48, 0x8b, 0x81); Dword(off == 0 ? a : b); // mov rax,[FPR]
                Bytes(0x49, 0x89, 0xc2); // mov r10,rax
                Bytes(0x49, 0xd1, 0xe2); // shl r10,1
                Bytes(0x49, 0xbb); Qword(unchecked((long)0xFFE0000000000000ul));
                Bytes(0x4d, 0x39, 0xda); // cmp r10,r11
                int finite = Near(0x86); // jbe: not NaN
                Bytes(0x49, 0x0f, 0xba, 0xe2, 0x34); // bt r10,52
                int quiet = Near(0x82); // jc
                Bytes(0x41, 0x81, 0xc9); Dword(0x01000000); // VXSNAN
                Patch(finite, length); Patch(quiet, length);
            }
            if (ordered)
            {
                // VXVC is raised for unordered comparisons except when a
                // signalling NaN is already being trapped with VE enabled.
                Bytes(0x8b, 0x81); Dword(1200 * 4);
                if (shift != 0) Bytes(0xc1, 0xe8, (byte)shift);
                Bytes(0x83, 0xe0, 15);
                Bytes(0x83, 0xf8, 1);
                int notNaN = Near(0x85);
                Bytes(0x41, 0xf7, 0xc1); Dword(0x01000000);
                int setInvalid = Near(0x84); // not a signaling NaN
                Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(0x80);
                int suppressInvalid = Near(0x85);
                Patch(setInvalid, length);
                Bytes(0x41, 0x81, 0xc9); Dword(0x00080000);
                Patch(suppressInvalid, length); Patch(notNaN, length);
            }
            Bytes(0x8b, 0x81); Dword(1202 * 4); // eax=FPSCR
            Bytes(0x41, 0x89, 0xc2); // r10d = original FPSCR
            Bytes(0x41, 0xf7, 0xd2); // not r10d
            Bytes(0x45, 0x21, 0xca); // and r10d,r9d
            Bytes(0x45, 0x85, 0xd2); // test r10d,r10d
            int noNew = Near(0x84);
            Imm(0x0d, unchecked((int)0x80000000)); // FX
            Patch(noNew, length);
            Bytes(0x44, 0x09, 0xc8); // or eax,r9d
            EmitUpdateFpscrSummary();
            StoreEax(1202);
            // Program exception is raised only when an enabled FPSCR exception
            // meets guest MSR FE0/FE1.
            if (!traps) return;
            Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(0x40000000);
            int normal = Near(0x84);
            Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x900);
            int noMSR = Near(0x84);
            EmitFault(Gekko.EXC_Program, 0x00100000u, pc, retiredBefore);
            Patch(normal, length); Patch(noMSR, length);
        }
    }
}
