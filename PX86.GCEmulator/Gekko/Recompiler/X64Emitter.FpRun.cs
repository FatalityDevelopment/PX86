using System;
using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    // FP runs. Guest FP arithmetic needs the FPSCR rounding mode (RN, NI) in
    // MXCSR and the MXCSR exception flags it raises. FPSCR's exception bits are
    // sticky and FX records any 0->1 transition of them, so OR-ing the flags of
    // N operations and merging once gives exactly the FPSCR that merging after
    // each operation gives. FPRF is a function of the last FPRF-setting result
    // only. A run therefore loads the guest MXCSR once, executes its operations
    // with no MXCSR access, and at its end merges the accumulated flags.
    //
    // FPRF is merged lazily: the last FPRF-setting result stays stashed
    // (FprfValue, FprfPending = 1) across runs, sections and blocks, and a
    // later result simply replaces it. Only what reads FPSCR.FPRF or writes
    // part of it (FP compares, MFFS/MCRFS/MTFS*) and the chain's slice exit
    // classify it into FPSCR first (EmitMaterializeFprf). Nothing else in the
    // JIT or its callbacks reads or writes those bits.
    //
    // Run invariants:
    //  * Runs can cross branches and block links. A single fall-through
    //    retains the known mode. At a join the runtime FpRun byte decides
    //    whether the run is open. The chain closes it before a host exit.
    //  * Every call from emitted code into managed code goes through CallHost,
    //    which runs the callee with the host MXCSR and restores the run's MXCSR
    //    (mode and accumulated flags) afterwards.
    //  * Code inside a run never raises MXCSR flags that the per-op design did
    //    not merge: converting loads divert NaN/infinity/zero-exponent values to
    //    a host-mode conversion, and the operations that read or write FPSCR, or
    //    convert with host rounding (FCTIW, PSQ_ST, MFFS/MTFS*), end the run
    //    first. FCMP and FCTIWZ send the operands that could out of line.
    public sealed unsafe partial class X64Emitter
    {
        private static int StateOffset(Func<nint, nint> field)
        {
            Gekko.RuntimeState s = default;
            nint root = (nint)(&s);
            return (int)(field(root) - root);
        }
        internal static readonly int HostMxcsrOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HostMxcsr));
        internal static readonly int GuestMxcsrOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->GuestMxcsr));
        internal static readonly int MxcsrScratchOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->MxcsrScratch));
        internal static readonly int MxcsrSavedOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->MxcsrSaved));
        internal static readonly int FpRunOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->FpRun));
        internal static readonly int FprfPendingOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->FprfPending));
        internal static readonly int MxcsrSwitchOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->MxcsrSwitch));
        internal static readonly int CodeTagOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->CodeTag));
        internal static readonly int InstructionVersionOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->InstructionVersion));
        internal static readonly int FpccValueOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->FpccValue));
        internal static readonly int FprfValueOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->FprfValue));

        // MXCSR flags (IE=1, DE=2, ZE=4, OE=8, UE=16, PE=32) -> FPSCR bits, the
        // same mapping as the per-operation merge always used. Pinned for the
        // process lifetime; built once.
        private static readonly uint[] mxcsrFlagMap = BuildFlagMap();
        private static uint[] BuildFlagMap()
        {
            uint[] map = GC.AllocateArray<uint>(64, pinned: true);
            int[] bits = { 1, 4, 8, 16, 32 };
            uint[] masks = { 0x00800000u, 0x04000000u, 0x10000000u, 0x08000000u, 0x02000000u };
            for (int f = 0; f < 64; f++)
                for (int i = 0; i < bits.Length; i++)
                    if ((f & bits[i]) != 0) map[f] |= masks[i];
            return map;
        }
        private static nint FlagMapPointer
        {
            get { fixed (uint* p = mxcsrFlagMap) return (nint)p; }
        }

        // Out-of-line code emitted after every CFG section (cold path bodies
        // that belong to one instruction). Edge = rel32 patched to the body.
        private readonly List<(int First, int[]? Edges, Action Body)> deferredStubs = new();
        // Fixed metadata for memory and comparison exits. Emission needs no closure,
        // delegate, edge array or per-access collection for these common sites.
        // Reload: the block's cached GPR when the op's fast path writes it
        // (through EBP) and its slow path (the handler) only writes the bank:
        // the slow path resumes through "mov ebp,[GPR]" instead of the block
        // reloading EBP after the op on every execution. A float load names
        // its host register << 8 and FPR instead. -1: none.
        private readonly List<(int First, int Second, int Third, ulong Meta, int Resume, int Handler, int Reload)> deferredMemory = new();
        // Set by an op whose emitted paths all leave EBP equal to the bank
        // (X86BlockCompiler then emits no reload after it); cleared per op.
        internal bool CachedGprSynced;
        private void DeferStub(int edge, Action body) => deferredStubs.Add((edge, null, body));
        private void DeferStub(List<int> edges, Action body) => deferredStubs.Add((edges[0], edges.Count == 1 ? null : edges.ToArray(), body));
        public void FinishDeferredStubs()
        {
            ForgetHostFprs();
            FprReadLater = 0;
            // A body may defer further stubs; process until none remain.
            for (int i = 0; i < deferredStubs.Count; i++)
            {
                var stub = deferredStubs[i];
                if (stub.Edges == null) Patch(stub.First, length);
                else foreach (int edge in stub.Edges) Patch(edge, length);
                stub.Body();
            }
            deferredStubs.Clear();
            foreach (var stub in deferredMemory)
            {
                int resume = stub.Resume;
                if (stub.Reload >= 0)
                {
                    resume = length;
                    if (stub.Reload >= 256) ReloadHostFpr(stub.Reload >> 8, stub.Reload & 31);
                    else { Byte(0x8b); GprOperand(5, stub.Reload); }    // mov ebp,[GPR]
                    Patch(LongJump(), stub.Resume);
                }
                if (stub.First >= 0) Patch(stub.First, length);
                if (stub.Second >= 0) Patch(stub.Second, length);
                if (stub.Third >= 0) Patch(stub.Third, length);
                EmitSlowStub(stub.Meta, resume, stub.Handler);
            }
            deferredMemory.Clear();
        }

        private void PruneColdEdges(int start)
        {
            foreach (List<int> list in new[] { readColdEdges, writeColdEdges, codeInvalidateEdges,
                reservationColdEdges, reservationIndexedReadEdges, reservationIndexedWriteEdges, fpStatusColdEdges, fpClassColdEdges, storeSingleColdEdges,
                loadSingleColdEdges, fpMergeColdEdges })
                list.RemoveAll(edge => edge >= start);
            fpTrapStubs.RemoveAll(stub => stub.Edge >= start);
            deferredStubs.RemoveAll(stub => stub.First >= start);
            deferredMemory.RemoveAll(stub => stub.First >= start || stub.Second >= start || stub.Third >= start);
            handlerJumps.RemoveAll(jump => jump.At >= start);
            slowRecords.RemoveAll(record => record.DispAt >= start);
            linkSites.RemoveAll(at => at >= start);
        }

        // Runtime close of the current run for an out-of-line path that must
        // execute with host MXCSR semantics, and its reopening afterwards. The
        // compile-time run state is unchanged across the pair.
        private void EmitRunSuspend()
        {
            if (fpRunUnknown) EndFpRun();
            if (!fpRunActive) return;
            StmxcsrRbx(MxcsrScratchOffset);
            LdmxcsrRbx(HostMxcsrOffset);
            Byte(0xc6); RbxOperand(0, FpRunOffset); Byte(0);
            Bytes(0xf6, 0x83); Dword(MxcsrScratchOffset); Byte(0x3f);
            int noFlags = Near(0x84);
            EmitMergeScratchFlags();
            Patch(noFlags, length);
            if (fpRunFprf)
            {
                Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(0);
                Bytes(0x4c, 0x8b); RbxOperand(2, FprfValueOffset);
                EmitFpClassifyBitsFull();
            }
        }
        private void EmitRunResume()
        {
            if (!fpRunActive) return;
            LdmxcsrRbx(GuestMxcsrOffset);
            Byte(0xc6); RbxOperand(0, FpRunOffset); Byte(1);
            // Re-classifying an already merged FPRF value is idempotent, so a
            // later exit may classify the same stash again.
            if (fpRunFprf) { Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(1); }
        }

        // test dword [rcx+offset],mask; j<cc> -> out-of-line switch of the
        // compiled assumption (flush + recompile), resuming at this op.
        private void EmitCompileModeGuard(byte modrm, int offset, int mask, byte cc, int mode, uint pc, int retiredBefore)
        {
            Bytes(0xf7, modrm); Dword(offset); Dword(mask);
            int edge = Near(cc);
            ulong meta = ((ulong)pc << 32) | ((ulong)(uint)retiredBefore << 23) | (byte)mode;
            DeferStub(edge, () =>
            {
                Bytes(0x49, 0xbb); Qword(unchecked((long)meta));
                JumpToHandler(HandlerModeSwitch);
            });
        }

        // HID2.PSE for scalar single results: one guard per section against
        // the compiled assumption, then an unconditional (or no) ps1 store.
        private bool pseSectionChecked;
        private void EmitPseGuard(uint pc, int retiredBefore)
        {
            if (pseSectionChecked) return;
            pseSectionChecked = true;
            if (JITx86_Gekko.PseAssumed && pairedSectionEnabled) return;
            EmitCompileModeGuard(0x81, (160 + 920) * 4, 0x20000000,
                JITx86_Gekko.PseAssumed ? (byte)0x84 : (byte)0x85, JITx86_Gekko.ModePse, pc, retiredBefore);
        }

        // No FP exception can trap in this CFG section but those its operations check for:
        // no other one is enabled and none is pending, or MSR.FE0/FE1 is clear (MSR is
        // constant in a section; an FPSCR write that can enable one drops the guard).
        private bool feGuarded;
        private void EmitFeGuard(uint pc, int retiredBefore)
        {
            if (feGuarded) return;
            feGuarded = true;
            if ((JITx86_Gekko.FpTrapMask & JITx86_Gekko.FpTrapPending) != 0) return;
            Bytes(0xf7, 0x81); Dword(1202 * 4);            // test dword [FPSCR],FEX|unchecked enables
            Dword(unchecked((int)((JITx86_Gekko.FpTrapPending | JITx86_Gekko.FpTrapEnables) & ~JITx86_Gekko.FpTrapMask)));
            int edge = Near(0x85), resume = length;
            ulong meta = ((ulong)pc << 32) | ((ulong)(uint)retiredBefore << 23) | (byte)JITx86_Gekko.ModeFpTraps;
            DeferStub(edge, () =>
            {
                Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x900);
                Patch(Near(0x84), resume);
                Bytes(0x49, 0xbb); Qword(unchecked((long)meta));
                JumpToHandler(HandlerModeSwitch);
            });
        }

        // The operation can raise an exception the compiled code checks for.
        internal static bool FpOperationTraps(int index)
        {
            uint mask = JITx86_Gekko.FpTrapMask;
            if (mask == 0) return false;
            if ((mask & JITx86_Gekko.FpTrapPending) != 0) return true;
            switch (index)
            {
                case Assembly.OpIndexes.ASM_FSEL:
                case Assembly.OpIndexes.ASM_PS_SEL:
                    return false;
                case Assembly.OpIndexes.ASM_FDIV:
                case Assembly.OpIndexes.ASM_FDIVS:
                case Assembly.OpIndexes.ASM_FRES:
                case Assembly.OpIndexes.ASM_FRSQRTE:
                case Assembly.OpIndexes.ASM_PS_DIV:
                case Assembly.OpIndexes.ASM_PS_RES:
                case Assembly.OpIndexes.ASM_PS_RSQRTE:
                    return true;
                default:
                    return (mask & ~0x10u) != 0;           // all but divide by zero
            }
        }
        private bool fpRunActive;
        private bool fpRunUnknown;
        private bool fpRunFprf;

        private void StmxcsrRbx(int offset) { Bytes(0x0f, 0xae); RbxOperand(3, offset); }
        private void LdmxcsrRbx(int offset) { Bytes(0x0f, 0xae); RbxOperand(2, offset); }

        // Calls a managed/native helper with the host MXCSR and restores the
        // caller's MXCSR (guest mode plus the run's accumulated flags) after.
        // Valid inside and outside runs. EAX (the result) is preserved.
        // Outside a run (FpRun = 0) MXCSR already holds the host control bits
        // (chain entry, run end and run suspend all load it) and its sticky
        // flags are never read before the next run start or per-op status
        // save replaces them; only an open run switches MXCSR. Helpers never
        // write FpRun, so the same byte selects the restore.
        private void CallHost(long function)
        {
            Byte(0x80); RbxOperand(7, FpRunOffset); Byte(0); // cmp byte [rbx+FpRun],0
            int outside = Near(0x84);
            StmxcsrRbx(MxcsrSavedOffset);
            LdmxcsrRbx(HostMxcsrOffset);
            Patch(outside, length);
            Bytes(0x48, 0xb8); Qword(function);
            // Hardware callbacks observe the same retired prefix as native links.
            Bytes(0x48, 0x89); RbxOperand(7, JITx86_Gekko.Layout.Cycles);
            Bytes(0xff, 0xd0);
            Bytes(0x48, 0x8b); RbxOperand(7, JITx86_Gekko.Layout.Cycles);
            Byte(0x80); RbxOperand(7, FpRunOffset); Byte(0);
            int outsideAfter = Near(0x84);
            LdmxcsrRbx(MxcsrSavedOffset);
            Patch(outsideAfter, length);
        }

        private void BeginFpRun(uint pc, int retiredBefore)
        {
            if (fpRunActive && !fpRunUnknown) return;
            // An exception enabled that the code does not check for switches the
            // compiler to checking for it (code cache flush) and re-executes
            // this operation.
            EmitFeGuard(pc, retiredBefore);
            // A run left open by the code before this section (a branch or
            // block link does not close it) simply continues.
            int open = -1;
            if (fpRunUnknown)
            {
                Byte(0x80); RbxOperand(7, FpRunOffset); Byte(0);           // cmp byte [FpRun],0
                open = ShortJump(0x75);                                    // jne: already open
            }
            LdmxcsrRbx(GuestMxcsrOffset);
            Byte(0xc6); RbxOperand(0, FpRunOffset); Byte(1);
            if (open >= 0) PatchShort(open, length);
            fpRunActive = true;
            fpRunUnknown = false;
            fpRunFprf = false;
        }

        // Records an FPRF-setting result held in XMM(xmm).
        private void StashFprf(int xmm)
        {
            if (!fpRunFprf)
            {
                Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(1);
                fpRunFprf = true;
            }
            Bytes(0x66, 0x0f, 0xd6); RbxOperand(xmm, FprfValueOffset); // movq [rbx+FprfValue],xmm
        }

        // Closes the run: host MXCSR control, flags merged into FPSCR.
        // When the guest control bits equal the host's (MxcsrSwitch = 0) the
        // MXCSR already has the host control bits and keeps the run's flags:
        // nothing outside a run reads MXCSR flags (every run start and every
        // per-op or flag-compare sequence loads or brackets its own).
        public void EndFpRun()
        {
            if (!fpRunActive) return;
            // Unknown here (section start): close only a run actually open.
            int closed = -1;
            if (fpRunUnknown)
            {
                Byte(0x80); RbxOperand(7, FpRunOffset); Byte(0);           // cmp byte [FpRun],0
                closed = Near(0x84);                                       // je: none open
            }
            StmxcsrRbx(MxcsrScratchOffset);
            Byte(0x80); RbxOperand(7, MxcsrSwitchOffset); Byte(0);       // cmp byte [switch],0
            int sameControl = ShortJump(0x74);
            LdmxcsrRbx(HostMxcsrOffset);
            PatchShort(sameControl, length);
            Byte(0xc6); RbxOperand(0, FpRunOffset); Byte(0);
            Byte(0xf6); RbxOperand(0, MxcsrScratchOffset); Byte(0x3f); // test byte [scratch],0x3f
            int noFlags = ShortJump(0x74);
            // Inexact (and denormal, which maps to nothing) alone change no
            // FPSCR bit once XX is set: the merge would store the same value.
            Byte(0xf6); RbxOperand(0, MxcsrScratchOffset); Byte(0x1d); // IE|ZE|OE|UE
            int merge = ShortJump(0x75);
            Bytes(0xf6, 0x81); Dword(1202 * 4 + 3); Byte(0x02);             // FPSCR.XX
            int sticky = ShortJump(0x75);
            PatchShort(merge, length);
            Bytes(0x4c, 0x8d, 0x15); int resume = length; Dword(0); // lea r10,[rip+resume]
            JumpToHandler(HandlerFpMerge);
            Patch(resume, length);
            PatchShort(noFlags, length);
            PatchShort(sticky, length);
            if (closed >= 0) Patch(closed, length);
            // The run's FPRF stays pending (lazy merge); a reader in this
            // section knows it is, without testing FprfPending.
            if (fpRunFprf) fprfPendingKnown = true;
            fpRunActive = false;
            fpRunUnknown = false;
            fpRunFprf = false;
        }

        // Section start: a run may be open (FP runs persist across branches and
        // block links; the chain link closes one before any host code runs).
        // Unknown counts as open for every in-run code choice: those variants
        // are correct either way (they save and restore MXCSR themselves).
        internal void ForgetFpRun()
        {
            fpRunActive = true;
            fpRunUnknown = true;
            fpRunFprf = false;
        }

        // Compile time: FprfPending is certainly 1 here (a run closed in this
        // section with a stashed result and nothing has merged it since).
        private bool fprfPendingKnown;

        // Merges a pending FPRF into FPSCR before FPSCR.FPRF is read or partly
        // written. Clobbers EDX, R8, R10 and flags.
        private void EmitMaterializeFprf()
        {
            if (fprfPendingKnown)
            {
                Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(0);
                Bytes(0x4c, 0x8b); RbxOperand(2, FprfValueOffset); // mov r10,[rbx+FprfValue]
                EmitFpClassifyBits();
                fprfPendingKnown = false;
                return;
            }
            Byte(0x80); RbxOperand(7, FprfPendingOffset); Byte(0);
            int pending = Near(0x85);
            int resume = length;
            DeferStub(pending, () =>
            {
                EmitMergePendingFprf(false);
                int back = LongJump(); Patch(back, resume);
            });
            // Inside a run the next FPRF-setting result must mark it again.
            if (fpRunActive) fpRunFprf = false;
        }

        private void EmitMergePendingFprf(bool full)
        {
            Bytes(0xf6); RbxOperand(0, FprfPendingOffset); Byte(1);
            int noValue = Near(0x84);
            Bytes(0x4c, 0x8b); RbxOperand(2, FprfValueOffset);  // mov r10,[rbx+FprfValue]
            if (full) EmitFpClassifyBitsFull(); else EmitFpClassifyBits();
            Patch(noValue, length);
            Bytes(0xf6); RbxOperand(0, FprfPendingOffset); Byte(2);
            int noCompare = ShortJump(0x74);
            Bytes(0x81, 0xa1); Dword(1202 * 4); Dword(~0xF000);
            Bytes(0x8b); RbxOperand(2, FpccValueOffset);        // mov edx,[rbx+FpccValue]
            Bytes(0x09, 0x91); Dword(1202 * 4);                 // or [FPSCR],edx
            PatchShort(noCompare, length);
            Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(0);
        }

        // The first inexact result sets FX together with XX. FCTIWZ sets XX itself,
        // so what the open run has raised goes into FPSCR before it.
        private void EmitFpInexactFirst()
        {
            Bytes(0xf6, 0x81); Dword(1202 * 4 + 3); Byte(0x02);  // FPSCR.XX
            int first = Near(0x84);
            int resume = length;
            DeferStub(first, () =>
            {
                Byte(0x80); RbxOperand(7, FpRunOffset); Byte(0);
                Patch(Near(0x84), resume);
                StmxcsrRbx(MxcsrScratchOffset);
                LdmxcsrRbx(GuestMxcsrOffset);
                Byte(0xf6); RbxOperand(0, MxcsrScratchOffset); Byte(0x3f);
                Patch(Near(0x84), resume);
                EmitMergeScratchFlags();
                Patch(LongJump(), resume);
            });
        }

        // For an unordered compare: FPSCR without FPCC in R8D, with C from the last result.
        private void EmitMaterializeFprfForCompare()
        {
            Bytes(0x44, 0x8b, 0x81); Dword(1202 * 4); // mov r8d,[FPSCR]
            Bytes(0x41, 0x81, 0xe0); Dword(~0xF000);
            Byte(0xf6); RbxOperand(0, FprfPendingOffset); Byte(1);
            Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(0);
            int none = ShortJump(0x74);
            Bytes(0x41, 0x81, 0xe0); Dword(~0x10000);   // clear C
            Bytes(0x4c, 0x8b); RbxOperand(2, FprfValueOffset);
            Bytes(0x4d, 0x85, 0xd2);                    // test r10,r10
            int positiveZero = ShortJump(0x74);
            // After dropping the sign, C is set for NaN or a zero exponent
            // (negative zero and either sign of a subnormal).
            Bytes(0x4d, 0x01, 0xd2);                    // shl r10,1
            Bytes(0x49, 0xb9); Qword(unchecked((long)0xFFE0000000000000UL));
            Bytes(0x4d, 0x39, 0xca);                    // cmp r10,infinity << 1
            int nan = ShortJump(0x77);
            Bytes(0x49, 0xc1, 0xea, 53);                // shr r10,53
            int ordinary = ShortJump(0x75);
            PatchShort(nan, length);
            Bytes(0x41, 0x81, 0xc8); Dword(0x10000);
            PatchShort(ordinary, length);
            PatchShort(positiveZero, length);
            PatchShort(none, length);
        }

        // Shared per block: merge [rbx+MxcsrScratch] flags into FPSCR, return
        // through R10. RCX is the register bank.
        private readonly List<int> fpMergeColdEdges = new();
        public void FinishColdFpMergeCode() { }
        private void EmitFpMergeHandler()
        {
            Bytes(0x4c, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            EmitMergeScratchFlags();
            Bytes(0x4c, 0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            Bytes(0x41, 0xff, 0xe2); // jmp r10
        }

        // EDX/R9/R10/R11/EAX clobbered. Flags come from [rbx+MxcsrScratch].
        private void EmitMergeScratchFlags()
        {
            Bytes(0x8b, 0x93); Dword(MxcsrScratchOffset);  // mov edx,[scratch]
            Bytes(0x83, 0xe2, 0x3f);                       // and edx,0x3f
            Bytes(0x49, 0xbb); Qword((long)FlagMapPointer); // mov r11,flagMap
            Bytes(0x45, 0x8b, 0x0c, 0x93);                 // mov r9d,[r11+rdx*4]
            LoadEax(1202);
            Bytes(0x41, 0x89, 0xc2);                       // mov r10d,eax
            Bytes(0x41, 0xf7, 0xd2);                       // not r10d
            Bytes(0x45, 0x21, 0xca);                       // and r10d,r9d
            Bytes(0x45, 0x85, 0xd2);
            int noNew = Near(0x84);
            Imm(0x0d, unchecked((int)0x80000000));         // FX
            Patch(noNew, length);
            Bytes(0x44, 0x09, 0xc8);                       // or eax,r9d
            EmitUpdateFpscrSummary();
            StoreEax(1202);
        }

        // FPRF of the double in R10; same classes as the per-op classifier.
        // Normal values inline, exceptional classes in the shared cold section.
        // FPRF of the double in R10 merged into FPSCR. Normal values (biased
        // exponent 1..0x7fe) inline: class 4/8 by sign. Zero, subnormal,
        // infinity and NaN take the block's shared classifier out of line.
        private void EmitFpClassifyBits()
        {
            Bytes(0x4d, 0x89, 0xd0);                       // mov r8,r10
            Bytes(0x49, 0xc1, 0xe8, 52);                   // shr r8,52
            Bytes(0x41, 0x81, 0xe0); Dword(0x7ff);         // and r8d,0x7ff: exponent
            Bytes(0x41, 0xff, 0xc8);                       // dec r8d
            Bytes(0x41, 0x81, 0xf8); Dword(0x7fd);         // cmp r8d,0x7fd
            int exceptional = Near(0x87);                  // ja: 0 or 0x7ff
            Bytes(0x49, 0xc1, 0xea, 63);                   // shr r10,63: sign
            Bytes(0x42, 0x8d, 0x14, 0x95); Dword(4);       // lea edx,[r10*4+4]
            int merge = length;
            Bytes(0xc1, 0xe2, 12);                         // FPRF field offset
            Bytes(0x81, 0xa1); Dword(1202 * 4); Dword(unchecked((int)~0x0001F000u));
            Bytes(0x09, 0x91); Dword(1202 * 4);            // or [FPSCR],edx
            DeferStub(exceptional, () =>
            {
                Bytes(0x4c, 0x8d, 0x0d); int resume = length; Dword(0); Patch(resume, merge); // r9 = merge
                JumpToHandler(HandlerFpClass);
            });
        }

        // Branch-free full classifier for the chain link (no block cold list).
        // R10 = double bits; result merged into FPSCR at [rcx].
        internal void EmitFpClassifyBitsFull()
        {
            Bytes(0x4d, 0x89, 0xd3);              // mov r11,r10
            Bytes(0x49, 0x0f, 0xba, 0xf3, 63);   // btr r11,63
            Bytes(0xba); Dword(4);
            Bytes(0x41, 0xb8); Dword(4);
            Bytes(0x48, 0xb8); Qword(unchecked((long)0x0010000000000000UL));
            Bytes(0x49, 0x39, 0xc3);
            Bytes(0xb8); Dword(20);
            Bytes(0x0f, 0x42, 0xd0);
            Bytes(0x4d, 0x85, 0xdb);
            Bytes(0xb8); Dword(2);
            Bytes(0x0f, 0x44, 0xd0);
            Bytes(0xb8); Dword(16);
            Bytes(0x44, 0x0f, 0x44, 0xc0);
            Bytes(0x48, 0xb8); Qword(unchecked((long)0x7ff0000000000000UL));
            Bytes(0x49, 0x39, 0xc3);
            Bytes(0xb8); Dword(5);
            Bytes(0x0f, 0x44, 0xd0);
            Bytes(0xb8); Dword(17);
            Bytes(0x0f, 0x47, 0xd0);
            Bytes(0xb8); Dword(0);
            Bytes(0x44, 0x0f, 0x47, 0xc0);
            Bytes(0x49, 0x0f, 0xba, 0xe2, 63);
            Bytes(0x19, 0xc0);
            Bytes(0x44, 0x21, 0xc0);
            Bytes(0x01, 0xc2);
            Bytes(0xc1, 0xe2, 12);
            LoadEax(1202);
            Imm(0x25, unchecked((int)~0x0001F000u));
            Bytes(0x09, 0xd0);
            StoreEax(1202);
        }

        // Slice exit: merge a pending FPRF before managed code (save states,
        // the debugger) can read FPSCR. RCX is clobbered.
        internal void EmitChainFprfMaterialize()
        {
            Byte(0x80); RbxOperand(7, FprfPendingOffset); Byte(0);
            int none = Near(0x84);
            RestoreRegisterBank();
            eaxSource = -1;
            EmitMergePendingFprf(true);
            Patch(none, length);
        }

        // The dispatcher has published PC. Restore host MXCSR before
        // ChainSelect, ChainRecompile or ChainFinish sees guest state.
        internal void EmitChainFpFlush()
        {
            Byte(0x80); RbxOperand(7, FpRunOffset); Byte(0);
            int closed = Near(0x84);
            RestoreRegisterBank();
            StmxcsrRbx(MxcsrScratchOffset);
            LdmxcsrRbx(HostMxcsrOffset);
            Byte(0xc6); RbxOperand(0, FpRunOffset); Byte(0);
            Bytes(0xf6, 0x83); Dword(MxcsrScratchOffset); Byte(0x3f);
            int noFlags = Near(0x84);
            EmitMergeScratchFlags();
            Patch(noFlags, length);
            Patch(closed, length);
            EmitChainFprfMaterialize();
        }

        // Chain entry: host MXCSR and the guest MXCSR for FPSCR.RN/NI, exactly
        // as the per-operation code derived it. R11 = register bank (RCX is
        // the requested slice length here).
        internal void EmitChainFpEntry()
        {
            StmxcsrRbx(HostMxcsrOffset);
            Bytes(0x8b, 0x83); Dword(HostMxcsrOffset);
            Bytes(0x25); Dword(unchecked((int)~0xE07Fu));
            Bytes(0x4c, 0x8b); RbxOperand(3, GprBankOffset);   // mov r11,[rbx+GprBank]
            Bytes(0x41, 0x8b, 0x93); Dword(1202 * 4);       // mov edx,[r11+FPSCR]
            Bytes(0xf7, 0xda);
            Bytes(0x83, 0xe2, 3);
            Bytes(0xc1, 0xe2, 13);
            Bytes(0x09, 0xd0);
            Bytes(0x41, 0xf7, 0x83); Dword(1202 * 4); Dword(4); // test [r11+FPSCR],NI
            int ieee = Near(0x84);
            Bytes(0x0d); Dword(0x8040);
            Patch(ieee, length);
            Bytes(0x89, 0x83); Dword(GuestMxcsrOffset);
            EmitMxcsrSwitchFromEax();
            Byte(0xc6); RbxOperand(0, FpRunOffset); Byte(0);
            Byte(0xc6); RbxOperand(0, FprfPendingOffset); Byte(0);
        }

        // EAX = the guest MXCSR just stored: MxcsrSwitch = guest control bits
        // differ from the host's (host MXCSR without its sticky flags).
        private void EmitMxcsrSwitchFromEax()
        {
            Bytes(0x8b, 0x93); Dword(HostMxcsrOffset);       // mov edx,[host]
            Bytes(0x83, 0xe2, 0xc0);                          // and edx,~0x3f
            Bytes(0x39, 0xd0);                                // cmp eax,edx
            Bytes(0x0f, 0x95); RbxOperand(0, MxcsrSwitchOffset); // setne byte [switch]
        }

        // After an FPSCR write that can change RN/NI (run already closed).
        private void EmitRefreshGuestMxcsr()
        {
            Bytes(0x8b, 0x83); Dword(HostMxcsrOffset);
            Bytes(0x25); Dword(unchecked((int)~0xE07Fu));
            Bytes(0x8b, 0x91); Dword(1202 * 4);
            Bytes(0xf7, 0xda);
            Bytes(0x83, 0xe2, 3);
            Bytes(0xc1, 0xe2, 13);
            Bytes(0x09, 0xd0);
            Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(4);
            int ieee = Near(0x84);
            Bytes(0x0d); Dword(0x8040);
            Patch(ieee, length);
            Bytes(0x89, 0x83); Dword(GuestMxcsrOffset);
            EmitMxcsrSwitchFromEax();
        }

        // Per-op enabled-exception check, for an operation that can raise one the
        // code checks for. Only MSR.FE0/FE1 make FEX observable
        // between operations; then the run's flags are merged now (exactly as
        // the per-op merge did) and FEX decides the trap.
        private readonly List<(int Edge, int Resume, uint PC, int Retired)> fpTrapStubs = new();
        private void EmitFpEnabledExceptionInRun(int index, uint pc, int retiredBefore)
        {
            if (!FpOperationTraps(index)) return;
            Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x900);
            int edge = Near(0x85);
            fpTrapStubs.Add((edge, length, pc, retiredBefore));
        }

        public void FinishColdFpTrapCode()
        {
            foreach (var stub in fpTrapStubs)
            {
                Patch(stub.Edge, length);
                StmxcsrRbx(MxcsrScratchOffset);
                LdmxcsrRbx(GuestMxcsrOffset); // flags merged below; run continues clean
                EmitMergeScratchFlags();
                Bytes(0xf7, 0x81); Dword(1202 * 4); Dword(0x40000000);
                int noTrap = Near(0x84);
                EmitFault(Gekko.EXC_Program, 0x00100000u, stub.PC, stub.Retired);
                Patch(noTrap, length);
                int back = LongJump(); Patch(back, stub.Resume);
            }
            fpTrapStubs.Clear();
        }
    }
}
