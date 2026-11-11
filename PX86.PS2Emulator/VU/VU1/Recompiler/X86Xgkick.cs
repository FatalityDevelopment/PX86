using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        // ====================================================================
        //  XGKICK: the credit-paced transfer, as emitted code
        // ====================================================================
        //  A streaming XGKICK pays one credit per executed cycle, so a qword comes
        //  due every second cycle for as long as the transfer runs. The chain used
        //  to leave the pair and call managed code for each of those, which made an
        //  active transfer cost a round trip every two cycles -- the VU ran native
        //  and its GIF hand-off did not.
        //
        //  The whole walk is emitted here instead: the credit gate, the GIF tag
        //  decode, the staging copy, the batch accumulation and every cursor update.
        //  Two things are left in managed code because they are not the VU:
        //
        //    arming   - one call per XGKICK instruction, not per qword;
        //    publish  - the GIF's own front end (CommitStat/DrainInline turns the
        //               ring into GS work), at most once per batch.
        //
        //  The pacing itself is the interpreter's: same credit cost, same 0xFFFF
        //  streaming bound, same wrap, and the same 32-qword publish batch -- that
        //  threshold is load-bearing and is not touched here.
        // ====================================================================

        // A qword's credit cost is a power of two, so the interpreter's divide and
        // multiply by it are shifts here. Derived from the constant itself rather
        // than written out, so the two cannot drift apart.
        private static readonly byte CreditShift =
            (byte)System.Numerics.BitOperations.TrailingZeroCount(VU1.XgkickCyclesPerQword);

        private static void EmitXgkickBeforeStore(X64Emitter x, in VU1.VU_ICacheEntry p,
            bool smart, int nowOffset = 0)
        {
            if (p.I_BIT || p.L_DEST == 0 || p.LowerIndex is not
                (L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI or
                 L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR))
                return;

            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int idle = x.JzRel32Placeholder();
            if (smart)
            {
                // Include elapsed stalls, but not this store's issue cycle. Eligible
                // bytes must leave DMEM before the store can reuse the packet buffer.
                x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RCX, R10);
                if (nowOffset != 0) x.Add64Imm(RCX, nowOffset);
                x.MovReg64Reg64(RAX, RCX);
                x.Sub64(RAX, Reg.State, St.SmartXgBase);
                x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
                x.MovMem64(Reg.State, St.SmartXgBase, RCX);
            }
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickCyclesPerQword);
            int notDue = x.JlRel32Placeholder();
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            // GIF backpressure leaves the untransferred bytes in DMEM. The store
            // still issues; this is not a second XGKICK's transfer-completion wait.
            x.PatchRel32(notDue, x.Position);
            x.PatchRel32(idle, x.Position);
        }

        // Result in EAX: 1 = VU1 carries on, 0 = the GIF would not take the qword
        // and the run ends, exactly as the managed drain's return value.
        private static void EmitXgkickDrain(X64Emitter x, bool cdi = false, bool admissionCache = false)
        {
            // ---- mid-packet, FIFO known free ----
            // What the loop below does when nothing is being armed, the GIF's admission is
            // known open, and the credit's qwords end before the packet, the data-memory wrap
            // and the publish batch: one staging copy and the cursor, then the loop's own exit
            // (the credit left is under one qword). Every field is left as the loop leaves it.
            // Called before nearly every store while a transfer streams, so this is the
            // drain's common case.
            if (admissionCache)
            {
                var full = new System.Collections.Generic.List<int>(8);
                x.CmpMem32Imm8(Reg.State, St.XgkickAdmissionOpen, 0);
                full.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                full.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
                full.Add(x.JzRel32Placeholder());
                x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
                x.Sar32Imm(RAX, CreditShift);                       // qwords the credit pays for
                x.Cmp32Imm(RAX, 0);
                full.Add(x.JleRel32Placeholder());
                x.Mov32(RCX, Reg.State, St.XgkickQwordsRemaining);
                x.Cmp32RegReg(RAX, RCX);                            // they end before the packet
                full.Add(x.JgeRel32Placeholder());
                x.Mov32(R11, Reg.State, St.XgkickQwordAddress);
                x.MovReg32Imm32(RDX, 1024);
                x.Sub32RegReg(RDX, R11);
                x.Cmp32RegReg(RAX, RDX);                            // and before the wrap
                full.Add(x.JgeRel32Placeholder());
                x.Mov32(R8, Reg.State, St.XgkickStagingQwords);
                x.MovReg32Reg32(R9, R8);
                x.Add32RegReg(R9, RAX);
                x.Cmp32Imm(R9, VU1.XgkickPublishBatchQwords);       // and below the batch
                full.Add(x.JgeRel32Placeholder());
                x.Sub32RegReg(RCX, RAX);
                x.MovMem32(Reg.State, St.XgkickQwordsRemaining, RCX);
                x.MovReg32Reg32(RDX, R11);
                x.Shl64Imm(RDX, 4);
                x.Add64RegReg(RDX, Reg.Data);
                x.Shl64Imm(R8, 4);
                x.Mov64(RCX, Reg.State, St.XgkickStagingBase);
                x.Add64RegReg(R8, RCX);
                x.MovReg32Reg32(RCX, RAX);
                int fastCopy = x.Position;
                x.MovdquLoad(0, RDX, 0);
                x.MovdquStore(R8, 0, 0);
                x.Add64Imm(RDX, 16);
                x.Add64Imm(R8, 16);
                x.Sub32Imm(RCX, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), fastCopy);
                x.MovMem32(Reg.State, St.XgkickStagingQwords, R9);
                x.Add32RegReg(R11, RAX);
                x.And32Imm(R11, 0x3FF);
                x.MovMem32(Reg.State, St.XgkickQwordAddress, R11);
                x.MovMem32(Reg.State, St.XgkickStreamed, RAX);
                x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
                x.MovMem32Imm32(Reg.State, St.XgkickBoundary, 0);
                x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);
                x.Shl32Imm(RAX, CreditShift);
                x.Mov32(RCX, Reg.State, St.XgkickCycleCredit);
                x.Sub32RegReg(RCX, RAX);
                x.MovMem32(Reg.State, St.XgkickCycleCredit, RCX);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                foreach (int f in full)
                    x.PatchRel32(f, x.Position);
            }

            // Called, not jumped to, so it owns a Windows call frame: 32 bytes of home
            // area for the GIF admission entry and the publish thunk. Without it those
            // callees would write their home area straight over the return addresses of
            // this routine and of AdvanceCycle above it. 48 is a multiple of 16, so the
            // alignment every caller established is preserved, and the 16 bytes above
            // the home area hold R10.
            //
            // Preserve the chain's R10 across GIF calls, whose Windows ABI permits
            // clobbering it. Linear CDI links use fixed cache offsets; dispatch and
            // computed targets still use R10 as a slot pointer.
            x.SubRspImm32(48);
            x.MovMem64(X64Reg.RSP, 32, Reg.Pair);

            // The admission test is emitted code the GIF builds at its own init. In
            // a build where it does not exist there is nothing to call, so the drain
            // is the managed one -- the same sequence, just not emitted.
            x.Mov64(RAX, Reg.State, St.GifCanAcceptPath1);
            x.Cmp64Imm(RAX, 0);
            int noNativeGif = x.JzRel32Placeholder();

            // ---- arming ----
            // An XGKICK pair recorded its request and left the arming to here (QueueXgkick
            // and ArmNativeXgkick, once per XGKICK instruction). Only a kick that supersedes
            // a transfer still in flight leaves: that is the GIF flush of the old one.
            x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
            int notArming = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int superseding = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.XgkickRequestPending, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 1);
            x.Mov32(RAX, Reg.State, St.XgkickRequestAddress);
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(Reg.State, St.XgkickQwordAddress, RAX);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickCountPending, 1);
            // This cycle's credit: the per-cycle pay skipped it, nothing being armed yet.
            x.MovMem32Imm32(Reg.State, St.XgkickCycleCredit, 1);
            x.OrMem32Imm32(Reg.Vu, Vu.VPU_STAT, 0x1000);
            int armed = x.JmpRel32Placeholder();
            x.PatchRel32(superseding, x.Position);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            EmitCallRoutine(x, Routine.ManagedXgkickArm);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            x.PatchRel32(armed, x.Position);
            x.PatchRel32(notArming, x.Position);

            x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);

            // if (!xgkickEnabled) return true;
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int nothingInFlight = x.JzRel32Placeholder();

            x.MovMem32Imm32(Reg.State, St.XgkickStreamed, 0);

            // ---- while (enabled && credit >= XgkickCyclesPerQword) ----
            int loopTop = x.Position;
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int loopEnabledDone = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickCyclesPerQword);
            int loopCreditDone = x.JlRel32Placeholder();

            x.Mov32(RAX, Reg.State, St.XgkickStreamed);
            x.Cmp32Imm(RAX, 0xFFFF);
            int withinBound = x.JleRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
            int boundToDone = x.JmpRel32Placeholder();
            x.PatchRel32(withinBound, x.Position);

            // ---- the packet's tag, when the previous one is spent ----
            x.CmpMem32Imm8(Reg.State, St.XgkickQwordsRemaining, 0);
            int havePacket = x.JnzRel32Placeholder();
            int zeroSizedPacket = EmitLoadNextXgkickPacket(x);
            x.CmpMem32Imm8(Reg.State, St.XgkickQwordsRemaining, 0);
            int emptyAfterLoad = x.JzRel32Placeholder();
            x.PatchRel32(havePacket, x.Position);

            // ---- admission ----
            x.Mov64(RAX, Reg.State, St.GifCanAcceptPath1);
            x.CallReg(RAX);
            // CanAcceptPath1X86 returns available qword credit. With nothing queued at the
            // GIF (the whole 16-qword FIFO free) the GS takes PATH1 as fast as it arrives:
            // the packet stages on to its batch. Otherwise qwords already staged by this
            // XGKICK consume that credit even before publication.
            x.Cmp32Imm(RAX, 16);
            int fifoBusy = x.JlRel32Placeholder();
            if (admissionCache)
            {
                x.Mov32(R9, Reg.State, St.XgkickAdmissionAllowed);
                x.MovMem32(Reg.State, St.XgkickAdmissionOpen, R9);
            }
            x.MovReg32Imm32(RAX, 0x7FFF);
            int fifoOpen = x.JmpRel32Placeholder();
            x.PatchRel32(fifoBusy, x.Position);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            x.Mov32(R9, Reg.State, St.XgkickStagingQwords);
            x.Sub32RegReg(RAX, R9);
            x.PatchRel32(fifoOpen, x.Position);
            x.Cmp32Imm(RAX, 0);
            int gifFull = x.JleRel32Placeholder();
            x.MovReg32Reg32(R9, RAX); // preserve admission credit

            // transferable = min(remaining, cycle credit, GIF admission credit)
            x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
            x.Sar32Imm(RAX, CreditShift);
            x.Mov32(RCX, Reg.State, St.XgkickQwordsRemaining);
            x.Cmp32RegReg(RAX, RCX);
            int creditIsSmaller = x.JleRel32Placeholder();
            x.MovReg32Reg32(RAX, RCX);
            x.PatchRel32(creditIsSmaller, x.Position);
            x.Cmp32RegReg(RAX, R9);
            int admissionIsLarger = x.JleRel32Placeholder();
            x.MovReg32Reg32(RAX, R9);
            x.PatchRel32(admissionIsLarger, x.Position);

            // wrapQwords = 1024 - qwordAddress, kept in R11D for the boundary test.
            x.MovReg32Imm32(R11, 1024);
            x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
            x.Sub32RegReg(R11, RDX);
            x.Cmp32RegReg(RAX, R11);
            int noWrapClamp = x.JleRel32Placeholder();
            x.MovReg32Reg32(RAX, R11);
            x.PatchRel32(noWrapClamp, x.Position);

            x.Cmp32Imm(RAX, 0);
            int nothingTransferable = x.JleRel32Placeholder();

            // reachesPacketBoundary || reachesWrapBoundary, as one flag: either one
            // publishes the batch rather than accumulating into it.
            x.MovMem32Imm32(Reg.State, St.XgkickBoundary, 0);
            x.Cmp32RegReg(RAX, RCX);
            int notPacketBoundary = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.XgkickBoundary, 1);
            x.PatchRel32(notPacketBoundary, x.Position);
            x.Cmp32RegReg(RAX, R11);
            int notWrapBoundary = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.XgkickBoundary, 1);
            x.PatchRel32(notWrapBoundary, x.Position);

            x.MovMem32(Reg.State, St.XgkickTransferable, RAX);

            // ---- publish straight out of data memory ----
            // Nothing withheld ahead of this chunk and it goes out right now (a boundary,
            // or a full batch): the GIF reads it in place from data memory during the
            // call, before the microprogram can touch it again, so there is nothing to
            // stage. Only a chunk that is withheld, or rides behind a withheld prefix,
            // is copied.
            x.CmpMem32Imm8(Reg.State, St.XgkickStagingQwords, 0);
            int prefixWithheld = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickBoundary, 0);
            int directAtBoundary = x.JnzRel32Placeholder();
            x.Cmp32Imm(RAX, VU1.XgkickPublishBatchQwords);
            int belowBatch = x.JlRel32Placeholder();
            x.PatchRel32(directAtBoundary, x.Position);
            x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
            x.Shl64Imm(RDX, 4);
            x.Add64RegReg(RDX, Reg.Data);
            x.MovReg32Reg32(RCX, RAX);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            // Unknown across the publish unless the emitted publish reports the GIF still
            // fully open on its way out (the managed one never does).
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            EmitCallRoutine(x, Routine.ManagedXgkickPublish);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            int directPublished = x.JmpRel32Placeholder();
            x.PatchRel32(prefixWithheld, x.Position);
            x.PatchRel32(belowBatch, x.Position);

            // ---- stage the qwords ----
            // Copied out of mutable data memory the moment the range is credit
            // eligible, whether or not it is published yet: the microprogram may
            // overwrite it before the batch goes out.
            x.Mov32(R8, Reg.State, St.XgkickQwordAddress);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R8, Reg.Data);
            x.Mov32(R9, Reg.State, St.XgkickStagingQwords);
            x.Shl64Imm(R9, 4);
            x.Mov64(RDX, Reg.State, St.XgkickStagingBase);
            x.Add64RegReg(R9, RDX);
            x.MovReg32Reg32(RCX, RAX);
            int copyTop = x.Position;
            x.MovdquLoad(0, R8, 0);
            x.MovdquStore(R9, 0, 0);
            x.Add64Imm(R8, 16);
            x.Add64Imm(R9, 16);
            x.Sub32Imm(RCX, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), copyTop);

            x.Mov32(RAX, Reg.State, St.XgkickStagingQwords);
            x.Add32(RAX, Reg.State, St.XgkickTransferable);
            x.MovMem32(Reg.State, St.XgkickStagingQwords, RAX);

            // ---- hold the batch, or publish it ----
            x.CmpMem32Imm8(Reg.State, St.XgkickBoundary, 0);
            int publishBatch = x.JnzRel32Placeholder();
            x.Cmp32Imm(RAX, VU1.XgkickPublishBatchQwords);
            int batchFull = x.JgeRel32Placeholder();

            // Withheld: advance over what was staged and keep accumulating. The
            // packet cannot have ended here -- that is a boundary.
            EmitAdvanceXgkickCursor(x);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            x.PatchRel32(publishBatch, x.Position);
            x.PatchRel32(batchFull, x.Position);

            // Publish(stagedQwords, staging): the GIF consumes the staged batch in place.
            x.MovReg32Reg32(RCX, RAX);
            x.Mov64(RDX, Reg.State, St.XgkickStagingBase);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            EmitCallRoutine(x, Routine.ManagedXgkickPublish);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            x.PatchRel32(directPublished, x.Position);
            x.MovMem32Imm32(Reg.State, St.XgkickStagingQwords, 0);

            EmitAdvanceXgkickCursor(x);

            // End of packet with EOP set: the transfer is over.
            x.CmpMem32Imm8(Reg.State, St.XgkickQwordsRemaining, 0);
            int packetContinues = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickEndPacket, 0);
            int notFinalPacket = x.JzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
            int transferComplete = x.JmpRel32Placeholder();

            x.PatchRel32(packetContinues, x.Position);
            x.PatchRel32(notFinalPacket, x.Position);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            // ---- results ----
            x.PatchRel32(nothingInFlight, x.Position);
            x.PatchRel32(loopEnabledDone, x.Position);
            x.PatchRel32(loopCreditDone, x.Position);
            x.PatchRel32(boundToDone, x.Position);
            x.PatchRel32(zeroSizedPacket, x.Position);
            x.PatchRel32(emptyAfterLoad, x.Position);
            x.PatchRel32(nothingTransferable, x.Position);
            x.PatchRel32(transferComplete, x.Position);
            x.MovReg32Imm32(RAX, 1);
            int drainDone = x.JmpRel32Placeholder();

            x.PatchRel32(gifFull, x.Position);
            x.Xor32RegReg(RAX, RAX);
            int gifFullDone = x.JmpRel32Placeholder();

            x.PatchRel32(noNativeGif, x.Position);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            EmitCallRoutine(x, Routine.ManagedXgkick);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);

            x.PatchRel32(drainDone, x.Position);
            x.PatchRel32(gifFullDone, x.Position);
            x.Mov64(Reg.Pair, X64Reg.RSP, 32);
            x.AddRspImm32(48);
            x.Ret();
        }

        // qwordAddress += transferable (wrapping the 1024-qword data memory),
        // remaining -= transferable, streamed += transferable, credit -= its cost.
        private static void EmitAdvanceXgkickCursor(X64Emitter x)
        {
            x.Mov32(RCX, Reg.State, St.XgkickTransferable);

            x.Mov32(RAX, Reg.State, St.XgkickQwordAddress);
            x.Add32RegReg(RAX, RCX);
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(Reg.State, St.XgkickQwordAddress, RAX);

            x.Mov32(RAX, Reg.State, St.XgkickQwordsRemaining);
            x.Sub32RegReg(RAX, RCX);
            x.MovMem32(Reg.State, St.XgkickQwordsRemaining, RAX);

            x.Mov32(RAX, Reg.State, St.XgkickStreamed);
            x.Add32RegReg(RAX, RCX);
            x.MovMem32(Reg.State, St.XgkickStreamed, RAX);

            x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
            x.MovReg32Reg32(RDX, RCX);
            x.Shl32Imm(RDX, CreditShift);
            x.Sub32RegReg(RAX, RDX);
            x.MovMem32(Reg.State, St.XgkickCycleCredit, RAX);
        }

        // The GIF tag at the transfer cursor: its qword count into
        // XgkickQwordsRemaining and its EOP into XgkickEndPacket. Returns the
        // placeholder for the one exit the hardware has -- a packet of no qwords,
        // which ends the transfer.
        private static int EmitLoadNextXgkickPacket(X64Emitter x)
        {
            // wordIndex = (qwordAddress << 2) & 0x0FFF, and the tag's two low words.
            x.Mov32(RAX, Reg.State, St.XgkickQwordAddress);
            x.Shl32Imm(RAX, 2);
            x.And32Imm(RAX, 0x0FFF);

            x.MovReg32Reg32(R8, RAX);
            x.Shl64Imm(R8, 2);
            x.Add64RegReg(R8, Reg.Data);
            x.Mov32(RCX, R8, 0);                 // low 32 bits of the tag

            x.Add32Imm(RAX, 1);
            x.And32Imm(RAX, 0x0FFF);
            x.MovReg32Reg32(R9, RAX);
            x.Shl64Imm(R9, 2);
            x.Add64RegReg(R9, Reg.Data);
            x.Mov32(RDX, R9, 0);                 // high 32 bits of the tag

            // nloop = tag & 0x7FFF, nreg = (tag >> 60) & 0xF (0 means 16),
            // flg = (tag >> 58) & 3.
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x7FFF);

            x.MovReg32Reg32(R8, RDX);
            x.Shr32Imm(R8, 28);
            x.And32Imm(R8, 0xF);
            int nregGiven = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R8, 16);
            x.PatchRel32(nregGiven, x.Position);

            x.MovReg32Reg32(R9, RDX);
            x.Shr32Imm(R9, 26);
            x.And32Imm(R9, 3);

            // PACKED, REGLIST and IMAGE payload sizes.
            x.Cmp32Imm(R9, 2);
            int payloadIsNloop = x.JgeRel32Placeholder();
            x.Imul32RegReg(RAX, R8);
            x.Cmp32Imm(R9, 1);
            int payloadIsProduct = x.JnzRel32Placeholder();
            x.Add32Imm(RAX, 1);
            x.Shr32Imm(RAX, 1);
            x.PatchRel32(payloadIsProduct, x.Position);
            x.PatchRel32(payloadIsNloop, x.Position);

            // packetQwords = 1 + payload. PATH1 comes from VU1's 16 KiB data
            // memory, and the reference packet walker cancels an XGKICK when a
            // single tag reaches/exceeds that full window (1024 qwords).
            x.Add32Imm(RAX, 1);
            x.Cmp32Imm(RAX, 1024);
            int sized = x.JlRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickCountPending, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickStagingQwords, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
            int zeroSized = x.JmpRel32Placeholder();

            x.PatchRel32(sized, x.Position);
            x.MovMem32(Reg.State, St.XgkickQwordsRemaining, RAX);
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x8000);
            x.Shr32Imm(RAX, 15);
            x.MovMem32(Reg.State, St.XgkickEndPacket, RAX);
            return zeroSized;
        }
    }
}
