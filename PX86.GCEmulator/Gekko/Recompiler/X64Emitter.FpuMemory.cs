using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        private void EmitFloatingFault(int fault, uint pc, int retiredBefore, bool program = false) =>
            EmitFault(fault, program ? 0x00080000u : 0, pc, retiredBefore);

        // Most STFS values have a normal exponent and need only the direct
        // bit-field conversion. The emulator's less common small-exponent
        // (subnormal / underflow) paths are preserved verbatim
        // in one native cold section shared by every STFS within the block.
        // This is not a host callback and uses the same source FPR bits.
        private readonly List<int> storeSingleColdEdges = new();
        private void EmitStoreSingleBits(int source)
        {
            Bytes(0x48, 0x8b, 0x81); Dword(128 + source * 16); // mov rax,[FPR]
            // Bias the unsigned magnitude by -1. Both signed zeros wrap
            // above the limit and use the ordinary bit extraction.
            Bytes(0x4c, 0x8d, 0x4c, 0x00, 0xff);        // lea r9,[rax+rax-1]
            Bytes(0x4c, 0x3b, 0x0d); RipConstant(SingleUnderflowLimit);
            int cold = Near(0x82);                      // nonzero exponent < 897
            if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
            {
                // Pack bits 63:62 and 58:29 directly, with no FP rounding.
                Bytes(0xc4, 0xe2, 0xfa, 0xf5, 0x05); RipConstant(SingleExtractMask); // pext rax,rax,[mask]
            }
            else
            {
                Bytes(0x49, 0x89, 0xc2);                   // mov r10,rax
                Bytes(0x49, 0xc1, 0xea, 29);               // shr r10,29
                Bytes(0x41, 0x81, 0xe2); Dword(0x3fffffff); // and r10d,0x3fffffff
                Bytes(0x48, 0xc1, 0xe8, 32);               // shr rax,32
                Bytes(0x25); Dword(unchecked((int)0xc0000000)); // and eax,0xc0000000
                Bytes(0x44, 0x09, 0xd0);                   // or eax,r10d
            }
            int done = length;

            // The rare path keeps RAX (FPR word) and R9 (biased magnitude); the
            // shared handler returns through ColdContinuation with EAX.
            DeferStub(cold, () =>
            {
                Bytes(0x4c, 0x8d, 0x15); int resume = length; Dword(0); Patch(resume, done);
                Bytes(0x4c, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
                JumpToHandler(HandlerStoreSingle);
            });
        }

        public void FinishColdStoreSingleCode() { }
        private void EmitStoreSingleHandler()
        {

            Bytes(0x49, 0xff, 0xc1);                   // undo the magnitude bias
            Bytes(0x49, 0xc1, 0xe9, 53);               // r9d = exponent
            Bytes(0x41, 0x81, 0xf9); Dword(874);
            int tiny = Near(0x82);
            Bytes(0x49, 0x89, 0xc2);
            Bytes(0x49, 0xc1, 0xe2, 12);
            Bytes(0x49, 0xc1, 0xea, 33);
            Bytes(0x41, 0x81, 0xca); Dword(unchecked((int)0x80000000));
            Bytes(0xb9); Dword(905);
            Bytes(0x44, 0x29, 0xc9);
            Bytes(0x41, 0xd3, 0xea);
            Bytes(0x49, 0x89, 0xc3);
            Bytes(0x49, 0xc1, 0xeb, 32);
            Bytes(0x41, 0x81, 0xe3); Dword(unchecked((int)0x80000000));
            Bytes(0x45, 0x09, 0xda);
            Bytes(0x44, 0x89, 0xd0);
            int converted = LongJump();
            Patch(tiny, length);
            Bytes(0x49, 0x89, 0xc2);
            Bytes(0x49, 0xc1, 0xea, 32);
            Bytes(0x41, 0x81, 0xe2); Dword(unchecked((int)0x80000000));
            Bytes(0x44, 0x89, 0xd0);
            Patch(converted, length);
            RestoreRegisterBank(); // the underflow path uses ECX as a shift count
            Bytes(0x4c, 0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            Bytes(0x41, 0xff, 0xe2);                  // jmp r10: resume same STFS
        }

        // NaN/infinity payload expansion is uncommon for LFS. The normal
        // IEEE conversion remains inline and unchanged; only this existing
        // exceptional path is shared within a compiled block. The original
        // EA in R8D survives for update-form loads, R9D supplies the target
        // FPR byte offset, and R10 is the direct native continuation.
        private readonly List<int> loadSingleColdEdges = new();
        public void FinishColdLoadSingleCode() { }
        // PSE: ps1 = ps0 as well (the inline HID2.PSE copy of the fast path).
        private void EmitLoadSingleHandler(bool pse)
        {
            Bytes(0x41, 0x89, 0xc3);       // mov r11d,eax: original single bits
            Bytes(0x41, 0x81, 0xe3); Dword(unchecked((int)0x80000000));
            Bytes(0x49, 0xc1, 0xe3, 32);  // shl r11,32: sign bit
            Bytes(0x89, 0xc2);           // mov edx,eax
            Bytes(0x81, 0xe2); Dword(0x7fffff);
            Bytes(0x48, 0xc1, 0xe2, 29); // shl rdx,29: mantissa
            Bytes(0x49, 0x09, 0xd3);     // or r11,rdx
            Bytes(0x48, 0xb8); Qword(unchecked((long)0x7ff0000000000000UL));
            Bytes(0x49, 0x09, 0xc3);     // or r11,rax: double exponent
            Bytes(0x4e, 0x89, 0x1c, 0x09); // mov [rcx+r9],r11
            if (pse) { Bytes(0x4e, 0x89, 0x5c, 0x09, 0x08); } // mov [rcx+r9+8],r11
            Bytes(0x41, 0xff, 0xe2);     // jmp r10: native LFS continuation
        }

        private bool EmitFloatingMemory(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool store, update, indexed;
            int bits;
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_LFS: bits = 32; store = update = indexed = false; break;
                case Assembly.OpIndexes.ASM_LFSU: bits = 32; store = false; update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_LFSX: bits = 32; store = update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LFSUX: bits = 32; store = false; update = indexed = true; break;
                case Assembly.OpIndexes.ASM_LFD: bits = 64; store = update = indexed = false; break;
                case Assembly.OpIndexes.ASM_LFDU: bits = 64; store = false; update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_LFDX: bits = 64; store = update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LFDUX: bits = 64; store = false; update = indexed = true; break;
                case Assembly.OpIndexes.ASM_STFS: bits = 32; store = true; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_STFSU: bits = 32; store = update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_STFSX: bits = 32; store = true; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_STFSUX: bits = 32; store = update = indexed = true; break;
                case Assembly.OpIndexes.ASM_STFD: bits = 64; store = true; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_STFDU: bits = 64; store = update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_STFDX: bits = 64; store = true; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_STFDUX: bits = 64; store = update = indexed = true; break;
                case Assembly.OpIndexes.ASM_STFIWX: bits = -32; store = true; update = false; indexed = true; break;
                default: return false;
            }

            // Preserve FPU-unavailable fault priority over invalid update forms.
            EmitFpUnitEnabled(pc, retiredBefore);
            if (update && op.Ra == 0)
            {
                EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true);
                return true;
            }
            if (!store && bits == 32) EmitPseGuard(pc, retiredBefore);
            // STFS: EAX = architected single conversion of FRS (no MXCSR).
            if (store && bits == 32)
            {
                if (singleStoreFpr == op.Rd && singleStorePc == pc)
                    Bytes(0x66, 0x0f, 0x7e, 0xd8); // movd eax,xmm3
                else EmitStoreSingleBits(op.Rd);
            }
            bool knownAddress = (op.Ra == 0 || (constantGprs & (1u << op.Ra)) != 0) &&
                (!indexed || (constantGprs & (1u << op.Rb)) != 0);
            uint address = unchecked((op.Ra == 0 ? 0 : constantValues[op.Ra]) +
                (indexed ? constantValues[op.Rb] : (uint)op.Displacement));
            EmitEffectiveAddress(op.Ra, op.Rb, op.Displacement, indexed);
            if (store && bits == 32 && !update && knownAddress && IsGatherPort(address, 4))
            {
                // STFS to the GX write gather port: EAX = the single, appended inline.
                List<int> fifoSlow = EmitGatherPortChecks(address, 4);
                Bytes(0x41, 0x89, 0xc0); Bytes(0x41, 0x0f, 0xc8);   // r8d = bswap(single)
                Bytes(0x45, 0x89, 0x01);                             // mov [r9],r8d
                Bytes(0x41, 0x83, 0x02, 4);                          // count += 4
                deferredMemory.Add((fifoSlow[0], fifoSlow[1], fifoSlow[2],
                    SlowMetadata(pc, retiredBefore, bits, op.Rd, store, update, op.Ra), length, HandlerFloatingMemory, -1));
                return true;
            }
            if (update) Bytes(0x41, 0x89, 0xd0); // r8d = original EA
            int unaligned = -1;
            if (!knownAddress || (address & 3) != 0)
            {
                Bytes(0xf6, 0xc2, 3);            // test dl,3: word alignment
                unaligned = Near(0x85);
            }
            int crossesPage = -1;
            if (bits == 64 && (!knownAddress || (address & 4095u) == 4092u))
            {
                // A double crossing a page takes the bus' second-page
                // semantics. (Stores reach this path only while no
                // reservation is held: the store map is otherwise invalid.)
                Bytes(0x89, 0xd0);
                Bytes(0x25); Dword(0xfff); Bytes(0x3d); Dword(0xffc);
                crossesPage = Near(0x84);
            }
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            int constantMap = knownAddress ? (int)(address >> 12) * 32 : -1;
            if (knownAddress)
            {
                Bytes(0x4d, 0x8b, store ? (byte)0x96 : (byte)0x95); Dword(constantMap + (store ? 12 : 4));
                Bytes(0x45, 0x39, store ? (byte)0xbe : (byte)0xbd); Dword(constantMap + 24);
            }
            else
            {
                PageIndexR9();
                Bytes(0x4f, 0x8b, 0x54, mapSib, store ? (byte)0x0c : (byte)0x04); // backing / host bias
                Bytes(0x47, 0x39, 0x7c, mapSib, 24);
            }
            // Exact map tag is still checked on every access, including
            // compiled code, reservation, device and translation changes.
            int tagMiss = Near(0x85);
            // Loads address [host bias + EA]; stores need the backing offset.
            if (!store) { }
            else if (knownAddress)
            {
                Bytes(0x41, 0x2b, store ? (byte)0x96 : (byte)0x95); Dword(constantMap);
            }
            else Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);
            int fpr = 128 + op.Rd * 16;
            int done, kept = -1, target = op.Rd;
            if (!store)
            {
                if (bits == 64)
                {
                    Bytes(0x49, 0x8b, 0x04, 0x12); // mov rax,[r10+rdx]
                    Bytes(0x48, 0xc1, 0xc0, 32);   // rol rax,32 (PowerPC word order)
                    Bytes(0x48, 0x89, 0x81); Dword(fpr);
                    kept = KeepFprRax(op.Rd);
                }
                else
                {
                    Bytes(0x41, 0x8b, 0x04, 0x12); // mov eax,[r10+rdx]
                    // r11d = (exponent + 1) mod 256 at bits 31..24, fraction
                    // below: exponent 255 gives < 2^24, exponent 0 < 2^25.
                    Bytes(0x44, 0x8d, 0x9c, 0x00); Dword(0x01000000); // lea r11d,[rax+rax+2^24]
                    // Inside an FP run the guest MXCSR may hold DAZ: a zero
                    // exponent leaves the inline conversion too (zero converts
                    // natively; a subnormal converts with the host MXCSR).
                    Bytes(0x41, 0x81, 0xfb); Dword(fpRunActive ? 0x02000000 : 0x01000000);
                    int special = Near(0x82);       // jb
                    int convertAt = length;
                    Bytes(0x66, 0x0f, 0x6e, 0xc0); // movd xmm0,eax
                    Bytes(0xf3, 0x0f, 0x5a, 0xc0); // cvtss2sd xmm0,xmm0
                    int storeAt = length;
                    bool pse = JITx86_Gekko.PseAssumed;
                    // PSE replicates ps0 into ps1. Store the complete FPR so
                    // the next paired load can forward from a single write.
                    if (pse)
                    {
                        Bytes(0x66, 0x0f, 0x14, 0xc0);                 // unpcklpd xmm0,xmm0
                        Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr);     // movupd [FPR],xmm0
                    }
                    else { Bytes(0x66, 0x0f, 0xd6, 0x81); Dword(fpr); }
                    int host = kept = KeepFpr(0, target, pse);
                    int resumeAt = length;
                    int nanOrInfinity = special;
                    if (fpRunActive)
                    {
                        int zeroExponent = special;
                        nanOrInfinity = -1;
                        DeferStub(zeroExponent, () =>
                        {
                            Bytes(0x41, 0x81, 0xfb); Dword(0x01000000);
                            int nanStub = Near(0x82);           // exponent 255
                            DeferStub(nanStub, () => EmitLoadSingleSpecial(fpr, pse, resumeAt, host, target));
                            Bytes(0xa9); Dword(0x007fffff);     // test eax,mantissa
                            int zero = Near(0x84); Patch(zero, convertAt);
                            StmxcsrRbx(MxcsrScratchOffset);
                            LdmxcsrRbx(HostMxcsrOffset);
                            Bytes(0x66, 0x0f, 0x6e, 0xc0);
                            Bytes(0xf3, 0x0f, 0x5a, 0xc0);
                            LdmxcsrRbx(MxcsrScratchOffset);
                            int back = LongJump(); Patch(back, storeAt);
                        });
                    }
                    if (nanOrInfinity >= 0)
                        DeferStub(nanOrInfinity, () => EmitLoadSingleSpecial(fpr, pse, resumeAt, host, target));
                }
            }
            else
            {
                if (bits == 64)
                {
                    Bytes(0x48, 0x8b, 0x81); Dword(fpr);
                    Bytes(0x48, 0xc1, 0xc0, 32);
                    Bytes(0x49, 0x89, 0x04, 0x12); // mov [r10+rdx],rax
                }
                else
                {
                    if (bits != 32) { Bytes(0x8b, 0x81); Dword(fpr); } // STFIWX: low word
                    Bytes(0x41, 0x89, 0x04, 0x12);
                }
                EmitGxStamp();
            }
            if (update) StoreR8dAsRegister(op.Ra);
            done = length;
            // Bus/MMU: unaligned, unmapped, device or code page, protected
            // (EDX = EA on every edge): the shared handler.
            ulong metadata = SlowMetadata(pc, retiredBefore, bits, op.Rd, store, update, op.Ra);
            deferredMemory.Add((unaligned, crossesPage, tagMiss, metadata, done, HandlerFloatingMemory, kept < 0 ? -1 : kept << 8 | target));
            return true;
        }

        // Exact NaN/infinity expansion of a loaded single (shared handler).
        private void EmitLoadSingleSpecial(int fpr, bool pse, int resumeAt, int host, int target)
        {
            Bytes(0x41, 0xb9); Dword(fpr);   // r9d = target FPR offset
            Bytes(0x4c, 0x8d, 0x15); int lfsResume = length; Dword(0);
            JumpToHandler(pse ? HandlerLoadSinglePse : HandlerLoadSingle);
            if (host < 0) { Patch(lfsResume, resumeAt); return; }
            Patch(lfsResume, length);
            ReloadHostFpr(host, target);
            Patch(LongJump(), resumeAt);
        }
    }
}
