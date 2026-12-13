using System;
using System.Collections.Generic;
using System.Runtime.Intrinsics.X86;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        private void EmitFprXmm(int xmm, int reg, int lane = 0)
        {
            // movsd xmm,[rcx+FPR] (all arithmetic operands are fetched before a write).
            Bytes(0xf2, 0x0f, 0x10, (byte)(0x81 | (xmm << 3)));
            Dword(128 + reg * 16 + lane);
        }

        private void EmitXmmFpr(int xmm, int reg, int lane = 0)
        {
            Bytes(0xf2, 0x0f, 0x11, (byte)(0x81 | (xmm << 3)));
            Dword(128 + reg * 16 + lane);
        }

        private bool pairedSectionEnabled;
        private void InvalidatePairedSection() { pairedSectionEnabled = false; pseSectionChecked = false; psqProven = 0; }
        // HID2 bits (PSE/LSQE) already tested set in this CFG section by a PSQ op.
        private uint psqProven;

        // MSR.FP cannot change inside one straight-line CFG section: RFI and
        // any MTMSR other than an EE-only write transfer control through the
        // hardware boundary. The FIRST
        // FP instruction keeps the exact fault PC and retired prefix; later
        // FP instructions in the same section reuse the established guard.
        private bool fpSectionEnabled;
        // The section-constant facts established so far (MSR.FP, HID2 PSE and
        // LSQE, MSR.FE0/FE1 clear, the PSE assumption). A section whose only
        // entry is the fall-through from the end of another section holds
        // all of them on entry (none of them changes without ending a
        // section or invalidating them in place).
        internal (bool Fp, bool Paired, bool Pse, uint Psq, bool Fe) SectionProofs =>
            (fpSectionEnabled, pairedSectionEnabled, pseSectionChecked, psqProven, feGuarded);
        internal void InheritSectionProofs((bool Fp, bool Paired, bool Pse, uint Psq, bool Fe) proofs)
        {
            (fpSectionEnabled, pairedSectionEnabled, pseSectionChecked, psqProven, feGuarded) = proofs;
        }
        public void BeginCfgSection()
        {
            pairedStoreFpr = -1;
            constantGprs = 0;
            fpSectionEnabled = false;
            pairedSectionEnabled = false;
            pseSectionChecked = false;
            psqProven = 0;
            feGuarded = false;
            fprfPendingKnown = false;
            ForgetFpRun();
        }
        private void EmitFpUnitEnabled(uint pc, int retiredBefore)
        {
            if (fpSectionEnabled) return;
            Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x2000);
            int disabled = Near(0x84);                     // the fault is out of line
            DeferStub(disabled, () => EmitExceptionEntry(Gekko.EXC_FPUUnavailable, pc, pc, retiredBefore));
            fpSectionEnabled = true;
        }

        // HID2.PSE is a CPU special register. It cannot change except through
        // an emitted MTSPR/HW boundary; the native SPR writer invalidates this
        // compile-time guard immediately. Each CFG entry independently checks.
        private void EmitFpAccess(uint pc, int retiredBefore, bool paired)
        {
            EmitFpUnitEnabled(pc, retiredBefore);
            if (!paired || pairedSectionEnabled) return;
            Bytes(0xf7, 0x81); Dword((160 + 920) * 4); Dword(0x20000000);
            int noPs = Near(0x84);                         // the fault is out of line
            DeferStub(noPs, () => EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true));
            pairedSectionEnabled = true;
        }

        private void EmitFpMath(byte opcode, int xmmTarget, int xmmSource)
        {
            Bytes(0xf2, 0x0f, opcode, (byte)(0xc0 | (xmmTarget << 3) | xmmSource));
        }

        private void EmitNegateXmm(int xmm)
        {
            // movq r10,xmm; btc r10,63; movq xmm,r10. Preserve NaN payload.
            Bytes(0x66, 0x49, 0x0f, 0x7e, (byte)(0xc2 | (xmm << 3))); // movq r10,xmm
            Bytes(0x49, 0x0f, 0xba, 0xfa, 63);
            Bytes(0x66, 0x49, 0x0f, 0x6e, (byte)(0xc2 | (xmm << 3))); // movq xmm,r10
        }

        private void EmitRoundToSingle(int xmm)
        {
            // XMM3 is scratch; paired operations retain lane0 in XMM4.
            // cvtsd2ss xmm3,xmmN; cvtss2sd xmmN,xmm3
            Bytes(0xf2, 0x0f, 0x5a, (byte)(0xd8 | xmm));
            Bytes(0xf3, 0x0f, 0x5a, (byte)(0xc0 | (xmm << 3) | 3));
        }

        private void EmitFpFma(int dest, int addend, int multiplicand, bool subtract, bool negated)
        {
            // The FMA3 fast path preserves PowerPC's one-rounding fused semantics.
            // When FMA is absent the x64 baseline still executes native arithmetic.
            if (Fma.IsSupported)
            {
                // vfmadd231sd xmm(dest),xmm(multiplicand),xmm(addend) computes
                // dest += multiplicand * addend. Rearrange dest to the addend.
                // Use VEX.128.F2.0F38.W1 opcode B9 (vfmadd231sd).
                // XMM register fields: dest=0, multiplier=1, source=2.
                // For the current caller dest is xmm0, addend is xmm1, multiplier xmm2.
                if (subtract) EmitNegateXmm(addend);
                // Swap xmm0,xmm1 so dest receives addend and operands are a,c.
                Bytes(0x66, 0x0f, 0x28, 0xd9); // movapd xmm3,xmm1
                Bytes(0x66, 0x0f, 0x28, 0xc8); // movapd xmm1,xmm0
                Bytes(0x66, 0x0f, 0x28, 0xc3); // movapd xmm0,xmm3
                Bytes(0xc4, 0xe2, 0xf1, 0xb9, 0xc2); // vfmadd231sd xmm0,xmm1,xmm2
            }
            else
            {
                EmitFpMath(0x59, dest, multiplicand);
                if (subtract) EmitFpMath(0x5c, dest, addend);
                else EmitFpMath(0x58, dest, addend);
            }
            if (negated) EmitNegateXmm(dest);
        }

        // Save host MXCSR, select the guest FPSCR rounding direction, and clear
        // host sticky flags so the generated operation's exceptions are isolated.
        private void EmitFpBeginStatus()
        {
            Bytes(0x0f, 0xae, 0x1c, 0x24);           // stmxcsr [rsp]
            Bytes(0x8b, 0x04, 0x24);                 // mov eax,[rsp]
            Bytes(0x25); Dword(unchecked((int)~0xE07Fu)); // clear RC, sticky, DAZ, FTZ
            // FPSCR.RN 0/1/2/3 maps to MXCSR.RC 0/3/2/1.
            // (-RN)&3 gives the exact mapping without three comparisons,
            // conditional jumps, and separately emitted immediate OR paths.
            Bytes(0x8b, 0x91); Dword(1202 * 4); // mov edx,[FPSCR]
            Bytes(0xf7, 0xda);                    // neg edx
            Bytes(0x83, 0xe2, 3);                 // and edx,3
            Bytes(0xc1, 0xe2, 13);                // shl edx,13
            Bytes(0x09, 0xd0);                    // or eax,edx
            Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(4); // FPSCR.NI
            int ieee = Near(0x84);
            Bytes(0x0d); Dword(0x8040); // MXCSR.DAZ | MXCSR.FTZ
            Patch(ieee, length);
            Bytes(0x89, 0x44, 0x24, 4);             // mov [rsp+4],eax
            Bytes(0x0f, 0xae, 0x54, 0x24, 4);       // ldmxcsr [rsp+4]
        }

        // Normal FP arithmetic raises no host exception bits. Keep its guest
        // FPSCR unchanged in that case (FPRF is recorded by the following
        // operation-specific classifier). A single shared native cold section
        // merges raised MXCSR flags for all arithmetic/paired operations in
        // the block. No helper, interpreter, or managed callback is involved.
        private readonly List<int> fpStatusColdEdges = new();
        private void EmitFpEndStatus(int sourceRegister = 0)
        {
            Bytes(0x0f, 0xae, 0x5c, 0x24, 4);       // stmxcsr [rsp+4]
            Bytes(0x0f, 0xae, 0x14, 0x24);           // ldmxcsr [rsp]
            Bytes(0x8b, 0x54, 0x24, 4);             // mov edx,[rsp+4]
            Bytes(0x83, 0xe2, 0x3f);                // isolate raised exception flags
            Bytes(0x85, 0xd2);                      // test edx,edx
            int noNewFlags = Near(0x84);            // ordinary native path
            Bytes(0x4c, 0x8d, 0x15); int resume = length; Dword(0); // lea r10,[rip+resume]
            Bytes(0x4c, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            JumpToHandler(HandlerFpStatus);
            Patch(resume, length);
            Patch(noNewFlags, length);
        }

        // These are the original FPSCR flag equations, unchanged. All cold
        // entries arrive with EDX holding the isolated MXCSR exception flags.
        private void EmitFpExceptionMerge()
        {
            Bytes(0x45, 0x31, 0xc9);                // xor r9d,r9d
            // x86 MXCSR flags: invalid=1, div0=4, overflow=8, underflow=16, precision=32.
            int[] bits = { 1, 4, 8, 16, 32 };
            uint[] masks = { 0x00800000u, 0x04000000u, 0x10000000u, 0x08000000u, 0x02000000u };
            for (int i = 0; i < bits.Length; i++)
            {
                Bytes(0xf7, 0xc2); Dword(bits[i]);
                int skip = Near(0x84);
                Bytes(0x41, 0x81, 0xc9); Dword(unchecked((int)masks[i]));
                Patch(skip, length);
            }
            LoadEax(1202);
            Bytes(0x41, 0x89, 0xc2);                // mov r10d,eax
            Bytes(0x41, 0xf7, 0xd2);                // not r10d
            Bytes(0x45, 0x21, 0xca);                // and r10d,r9d
            Bytes(0x45, 0x85, 0xd2);
            int noNew = Near(0x84);
            Imm(0x0d, unchecked((int)0x80000000)); // FX
            Patch(noNew, length);
            Bytes(0x44, 0x09, 0xc8);
            EmitUpdateFpscrSummary();
            StoreEax(1202);
        }

        public void FinishColdFpStatusCode() { }
        private void EmitFpStatusHandler()
        {
            EmitFpExceptionMerge();
            Bytes(0x4c, 0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation); // r10=resume
            Bytes(0x41, 0xff, 0xe2); // jmp r10: return to native guest operation
        }

        // Classify ordinary finite normal results on the path actually executed.
        // Exceptional results (zero, subnormal, infinity, NaN) share a single
        // native classifier per compiled block. This saves emitted *and executed*
        // instructions for all scalar and paired arithmetic instructions while
        // preserving the full Gekko FPRF classification, including NaN payloads.
        private readonly List<int> fpClassColdEdges = new();
        private void EmitFpClassify(int xmm)
        {
            Bytes(0x66, 0x49, 0x0f, 0x7e, (byte)(0xc2 | (xmm << 3))); // movq r10,xmm
            EmitFpClassifyBits();
        }

        // Only emitted if at least one native result classifier can encounter
        // an exceptional value. R9 must remain unchanged until the final jump:
        // it points directly to the original PPC instruction's continuation.
        public void FinishColdFpClassification() { }
        private void EmitFpClassHandler()
        {
            // R10 = the value, R9 = continuation (EDX = class there).
            Bytes(0x4d, 0x89, 0xd3);              // mov r11,r10
            Bytes(0x49, 0x0f, 0xba, 0xf3, 63);   // btr r11,63: abs bits
            Bytes(0xba); Dword(4);                // edx = positive normal
            Bytes(0x41, 0xb8); Dword(4);         // r8d = negative sign delta
            Bytes(0x48, 0xb8); Qword(unchecked((long)0x0010000000000000UL));
            Bytes(0x49, 0x39, 0xc3);             // cmp r11,min normal
            Bytes(0xb8); Dword(20);              // positive subnormal
            Bytes(0x0f, 0x42, 0xd0);            // cmovb edx,eax
            Bytes(0x4d, 0x85, 0xdb);             // test r11,r11
            Bytes(0xb8); Dword(2);               // positive zero
            Bytes(0x0f, 0x44, 0xd0);            // cmovz edx,eax
            Bytes(0xb8); Dword(16);              // negative zero sign delta
            Bytes(0x44, 0x0f, 0x44, 0xc0);      // cmovz r8d,eax
            Bytes(0x48, 0xb8); Qword(unchecked((long)0x7ff0000000000000UL));
            Bytes(0x49, 0x39, 0xc3);             // cmp r11,+infinity
            Bytes(0xb8); Dword(5);               // positive infinity
            Bytes(0x0f, 0x44, 0xd0);            // cmovz edx,eax
            Bytes(0xb8); Dword(17);              // NaN
            Bytes(0x0f, 0x47, 0xd0);            // cmova edx,eax
            Bytes(0xb8); Dword(0);               // NaN has no sign delta
            Bytes(0x44, 0x0f, 0x47, 0xc0);      // cmova r8d,eax
            Bytes(0x49, 0x0f, 0xba, 0xe2, 63); // bt r10,63: original sign
            Bytes(0x19, 0xc0);                   // sbb eax,eax
            Bytes(0x44, 0x21, 0xc0);            // and eax,r8d
            Bytes(0x01, 0xc2);                   // add edx,eax
            Bytes(0x41, 0xff, 0xe1);            // jmp r9, same PPC instruction
        }

        private void EmitFpEnabledException(uint pc, int retiredBefore)
        {
            Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(0x40000000);
            int noTrap = Near(0x84);
            Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x900);
            int noMSR = Near(0x84);
            EmitFault(Gekko.EXC_Program, 0x00100000u, pc, retiredBefore);
            Patch(noTrap, length); Patch(noMSR, length);
        }

        private void EmitFpPostResult(int target, bool single, bool paired)
        {
            if (single && pseSectionChecked && JITx86_Gekko.PseAssumed)
            {
                // PSE duplicates this single result. One full-width store
                // also lets a following paired load forward from the write.
                Bytes(0x66, 0x0f, 0x14, 0xc0); // unpcklpd xmm0,xmm0
                Bytes(0x66, 0x0f, 0x11, 0x81); Dword(128 + target * 16); // movupd [FPR],xmm0
            }
            else
            {
                EmitXmmFpr(0, target);
                if (single && !pseSectionChecked)
                {
                    // Without a section guard, preserve the runtime PSE test.
                    Bytes(0xf7, 0x81); Dword((160 + 920) * 4); Dword(0x20000000);
                    int noPair = Near(0x84);
                    EmitXmmFpr(0, target, 8);
                    Patch(noPair, length);
                }
            }
        }

        private bool EmitFpArithmetic(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool single = false, fused = false, negate = false, subtract = false;
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_FADD: case Assembly.OpIndexes.ASM_FADDS: break;
                case Assembly.OpIndexes.ASM_FSUB: case Assembly.OpIndexes.ASM_FSUBS: break;
                case Assembly.OpIndexes.ASM_FMUL: case Assembly.OpIndexes.ASM_FMULS: break;
                case Assembly.OpIndexes.ASM_FDIV: case Assembly.OpIndexes.ASM_FDIVS: break;
                case Assembly.OpIndexes.ASM_FMADD: case Assembly.OpIndexes.ASM_FMADDS:
                case Assembly.OpIndexes.ASM_FMSUB: case Assembly.OpIndexes.ASM_FMSUBS:
                case Assembly.OpIndexes.ASM_FNMADD: case Assembly.OpIndexes.ASM_FNMADDS:
                case Assembly.OpIndexes.ASM_FNMSUB: case Assembly.OpIndexes.ASM_FNMSUBS:
                    fused = true; break;
                case Assembly.OpIndexes.ASM_FRSP:
                case Assembly.OpIndexes.ASM_FRES:
                case Assembly.OpIndexes.ASM_FRSQRTE:
                case Assembly.OpIndexes.ASM_FSEL:
                case Assembly.OpIndexes.ASM_FSQRT:
                case Assembly.OpIndexes.ASM_FSQRTS:
                    break;
                default: return false;
            }
            EmitFpAccess(pc, retiredBefore, false);
            if (op.Index is Assembly.OpIndexes.ASM_FSQRT or Assembly.OpIndexes.ASM_FSQRTS)
            {
                // The Gekko scalar square-root encodings are architecturally
                // unavailable; this is the guest Program exception, not JIT -2.
                EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true);
                return true;
            }
            single = op.Index is Assembly.OpIndexes.ASM_FADDS or Assembly.OpIndexes.ASM_FSUBS or
                Assembly.OpIndexes.ASM_FMULS or Assembly.OpIndexes.ASM_FDIVS or
                Assembly.OpIndexes.ASM_FMADDS or Assembly.OpIndexes.ASM_FMSUBS or
                Assembly.OpIndexes.ASM_FNMADDS or Assembly.OpIndexes.ASM_FNMSUBS or
                Assembly.OpIndexes.ASM_FRES or Assembly.OpIndexes.ASM_FRSP;
            if (single) EmitPseGuard(pc, retiredBefore);
            BeginFpRun(pc, retiredBefore);
            if (op.Index is Assembly.OpIndexes.ASM_FADD or Assembly.OpIndexes.ASM_FADDS or
                Assembly.OpIndexes.ASM_FSUB or Assembly.OpIndexes.ASM_FSUBS or
                Assembly.OpIndexes.ASM_FMUL or Assembly.OpIndexes.ASM_FMULS or
                Assembly.OpIndexes.ASM_FDIV or Assembly.OpIndexes.ASM_FDIVS or
                Assembly.OpIndexes.ASM_FRSP)
            {
                // SSE2 memory operands straight from the register file.
                int a = 128 + op.Ra * 16, b = 128 + op.Rb * 16, c = 128 + op.FC * 16;
                switch (op.Index)
                {
                    case Assembly.OpIndexes.ASM_FADD: case Assembly.OpIndexes.ASM_FADDS:
                        EmitFprXmm(0, op.Ra); Bytes(0xf2, 0x0f, 0x58, 0x81); Dword(b); break;
                    case Assembly.OpIndexes.ASM_FSUB: case Assembly.OpIndexes.ASM_FSUBS:
                        EmitFprXmm(0, op.Ra); Bytes(0xf2, 0x0f, 0x5c, 0x81); Dword(b); break;
                    case Assembly.OpIndexes.ASM_FMUL: case Assembly.OpIndexes.ASM_FMULS:
                        EmitFprXmm(0, op.Ra); Bytes(0xf2, 0x0f, 0x59, 0x81); Dword(c); break;
                    case Assembly.OpIndexes.ASM_FDIV: case Assembly.OpIndexes.ASM_FDIVS:
                        EmitFprXmm(0, op.Ra); Bytes(0xf2, 0x0f, 0x5e, 0x81); Dword(b); break;
                    case Assembly.OpIndexes.ASM_FRSP:
                        EmitFprXmm(0, op.Rb); break;
                }
                if (single) EmitRoundToSingle(0);
                StashFprf(0);
                EmitFpEnabledExceptionInRun(pc, retiredBefore);
                EmitFpPostResult(op.Rd, single, false);
                if (op.Record != 0)
                {
                    EndFpRun();
                    EmitRecordCr1FromFpscr();
                }
                return true;
            }
            EmitFprXmm(0, op.Ra);
            EmitFprXmm(1, op.Rb);
            EmitFprXmm(2, op.FC);
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_FADD: case Assembly.OpIndexes.ASM_FADDS:
                    EmitFpMath(0x58, 0, 1); break;
                case Assembly.OpIndexes.ASM_FSUB: case Assembly.OpIndexes.ASM_FSUBS:
                    EmitFpMath(0x5c, 0, 1); break;
                case Assembly.OpIndexes.ASM_FMUL: case Assembly.OpIndexes.ASM_FMULS:
                    EmitFpMath(0x59, 0, 2); break;
                case Assembly.OpIndexes.ASM_FDIV: case Assembly.OpIndexes.ASM_FDIVS:
                    EmitFpMath(0x5e, 0, 1); break;
                case Assembly.OpIndexes.ASM_FRSP:
                    // Rounding is performed below.
                    Bytes(0x66, 0x0f, 0x28, 0xc1); break; // movapd xmm0,xmm1
                case Assembly.OpIndexes.ASM_FRES:
                    // reciprocal estimate: float(1.0 / source) with full x64 division.
                    Bytes(0x66, 0x0f, 0xef, 0xc0); // pxor xmm0,xmm0
                    Bytes(0x41, 0xb9); Dword(0x3ff00000);
                    Bytes(0x66, 0x49, 0x0f, 0x6e, 0xc1); // movq xmm0,r9
                    Bytes(0x66, 0x0f, 0x73, 0xf0, 0x20); // psllq xmm0,32
                    EmitFpMath(0x5e, 0, 1);
                    break;
                case Assembly.OpIndexes.ASM_FRSQRTE:
                    Bytes(0xf2, 0x0f, 0x51, 0xc1); // sqrtsd xmm0,xmm1
                    Bytes(0x41, 0xb9); Dword(0x3ff00000);
                    Bytes(0x66, 0x49, 0x0f, 0x6e, 0xc9); // movq xmm1,r9
                    Bytes(0x66, 0x0f, 0x73, 0xf1, 0x20); // psllq xmm1,32
                    // xmm1=1.0; xmm0=sqrt(source). Divide xmm1/xmm0.
                    EmitFpMath(0x5e, 1, 0);
                    Bytes(0x66, 0x0f, 0x28, 0xc1);
                    break;
                case Assembly.OpIndexes.ASM_FSEL:
                    // Select FC for A>=0, else B; NaN selects B.
                    Bytes(0x66, 0x0f, 0x57, 0xdb); // xorpd xmm3,xmm3
                    Bytes(0x66, 0x0f, 0x2e, 0xc3); // ucomisd xmm0,xmm3
                    int chooseB = Near(0x82), unordered = Near(0x8a);
                    Bytes(0x66, 0x0f, 0x28, 0xc2); // movapd xmm0,xmm2
                    int chosen = LongJump();
                    Patch(chooseB, length); Patch(unordered, length);
                    Bytes(0x66, 0x0f, 0x28, 0xc1);
                    Patch(chosen, length);
                    break;
                default:
                    negate = op.Index is Assembly.OpIndexes.ASM_FNMADD or Assembly.OpIndexes.ASM_FNMADDS or
                        Assembly.OpIndexes.ASM_FNMSUB or Assembly.OpIndexes.ASM_FNMSUBS;
                    subtract = op.Index is Assembly.OpIndexes.ASM_FMSUB or Assembly.OpIndexes.ASM_FMSUBS or
                        Assembly.OpIndexes.ASM_FNMSUB or Assembly.OpIndexes.ASM_FNMSUBS;
                    if (fused) EmitFpFma(0, 1, 2, subtract, negate);
                    break;
            }
            if (single) EmitRoundToSingle(0);
            if (op.Index is not Assembly.OpIndexes.ASM_FSEL)
                StashFprf(0);
            EmitFpEnabledExceptionInRun(pc, retiredBefore);
            EmitFpPostResult(op.Rd, single, false);
            if (op.Record != 0)
            {
                EndFpRun();
                EmitRecordCr1FromFpscr();
            }
            return true;
        }
    }
}
