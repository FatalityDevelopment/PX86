using System;
using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // LFS, LFS, FCMP, BC, B/FMR, STFS. With no intervening
        // observer only the last comparison and final FPR pair survive.
        internal int EmitFloatingSelection(Span<Assembly.ICacheEntry> ops, int lanes, uint pc)
        {
            ref readonly Assembly.ICacheEntry a = ref ops[0];
            ref readonly Assembly.ICacheEntry b = ref ops[1];
            int bit = ops[3].BI;
            EndFpRun();
            EmitFpUnitEnabled(pc, 0);
            EmitPseGuard(pc, 0);
            EmitFeGuard(pc, 0);

            // R11 = second array. R10 = first array, both read and written.
            // Validate both spans before changing any guest data. The
            // ordinary CFG below retains the exact access and fault order.
            // Preserve scalar conversion semantics for a host that treats
            // subnormal inputs as zero. The guest FP run has already ended.
            Byte(0xf6); RbxOperand(0, HostMxcsrOffset); Byte(0x40);
            int denormalsAreZero = Near(0x85);
            int size = lanes * 4;
            EmitEffectiveAddress(b.Ra, 0, b.Displacement, false);
            Bytes(0x89, 0xd0, 0xc1, 0xc8, 2);          // mov eax,edx; ror eax,2
            Imm(0x25, unchecked((int)0xc00003ff));
            Imm(0x3d, (4096 - size) >> 2);
            int sourceSpan = Near(0x87);
            PageIndexR9();
            Bytes(0x4f, 0x8b, 0x5c, 0x0d, 4);
            Bytes(0x47, 0x39, 0x7c, 0x0d, 24);
            int sourceTag = Near(0x85);
            Bytes(0x49, 0x01, 0xd3);                    // add r11,rdx

            EmitEffectiveAddress(a.Ra, 0, a.Displacement, false);
            Bytes(0x89, 0xd0, 0xc1, 0xc8, 2);
            Imm(0x25, unchecked((int)0xc00003ff));
            Imm(0x3d, (4096 - size) >> 2);
            int targetSpan = Near(0x87);
            PageIndexR9();
            Bytes(0x4f, 0x8b, 0x54, 0x0e, 4);
            Bytes(0x47, 0x39, 0x7c, 0x0e, 24);
            int writeTag = Near(0x85);
            Bytes(0x47, 0x39, 0x7c, 0x0d, 24);
            int readTag = Near(0x85);
            Bytes(0x4f, 0x3b, 0x54, 0x0d, 4);
            int different = Near(0x85);
            Bytes(0x49, 0x01, 0xd2);                    // add r10,rdx
            Bytes(0x43, 0x2b, 0x54, 0x0e, 0);          // backing offset
            Bytes(0x4c, 0x89, 0xd0, 0x4c, 0x29, 0xd8); // rax = destination - source
            Bytes(0x48, 0x83, 0xf8, (byte)size);
            int overlap = Near(0x82);

            if (lanes == 4)
            {
                Bytes(0x41, 0x0f, 0x10, 0x02);         // movups xmm0,[r10]
                Bytes(0x41, 0x0f, 0x10, 0x0b);         // movups xmm1,[r11]
            }
            else
            {
                Bytes(0xf3, 0x41, 0x0f, 0x7e, 0x02);   // movq xmm0,[r10]
                Bytes(0xf3, 0x41, 0x0f, 0x7e, 0x0b);
                if (lanes == 3)
                {
                    Bytes(0xf3, 0x41, 0x0f, 0x10, 0x52, 8);
                    Bytes(0xf3, 0x41, 0x0f, 0x10, 0x5b, 8);
                    Bytes(0x0f, 0x16, 0xc2, 0x0f, 0x16, 0xcb); // movlhps
                }
            }
            Bytes(0x0f, 0x28, 0xd0);                   // movaps xmm2,xmm0
            Bytes(0x0f, 0xc2, 0xd1, 3);                // cmpunordps xmm2,xmm1
            Bytes(0x0f, 0x50, 0xc2, 0x85, 0xc0);
            int unordered = Near(0x85);

            // MINPS/MAXPS return the second operand on equality, including
            // opposite signed zeros, just as the conditional FMR does.
            Bytes(0x0f, 0x28, 0xd0);
            Bytes(0x0f, (bit & 1) == 0 ? (byte)0x5d : (byte)0x5f, 0xd1);
            if (lanes == 4) Bytes(0x41, 0x0f, 0x11, 0x12);
            else Bytes(0x66, 0x41, 0x0f, 0xd6, 0x12);
            byte last = (byte)((lanes - 1) * 0x55);
            Bytes(0x0f, 0xc6, 0xd2, last);             // final selected value
            if (lanes == 3) Bytes(0xf3, 0x41, 0x0f, 0x11, 0x52, 8);
            EmitGxStamp();
            Bytes(0x0f, 0xc6, 0xc0, last);
            Bytes(0x0f, 0xc6, 0xc9, last);
            if (JITx86_Gekko.PseAssumed)
            {
                Bytes(0x0f, 0x14, 0xd0);              // ps1 retains the first LFS
                Bytes(0x0f, 0x5a, 0xd2, 0x0f, 0x5a, 0xd9);
                Bytes(0x66, 0x0f, 0x11, 0x91); Dword(128 + a.Rd * 16);
                Bytes(0x66, 0x0f, 0x11, 0x99); Dword(128 + b.Rd * 16);
            }
            else
            {
                Bytes(0xf3, 0x0f, 0x5a, 0xd2, 0xf3, 0x0f, 0x5a, 0xd9);
                Bytes(0xf2, 0x0f, 0x11, 0x91); Dword(128 + a.Rd * 16);
                Bytes(0xf2, 0x0f, 0x11, 0x99); Dword(128 + b.Rd * 16);
            }
            // The last lane is still in XMM0/XMM1, before selection.
            EmitFloatingCompare(ref ops[2], pc, 0, selected: true);
            EmitCfgRetire(6 * lanes);
            int done = LongJump();
            Patch(denormalsAreZero, length);
            Patch(sourceSpan, length); Patch(sourceTag, length);
            Patch(targetSpan, length); Patch(writeTag, length); Patch(readTag, length);
            Patch(different, length); Patch(overlap, length); Patch(unordered, length);
            return done;
        }

        private bool EmitFloatingCompare(ref Assembly.ICacheEntry op, uint pc, int retiredBefore, bool selected = false)
        {
            bool paired = op.Index is Assembly.OpIndexes.ASM_PS_CMPO0 or Assembly.OpIndexes.ASM_PS_CMPO1 or
                Assembly.OpIndexes.ASM_PS_CMPU0 or Assembly.OpIndexes.ASM_PS_CMPU1;
            bool ordered = op.Index is Assembly.OpIndexes.ASM_FCMPO or
                Assembly.OpIndexes.ASM_PS_CMPO0 or Assembly.OpIndexes.ASM_PS_CMPO1;
            if (!paired && op.Index is not (Assembly.OpIndexes.ASM_FCMPO or Assembly.OpIndexes.ASM_FCMPU))
                return false;

            EmitFpAccess(pc, retiredBefore, paired);
            // The only exception of a compare is an invalid operation.
            bool traps = JITx86_Gekko.FpCompareTraps;
            EmitFeGuard(pc, retiredBefore);
            int lane = op.Index is Assembly.OpIndexes.ASM_PS_CMPO1 or Assembly.OpIndexes.ASM_PS_CMPU1 ? 8 : 0;
            int a = 128 + op.Ra * 16 + lane, b = 128 + op.Rb * 16 + lane;
            int ra = op.Ra, rb = op.Rb;
            int field = op.Rd >> 2;
            comparisonField = field;
            // Ordered operands (no NaN): FCMPU/FCMPO change only the CR field
            // and FPSCR.FPCC; no VXSNAN/VXVC, FX or summary bit can change.
            // A NaN operand takes the complete original sequence out of line.
            int nanOperand = -1, continuation = 0;
            ulong meta = ((ulong)pc << 32) | (ordered ? 1ul << 15 : 0) | ((ulong)(uint)field << 12) |
                ((ulong)(uint)((b - 128) >> 3) << 6) | (uint)((a - 128) >> 3);
            // NaN operand: the shared handler (the result is unordered).
            Action unordered = () =>
            {
                EmitMaterializeFprfForCompare();
                EmitSlowStub(meta, continuation, HandlerFpCompareNaN);
            };
            if (selected)
                Bytes(0x0f, 0x2e, 0xc1);              // ucomiss xmm0,xmm1, already ordered
            else if (!fpRunActive)
            {
                EmitCompareOperands(ra, rb, lane);
                nanOperand = Near(0x8a);                 // jp
            }
            else EmitCompareInRun(a, b, ra, rb, lane, unordered);
            Bytes(0xba); Dword(4);                    // GT
            CmovCrBit(0x42, CrLt);                    // cmovb
            CmovCrBit(0x44, CrEq);                    // cmovz
            StoreCrFieldDl(field);
            // FPCC = the same nibble at bit 12, kept pending like FPRF.
            Bytes(0x89, 0xd0, 0xc1, 0xe0, 12);
            Bytes(0x89); RbxOperand(0, FpccValueOffset);      // mov [rbx+FpccValue],eax
            if (fprfPendingKnown || (fpRunActive && fpRunFprf))
            { Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(3); }
            else { Byte(0x80); RbxOperand(1, FprfPendingOffset); Byte(2); } // or byte [pending],2
            fprfPendingKnown = false;
            fpRunFprf = false;
            if (selected) return true;
            int fastDone = -1, fastNoTrap = -1;
            if (traps)
            {
                Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x900); // MSR.FE0/FE1
                fastDone = Near(0x84);
                Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(0x40000000); // FEX
                fastNoTrap = Near(0x84);
                EmitFault(Gekko.EXC_Program, 0x00100000u, pc, retiredBefore);
            }
            continuation = length;
            if (traps) { Patch(fastDone, continuation); Patch(fastNoTrap, continuation); }
            if (!traps)
            {
                if (nanOperand >= 0) DeferStub(nanOperand, unordered);
                return true;
            }
            Assembly.ICacheEntry full = op;
            DeferStub(nanOperand, () =>
            {
                EmitMaterializeFprfForCompare();
                Bytes(0x44, 0x89, 0x81); Dword(1202 * 4); // save C for the full compare
                EmitFloatingCompareFull(ref full, a, b, ordered, pc, retiredBefore, traps);
                int back = LongJump(); Patch(back, continuation);
            });
            return true;
        }

        // The compare with the guest MXCSR loaded. An infinity or NaN, which may raise a
        // flag, and two operands that are equal only because subnormals count as zero
        // are compared again with the host's. LDMXCSR leaves the result in EFLAGS.
        private void EmitCompareOperands(int ra, int rb, int lane)
        {
            EmitFprXmm(0, ra, lane);
            if (lane == 0) EmitFprOperand(0x66, 0x2e, 0, rb);                             // ucomisd xmm0,FRB
            else { Bytes(0x66, 0x0f, 0x2e, 0x81); Dword(128 + rb * 16 + lane); }
        }
        private void EmitCompareInRun(int a, int b, int ra, int rb, int lane, Action unordered)
        {
            int first = CheckExponent(a), second = a == b ? -1 : CheckExponent(b);
            EmitCompareOperands(ra, rb, lane);
            int equal = Near(0x84);
            int resume = length;
            DeferStub(equal, () =>
            {
                Bytes(0x48, 0x8b, 0x81); Dword(a);
                Bytes(0x48, 0x3b, 0x81); Dword(b);
                Patch(Near(0x84), resume);
                Patch(first, length);
                if (second >= 0) Patch(second, length);
                StmxcsrRbx(MxcsrSavedOffset);
                LdmxcsrRbx(HostMxcsrOffset);
                Bytes(0xf2, 0x0f, 0x10, 0x81); Dword(a);
                Bytes(0x66, 0x0f, 0x2e, 0x81); Dword(b);
                LdmxcsrRbx(MxcsrSavedOffset);
                Patch(Near(0x8b), resume);
                unordered();
            });
        }
        private int CheckExponent(int fpr)
        {
            Bytes(0x8b, 0x81); Dword(fpr + 4);         // mov eax,[FPR.high]
            Bytes(0x01, 0xc0);                         // add eax,eax
            Imm(0x3d, unchecked((int)0xffe00000));
            return Near(0x83);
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
            Bytes(0x44, 0x89, 0xd8);                                  // eax = metadata
            Bytes(0xc1, 0xe8, 12); Bytes(0x83, 0xe0, 7);              // CR field
            Bytes(0x48, 0xf7, 0xd8);                                  // neg rax
            Bytes(0xc6, 0x84, 0x03); Dword(CrFieldOffset(0)); Byte(1); // byte [rbx+rax+field 0] = FU
            Bytes(0x41, 0x81, 0xc8); Dword(0x1000);                   // FPCC = FU
            Bytes(0x44, 0x89, 0x81); Dword(1202 * 4);                 // mov [FPSCR],r8d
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
            Bytes(0xba); Dword(1);                                    // EDX forwards FU to an adjacent branch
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
            StoreCrFieldDl(op.Rd >> 2);
            // FPRF comparison field lives in FPSCR bits 12..15.
            Bytes(0x8b, 0x81); Dword(1202 * 4);
            Imm(0x25, unchecked((int)~0x0000F000u));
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
                Byte(0x80); RbxOperand(7, CrFieldOffset(op.Rd >> 2)); Byte(1);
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
