namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // Lazy SR status. An accumulator status instruction whose status is
        // not provably dead or provably read before the next overwrite stores
        // its operands/result (R8/R9/R10) and its carry mode in the chain
        // state instead of computing bits 0..5. The sticky overflow bit 7 is
        // still set at once. The next status instruction replaces the record;
        // any SR access that can see bits 0..5 first computes them (cold).
        //
        // Set by the compiler for the instruction being emitted: its status
        // may be left lazy (fast and guarded variants only).
        internal bool LazyStatusOk;
        // Compiled heads check pending status at SR accesses. The chain and
        // standalone gate emitters never see a pending record.
        internal bool LazyStatusHooks;
        // Compile-time: SR bits 0..5 are known current here (set after this
        // instruction's own eager status). Every instruction starts unknown,
        // so labels, back edges and variant switches need no bookkeeping.
        private bool statusCurrent;
        // Inside the status computation itself, which reads and writes SR.
        private bool inStatusCore;
        private bool lazyStatus;
        private readonly System.Collections.Generic.List<int> lazyStatusCallSites = new();

        // SR is word 0x13 of the register file: byte 0x26 holds bits 0..7.
        // `statusMask` = the SR bits this access reads or changes.
        private void SRAccess(int baseReg, int disp, int width, int statusMask, bool overwrites)
        {
            if (!LazyStatusHooks || inStatusCore || statusCurrent || baseReg != 12) return;
            if (disp > DSP.SR * 2 || DSP.SR * 2 >= disp + width) return;
            if ((statusMask & 0x3F) == 0) return;
            if (overwrites) CancelPendingStatus();
            else MaterializePendingStatus();
        }
        // A run-time register index into the register file may name SR.
        private void SRIndexedAccess(int baseReg)
        {
            if (baseReg == 12) SRAccess(12, DSP.SR * 2, 2, 0xFFFF, false);
        }

        // cmp byte [rbx+LazyMode],0; je +5; call <this head's materializer>
        private void MaterializePendingStatus()
        {
            Cmp8ZeroMemory(3, JITx86_DSP.OffsetLazyMode);
            Bytes(0x74, 0x05);
            Byte(0xE8);
            lazyStatusCallSites.Add(Length);
            Dword(0);
        }
        private void CancelPendingStatus()
        {
            if (!LazyStatusHooks || statusCurrent) return;
            Store8Imm(3, JITx86_DSP.OffsetLazyMode, 0);
        }

        // An instruction that rewrites bits 0..5 itself (from its own result):
        // drop any pending record, then read/modify/write SR directly.
        private void BeginStatusWrite()
        {
            CancelPendingStatus();
            inStatusCore = true;
        }
        private void EndStatusWrite()
        {
            inStatusCore = false;
            statusCurrent = LazyStatusHooks;
        }

        // Record the status inputs; the caller already set the sticky bit.
        private void EmitLazyStatusStore(int carryMode)
        {
            if (carryMode != 0)
            {
                Store64(3, JITx86_DSP.OffsetLazyA, 8);
                Store64(3, JITx86_DSP.OffsetLazyB, 9);
            }
            Store64(3, JITx86_DSP.OffsetLazyResult, 10);
            Store8Imm(3, JITx86_DSP.OffsetLazyMode, (byte)(carryMode + 1));
            statusCurrent = false;
        }

        // Compute a pending record into SR and clear it. Clobbers RAX, RCX,
        // RDX, R8..R11 and flags. The caller tested LazyMode != 0.
        internal void EmitPendingStatusCompute()
        {
            bool saved = inStatusCore;
            inStatusCore = true;
            Load64(8, 3, JITx86_DSP.OffsetLazyA);
            Load64(9, 3, JITx86_DSP.OffsetLazyB);
            Load64(10, 3, JITx86_DSP.OffsetLazyResult);
            Load8(0, 3, JITx86_DSP.OffsetLazyMode);
            CmpImm(0, 2);
            int add = Jcc(4);       // JE: mode 2 = add
            int subtract = Jcc(7);  // JA: mode 3 = subtract
            EmitAccumulatorStatusCore(0);
            int done0 = Jmp();
            Patch(add, Length);
            EmitAccumulatorStatusCore(1);
            int done1 = Jmp();
            Patch(subtract, Length);
            EmitAccumulatorStatusCore(2);
            Patch(done0, Length);
            Patch(done1, Length);
            Store8Imm(3, JITx86_DSP.OffsetLazyMode, 0);
            inStatusCore = saved;
        }

        // One cold materializer per head, reached by CALL from the rare SR
        // access that finds a record pending. All registers are preserved.
        private void FinalizeLazyStatus()
        {
            if (lazyStatusCallSites.Count == 0) return;
            int routine = Length;
            foreach (int site in lazyStatusCallSites) Patch(site, routine);
            lazyStatusCallSites.Clear();
            PushNative(0); PushNative(1); PushNative(2);
            PushNative(8); PushNative(9); PushNative(10); PushNative(11);
            EmitPendingStatusCompute();
            PopNative(11); PopNative(10); PopNative(9); PopNative(8);
            PopNative(2); PopNative(1); PopNative(0);
            Ret();
        }
    }
}
