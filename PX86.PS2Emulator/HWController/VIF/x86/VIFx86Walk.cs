using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using Vu1 = PX86.PS2Emulator.VU.VU1.VU1;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The VIF1 MFIFO DMA walk, as native code: Dmac.ResumeChannel(1)'s handler with
    //  RunVif1MfifoDma, PauseVifChain, TransferVifQwords / TransferVifMfifoQwords /
    //  TransferVifTagWords, and VIF1's acceptance of what they send -- DmaTransfer's direct
    //  path with DirectLoop, and DmaTransferWords with the CheckQueueCore pass over its two
    //  words. The parser it calls runs every command it owns, MSCAL/MSCALF/MSCNT with the
    //  launch's catch-up run included (SchedulerNative[5] is set while this runs).
    //
    //  int Vif1Walk()   called by ResumeChannel(1) once its own checks have passed
    //    0  declined before any write: the managed handler runs instead
    //    1  ran; the handler's result is false
    //    2  ran; the handler's result is true (ResumeChannel completes the channel)
    //    3  ran up to a tag it hands back untouched (DmacRuntimeState.WalkHandover with
    //       that tag and the CHCR): the managed handler runs the tag loop on from it
    //
    //  Declined: DIR = 0 (GS download), not the MFIFO drain channel, not chain mode, VU1 on
    //  its thread, a ring that is not inside main RAM, a queued request behind this one
    //  (the tag latch writes queued requests too), and a plain-RAM payload resume whose
    //  range would reach the bus-error region. Handed back at a tag: a plain-RAM payload
    //  of that kind, and a CALL with both ASRs full. Everything else that the native code
    //  does not do is a call into the managed code that does it, at the point it does it:
    //  ProcessWord for a word the parser stops at, ContinueDirectTransfer and
    //  ContinueTransferWords for an open command or a stall, the whole DmaTransfer /
    //  DmaTransferWords for a transfer that cannot take the direct path, and the
    //  MFIFO-empty interrupt. SchedulerNative[5] is clear across every such call: the
    //  managed parser callers forbid the parser from running VU1.
    //
    //  RememberSourceChainEnd is not done: its three arrays are written and never read.
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        // Eight pushes + the return address + the frame keep RSP 16-aligned; the spills
        // start past the shadow space and the two stack arguments of a six-argument call.
        private const int WalkFrame = 0x118;
        private const int W_Chcr = 0x40, W_TagAddr = 0x44, W_Asp = 0x48, W_Done = 0x4C, W_Safety = 0x50,
            W_Tag0 = 0x54, W_TagQwc = 0x58, W_Id = 0x5C, W_Addr = 0x60, W_NextTag = 0x64, W_NextAfter = 0x68,
            W_PostMadr = 0x6C, W_Remaining = 0x70, W_Drained = 0x74, W_Plain = 0x78, W_Resuming = 0x7C;
        // Source chain only: the initial payload's resume flag and whether it ends the DMA.
        private const int C_ResumedPayload = 0xE0, C_InitialTerminal = 0xE4;
        private const int T_Addr = 0x80, T_Qwc = 0x84, T_Next = 0x88, T_Remaining = 0x8C, T_Chunk = 0x90;
        private const int P_Madr = 0x94, P_Tag = 0x98, P_Qwc = 0x9C, P_Skip = 0xA0, P_PayloadResume = 0xA4, P_Plain = 0xA8;
        private const int D_Madr = 0xB0, D_Qwc = 0xB4, D_Scratch = 0xB8, D_ByteOffset = 0xBC, D_StartSlot = 0xC0, D_Drained = 0xC4;
        private const int TW_W0 = 0xD0, TW_W1 = 0xD4, TW_Processed = 0xD8, TW_Drained = 0xDC;
        // DmaTransfer's own frame below the walk's (it is entered by CALL).
        private const int TransferFrame = 0x38;

        private const int HwD1Chcr = 0x9000, HwD1Madr = 0x9010, HwD1Qwc = 0x9020, HwD1Tadr = 0x9030, HwD1Asr0 = 0x9040;
        private const int HwD8Madr = 0xD010, HwRbsr = 0xE040, HwRbor = 0xE050;
        private const int DeferredWordsOffset = 0x13000, DeferredSlotsOffset = 0x17000;

        private static int Rq(string f) => (int)Marshal.OffsetOf<Dmac.DmaRequestNative>(f);

        // chain: the same walk for a source chain (RunVifDma's tag loop), not the MFIFO drain.
        internal static nint BuildWalk(VifRuntimeState* state, nint parser, nint openUnpack, bool chain)
        {
            X64Emitter x = new X64Emitter();
            long hwBase = NativeHwRegsBase;
            long dmacNative = (long)Dmac.Native;
            long sched = (long)Vif.SchedulerNative;
            long eeRam = (long)X86.NativeHelpers.EeRamPtr;
            long scratchpad = (long)X86.NativeHelpers.EeScratchpadPtr;
            long vu1Run = (long)VuSyncContext.Vu1Run;
            long commit = unitCommit[1];
            long stateBase = (long)state;

            int sQueueProcessing = Off(nameof(VifRuntimeState.QueueProcessing));
            int sRefused = Off(nameof(VifRuntimeState.DmaRefusedDuringQueue));
            int sSourcePause = Off(nameof(VifRuntimeState.DmaSourceChainPause));
            int sLatchedThisInput = Off(nameof(VifRuntimeState.InterruptLatchedThisInput));
            int sLastAccepted = Off(nameof(VifRuntimeState.LastDmaAcceptedQwc));
            int sTagWordsAccepted = Off(nameof(VifRuntimeState.LastDmaTagWordsAccepted));
            int sPendingUnpack = Off(nameof(VifRuntimeState.PendingUnpack));
            int sGifWait = St.GifWait;

            void Commit() { x.MovReg64Imm64(RAX, commit); x.CallReg(RAX); }
            void Managed(nint fn)
            {
                x.MovReg64Imm64(R11, sched);
                x.MovMem32Imm32(R11, 20, 0);
                x.MovReg64Imm64(RAX, fn);
                x.CallReg(RAX);
                x.MovReg64Imm64(R11, sched);
                x.MovMem32Imm32(R11, 20, 1);
            }
            // AlignDmaAddress / IncrementDmaAddress / WrapMfifoAddress, in place.
            void Align(X64Reg r)
            {
                x.Test32Imm(r, unchecked((int)0x80000000u));
                int spr = x.JnzRel32Placeholder();
                x.And32Imm(r, 0x1FFFFFF0);
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(spr, x.Position);
                x.And32Imm(r, 0x3FF0);
                x.Or32Imm(r, unchecked((int)0x80000000u));
                x.PatchRel32(done, x.Position);
            }
            void Increment(X64Reg r, X64Reg bytes)
            {
                x.Test32Imm(r, unchecked((int)0x80000000u));
                int spr = x.JnzRel32Placeholder();
                x.Add32RegReg(r, bytes);
                x.And32Imm(r, 0x1FFFFFF0);
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(spr, x.Position);
                x.Add32RegReg(r, bytes);
                x.And32Imm(r, 0x3FF0);
                x.Or32Imm(r, unchecked((int)0x80000000u));
                x.PatchRel32(done, x.Position);
            }
            void Wrap(X64Reg r, X64Reg t)
            {
                x.Mov32(t, R14, HwRbsr);
                x.And32Imm(t, 0x1FFFFFF0);
                x.And32RegReg(r, t);
                x.Mov32(t, R14, HwRbor);
                x.And32Imm(t, 0x1FFFFFF0);
                x.Add32RegReg(r, t);
            }
            // QwcInMfifo(ECX) -> EAX; clobbers ECX, EDX, R8D.
            void QwcInMfifo()
            {
                Wrap(RCX, RDX);
                x.Mov32(RAX, R14, HwD8Madr);
                x.And32Imm(RAX, 0x1FFFFFF0);
                x.Cmp32RegReg(RAX, RCX);
                int empty = x.JeRel32Placeholder();
                x.Cmp32RegReg(RCX, RAX);
                int ahead = x.JaRel32Placeholder();
                x.Sub32RegReg(RAX, RCX);
                x.Shr32Imm(RAX, 4);
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(ahead, x.Position);
                x.Mov32(RDX, R14, HwRbor);
                x.And32Imm(RDX, 0x1FFFFFF0);
                x.Sub32RegReg(RAX, RDX);                                     // producer - base
                x.Mov32(R8, R14, HwRbsr);
                x.And32Imm(R8, 0x1FFFFFF0);
                x.Add32RegReg(R8, RDX);
                x.Add32Imm(R8, 16);                                          // limit
                x.Sub32RegReg(R8, RCX);                                      // limit - drain
                x.Add32RegReg(RAX, R8);
                x.Shr32Imm(RAX, 4);
                int done2 = x.JmpRel32Placeholder();
                x.PatchRel32(empty, x.Position);
                x.Xor32RegReg(RAX, RAX);
                x.PatchRel32(done, x.Position);
                x.PatchRel32(done2, x.Position);
            }
            void FireMfifoEmpty()
            {
                Managed(Dmac.NativeFireMfifoEmptyEntry);
            }
            // EAX = 1 when any of the unit's stall flags is set.
            void AnyStall(X64Reg r)
            {
                x.Mov32(r, RBX, St.StalledStop);
                x.Or32(r, RBX, St.StalledForceBreak);
                x.Or32(r, RBX, St.StalledInterrupt);
            }
            // vps = (pendingCommandWords != 0 || pendingDirect [|| retained input]) ? WAIT : IDLE.
            void VpsAfter(bool countRetained)
            {
                var wait = new List<int>();
                x.CmpMem32Imm8(RBX, St.PendingCommandWords, 0); wait.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RBX, St.PendingDirect, 0); wait.Add(x.JnzRel32Placeholder());
                if (countRetained)
                {
                    x.Mov32(RAX, RBX, St.DeferredInputRead);
                    x.Cmp32(RAX, RBX, St.DeferredInputCount);
                    wait.Add(x.JlRel32Placeholder());
                }
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsIdle);
                int done = x.JmpRel32Placeholder();
                foreach (int j in wait) x.PatchRel32(j, x.Position);
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                x.PatchRel32(done, x.Position);
            }
            // DirectLoop / CheckQueueCore after a word left a synchronised command latched
            // (EAX = 1 taken) or a launch pending: the caller has retained what follows.
            void SynchronizedStop(List<int> toDrainedFalse)
            {
                x.CmpMem32Imm8(RBX, St.WaitingExecCommandValid, 0);
                int launch = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                Commit();
                toDrainedFalse.Add(x.JmpRel32Placeholder());
                x.PatchRel32(launch, x.Position);
                x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);
                x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
                VpsAfter(countRetained: true);
                Commit();
                toDrainedFalse.Add(x.JmpRel32Placeholder());
            }
            // CheckQueueCore(completeDma: false) over retained input, when it returns false from
            // its prologue: a launch's one-boundary yield, or a latched command with VU1 still
            // running. Falls through with that done (the pass returned false); jumps to
            // `other` before anything but the prologue's own writes when neither holds.
            void RetainedBlocked(List<int> other)
            {
                x.MovReg64Imm64(RAX, vu1Run);
                x.Mov32(RAX, RAX, VuRunningOffset);
                x.MovMem32(RBX, St.VuExecuting, RAX);
                x.MovMem32Imm32(RBX, St.DeferredResumeScheduled, 0);
                x.CmpMem32Imm8(RBX, St.MicroLaunchJustStarted, 0);
                int noLaunch = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);
                x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
                VpsAfter(countRetained: true);
                Commit();
                int blocked = x.JmpRel32Placeholder();
                x.PatchRel32(noLaunch, x.Position);
                x.CmpMem32Imm8(RBX, St.WaitingExecCommandValid, 0);
                other.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(RBX, St.VuExecuting, 0);
                other.Add(x.JzRel32Placeholder());
                x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 1);
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                Commit();
                x.PatchRel32(blocked, x.Position);
            }
            // Jumps to `target` when the parser left a synchronised command latched or a launch.
            void IfSynchronized(List<int> target)
            {
                x.Mov32(RAX, RBX, St.WaitingExecCommandValid);
                x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
                x.Cmp32Imm(RAX, 0);
                target.Add(x.JnzRel32Placeholder());
            }
            // PromotePendingInterruptStallForSourceChain -> EAX.
            void Promote()
            {
                var hwPause = new List<int>();
                x.CmpMem32Imm8(RBX, sLatchedThisInput, 0); hwPause.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(RBX, St.InterruptDetected, 0); hwPause.Add(x.JzRel32Placeholder());
                AnyStall(RAX);
                x.Cmp32Imm(RAX, 0); hwPause.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(RBX, sLatchedThisInput, 0);
                x.Mov32(RAX, RBX, St.Code);
                x.Shr32Imm(RAX, 24);
                x.And32Imm(RAX, 0x7F);
                x.Cmp32Imm(RAX, 0x07); hwPause.Add(x.JeRel32Placeholder());
                x.MovMem32Imm32(RBX, St.StalledInterrupt, 1);
                x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 1);
                x.MovMem32Imm32(RBX, sSourcePause, 1);
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                Commit();
                x.MovReg32Imm32(RAX, 1);
                int done = x.JmpRel32Placeholder();
                foreach (int j in hwPause) x.PatchRel32(j, x.Position);
                AnyStall(RAX);
                x.Or32(RAX, RBX, St.WaitingExecCommandValid);
                x.Or32(RAX, RBX, sGifWait);
                x.Cmp32Imm(RAX, 0);
                int none = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                int done2 = x.JmpRel32Placeholder();
                x.PatchRel32(none, x.Position);
                x.Xor32RegReg(RAX, RAX);
                x.PatchRel32(done, x.Position);
                x.PatchRel32(done2, x.Position);
            }

            var calls = new List<int>();          // CALL DmaTransfer sites
            var toPause = new List<int>();
            var toRan = new List<int>();
            var toComplete = new List<int>();
            var toHandover = new List<int>();
            var toDecline = new List<int>();

            // TransferVifQwords (plain RAM): T_Addr, T_Qwc -> W_Drained, T_Next, T_Remaining.
            void PlainTransfer()
            {
                x.Mov32(RAX, RBP, T_Qwc);
                x.Cmp32Imm(RAX, 0);
                int have = x.JnzRel32Placeholder();
                x.MovMem32Imm32(RBP, W_Drained, 1);
                x.Mov32(RCX, RBP, T_Addr);
                Align(RCX);
                x.MovMem32(RBP, T_Next, RCX);
                x.MovMem32Imm32(RBP, T_Remaining, 0);
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(have, x.Position);
                x.MovReg64Imm64(R10, dmacNative);
                x.Mov64(RCX, R10, 0x68);
                x.Add64RegReg(RCX, RAX);
                x.MovMem64(R10, 0x68, RCX);                                  // qwordsToDeviceCount[1]
                x.Mov32(RCX, RBP, T_Addr);
                x.MovMem32(R10, 0x58, RCX);                                  // LastVif1TransferMadr
                x.MovMem32(R10, 0x5C, RAX);                                  // LastVif1TransferQwc
                x.MovMem32(RBP, D_Madr, RCX);
                x.MovMem32(RBP, D_Qwc, RAX);
                calls.Add(x.CallRel32Placeholder());
                x.MovMem32(RBP, W_Drained, RAX);
                x.Mov32(RDX, RBP, T_Qwc);
                x.Cmp32Imm(RAX, 0);
                int all = x.JnzRel32Placeholder();
                x.Mov32(RDX, RBX, sLastAccepted);
                x.PatchRel32(all, x.Position);
                x.Mov32(RAX, RBP, T_Qwc);
                x.Sub32RegReg(RAX, RDX);
                x.MovMem32(RBP, T_Remaining, RAX);
                x.Shl32Imm(RDX, 4);
                x.Mov32(RCX, RBP, T_Addr);
                Increment(RCX, RDX);
                x.MovMem32(RBP, T_Next, RCX);
                x.PatchRel32(done, x.Position);
            }
            // TransferVifMfifoQwords: T_Addr, T_Qwc -> W_Drained, T_Next, T_Remaining.
            void MfifoTransfer()
            {
                x.Mov32(RCX, RBP, T_Addr);
                Wrap(RCX, RDX);
                x.MovMem32(RBP, T_Next, RCX);
                x.Mov32(RAX, RBP, T_Qwc);
                x.MovMem32(RBP, T_Remaining, RAX);
                x.MovMem32Imm32(RBP, W_Drained, 1);
                x.Cmp32Imm(RAX, 0);
                var done = new List<int>();
                done.Add(x.JzRel32Placeholder());
                x.MovReg64Imm64(R10, dmacNative);
                x.Mov64(RCX, R10, 0x68);
                x.Add64RegReg(RCX, RAX);
                x.MovMem64(R10, 0x68, RCX);
                int loop = x.Position;
                x.CmpMem32Imm8(RBP, T_Remaining, 0);
                done.Add(x.JzRel32Placeholder());
                x.Mov32(RCX, RBP, T_Next);
                QwcInMfifo();
                x.Cmp32Imm(RAX, 0);
                int someAvailable = x.JnzRel32Placeholder();
                FireMfifoEmpty();
                x.MovMem32Imm32(RBP, W_Drained, 0);
                done.Add(x.JmpRel32Placeholder());
                x.PatchRel32(someAvailable, x.Position);
                // chunk = min(remaining, until the ring's end (at least 1), available)
                x.Mov32(RCX, R14, HwRbsr);
                x.And32Imm(RCX, 0x1FFFFFF0);
                x.Mov32(RDX, R14, HwRbor);
                x.And32Imm(RDX, 0x1FFFFFF0);
                x.Add32RegReg(RCX, RDX);
                x.Add32Imm(RCX, 16);
                x.Sub32(RCX, RBP, T_Next);
                x.Shr32Imm(RCX, 4);
                x.Cmp32Imm(RCX, 0);
                int untilOk = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RCX, 1);
                x.PatchRel32(untilOk, x.Position);
                x.Mov32(RDX, RBP, T_Remaining);
                x.Cmp32RegReg(RDX, RCX);
                int keepUntil = x.JaeRel32Placeholder();
                x.MovReg32Reg32(RCX, RDX);
                x.PatchRel32(keepUntil, x.Position);
                x.Cmp32RegReg(RCX, RAX);
                int keepChunk = x.JbeRel32Placeholder();
                x.MovReg32Reg32(RCX, RAX);
                x.PatchRel32(keepChunk, x.Position);
                x.MovMem32(RBP, T_Chunk, RCX);
                x.Mov32(RAX, RBP, T_Next);
                x.MovMem32(RBP, D_Madr, RAX);
                x.MovMem32(RBP, D_Qwc, RCX);
                calls.Add(x.CallRel32Placeholder());
                x.MovMem32(RBP, W_Drained, RAX);
                x.Mov32(RDX, RBP, T_Chunk);
                x.Cmp32Imm(RAX, 0);
                int all = x.JnzRel32Placeholder();
                x.Mov32(RDX, RBX, sLastAccepted);
                x.PatchRel32(all, x.Position);
                x.Mov32(RCX, RBP, T_Remaining);
                x.Cmp32RegReg(RDX, RCX);
                int notOver = x.JbeRel32Placeholder();
                x.MovReg32Reg32(RDX, RCX);
                x.PatchRel32(notOver, x.Position);
                x.Cmp32Imm(RDX, 0);
                int moved = x.JnzRel32Placeholder();
                FireMfifoEmpty();
                x.MovMem32Imm32(RBP, W_Drained, 0);
                done.Add(x.JmpRel32Placeholder());
                x.PatchRel32(moved, x.Position);
                x.Sub32RegReg(RCX, RDX);
                x.MovMem32(RBP, T_Remaining, RCX);
                x.Shl32Imm(RDX, 4);
                x.Mov32(RCX, RBP, T_Next);
                x.Add32RegReg(RCX, RDX);
                Wrap(RCX, RDX);
                x.MovMem32(RBP, T_Next, RCX);
                x.CmpMem32Imm8(RBP, W_Drained, 0);
                done.Add(x.JzRel32Placeholder());
                x.PatchRel32(x.JmpRel32Placeholder(), loop);
                foreach (int j in done) x.PatchRel32(j, x.Position);
            }
            // A plain-RAM payload (EAX = address, EDX = qwords) whose range reaches the
            // bus-error region jumps to `target`: only managed code raises that fault.
            void PlainRangeCheck(List<int> target)
            {
                x.Test32Imm(RAX, unchecked((int)0x80000000u));
                int scratchOk = x.JnzRel32Placeholder();
                x.And32Imm(RAX, 0x1FFFFFF0);
                x.Shl64Imm(RDX, 4);
                x.Add64RegReg(RAX, RDX);
                x.MovReg64Imm64(RCX, 0x10000000L);
                x.Cmp64RegReg(RAX, RCX);
                target.Add(x.JaRel32Placeholder());
                x.PatchRel32(scratchOk, x.Position);
            }
            // Sets the pause spills for the shared PauseVifChain block.
            void PauseFrom(int madrSpill, int madrHw, int qwcSpill, int skip, int payloadResume, int plain, int plainSpill = -1, int skipFromAccepted = 0)
            {
                if (madrSpill >= 0) x.Mov32(RAX, RBP, madrSpill); else x.Mov32(RAX, R14, madrHw);
                x.MovMem32(RBP, P_Madr, RAX);
                x.Mov32(RAX, RBP, W_TagAddr);
                x.MovMem32(RBP, P_Tag, RAX);
                if (qwcSpill >= 0) { x.Mov32(RAX, RBP, qwcSpill); x.MovMem32(RBP, P_Qwc, RAX); }
                else x.MovMem32Imm32(RBP, P_Qwc, 0);
                if (skipFromAccepted != 0) { x.Mov32(RAX, RBX, sTagWordsAccepted); x.MovMem32(RBP, P_Skip, RAX); }
                else x.MovMem32Imm32(RBP, P_Skip, skip);
                x.MovMem32Imm32(RBP, P_PayloadResume, payloadResume);
                if (plainSpill >= 0) { x.Mov32(RAX, RBP, plainSpill); x.MovMem32(RBP, P_Plain, RAX); }
                else x.MovMem32Imm32(RBP, P_Plain, plain);
                toPause.Add(x.JmpRel32Placeholder());
            }

            // ================= RunVifDma's source chain (DMA_MODE_CHAIN, not the MFIFO drain) =================
            // The order is RunVifDma's: the resume or fresh start, the payload CHCR's tag left,
            // then per tag TADR, QWC and CHCR.TAG before the TTE words, the payload, MADR/TADR/QWC,
            // TIE. Tags not in main RAM, REFS (its stall-drain test is the DMAC's), a CALL with
            // both ASRs full and a payload reaching the bus-error region go back to
            // VifSourceChainTagLoop unwalked.
            void EmitChainBody()
            {
                x.Mov32(RAX, R14, HwD1Chcr);
                x.MovMem32(RBP, W_Chcr, RAX);
                x.Mov32(RAX, R14, HwD1Tadr);
                x.MovMem32(RBP, W_TagAddr, RAX);
                x.Mov32(RAX, R14, HwD1Madr);
                x.MovMem32(RBP, T_Addr, RAX);
                x.Mov32(RAX, R14, HwD1Qwc);
                x.MovMem32(RBP, T_Qwc, RAX);
                x.MovMem32Imm32(RBP, W_Resuming, 0);
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 0);
                int cFresh = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 0);
                int cFresh2 = x.JnzRel32Placeholder();
                x.MovMem32Imm32(RBP, W_Resuming, 1);
                x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainTagAddr)));
                x.MovMem32(RBP, W_TagAddr, RAX);
                x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainChcr)));
                x.MovMem32(RBP, W_Chcr, RAX);
                x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.Madr)));
                x.MovMem32(RBP, T_Addr, RAX);
                // QWC: the request's while a payload resume is owed, otherwise none.
                x.Xor32RegReg(RAX, RAX);
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
                int cNoPayload = x.JzRel32Placeholder();
                x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)));
                x.PatchRel32(cNoPayload, x.Position);
                x.MovMem32(RBP, T_Qwc, RAX);
                // A finished chain stays finished until the channel completes.
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)), 0);
                int cNotDone = x.JzRel32Placeholder();
                x.Cmp32Imm(RAX, 0);
                toComplete.Add(x.JzRel32Placeholder());
                x.PatchRel32(cNotDone, x.Position);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 0);
                x.CmpMem32Imm8(RBP, T_Qwc, 0);
                int cKeepFlags = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), 0);
                x.PatchRel32(cKeepFlags, x.Position);
                x.PatchRel32(cFresh, x.Position);
                x.PatchRel32(cFresh2, x.Position);

                // ---- the payload CHCR's tag left (a fresh start's QWC, or a resume's) ----
                x.CmpMem32Imm8(RBP, T_Qwc, 0);
                int cNoInitial = x.JzRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 0);
                int cRp0 = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
                int cRp1 = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                x.PatchRel32(cRp0, x.Position);
                x.PatchRel32(cRp1, x.Position);
                x.MovMem32(RBP, C_ResumedPayload, RAX);
                // A resume ends the DMA when the chain was done; a fresh start when the
                // payload's tag (CHCR.TAG) is REFE/END, or TIE with its IRQ.
                x.CmpMem32Imm8(RBP, W_Resuming, 0);
                int cTermFresh = x.JzRel32Placeholder();
                x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)));
                int cTermDone = x.JmpRel32Placeholder();
                x.PatchRel32(cTermFresh, x.Position);
                x.Mov32(RCX, RBP, W_Chcr);
                ChainTagEnds(RCX, RCX);
                x.PatchRel32(cTermDone, x.Position);
                x.MovMem32(RBP, C_InitialTerminal, RAX);
                PlainTransfer();
                x.CmpMem32Imm8(RBP, W_Drained, 0);
                int cInitDrained = x.JnzRel32Placeholder();
                x.Mov32(RAX, RBP, C_InitialTerminal);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)), RAX);
                PauseFrom(T_Next, 0, T_Remaining, skip: 0, payloadResume: 1, plain: 0);
                x.PatchRel32(cInitDrained, x.Position);
                x.CmpMem32Imm8(RBP, C_ResumedPayload, 0);
                int cNoRp = x.JzRel32Placeholder();
                x.Mov32(RCX, RBP, T_Next);
                Align(RCX);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Madr)), RCX);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), 0);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), 0);
                x.PatchRel32(cNoRp, x.Position);
                x.CmpMem32Imm8(RBP, C_InitialTerminal, 0);
                int cInitTerminal = x.JnzRel32Placeholder();
                Promote();
                x.Cmp32Imm(RAX, 0);
                int cInitNoStall = x.JzRel32Placeholder();
                PauseFrom(T_Next, 0, -1, skip: 0, payloadResume: 0, plain: 0);
                x.PatchRel32(cInitNoStall, x.Position);
                int cAfterInitial = x.JmpRel32Placeholder();
                x.PatchRel32(cInitTerminal, x.Position);
                ChainTerminalFlags();
                toComplete.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cNoInitial, x.Position);
                x.PatchRel32(cAfterInitial, x.Position);

                // ---------------- the tag loop ----------------
                x.Mov32(RAX, RBP, W_Chcr);
                x.Shr32Imm(RAX, 4);
                x.And32Imm(RAX, 3);
                x.MovMem32(RBP, W_Asp, RAX);
                x.MovMem32Imm32(RBP, W_Safety, 0);
                x.MovMem32Imm32(RBP, W_Done, 0);
                int cLoop = x.Position;
                x.CmpMem32Imm8(RBP, W_Done, 0);
                toComplete.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, RBP, W_Safety);
                x.Cmp32Imm(RAX, 4096);
                int cWalkLimit = x.JgeRel32Placeholder();
                x.Add32Imm(RAX, 1);
                x.MovMem32(RBP, W_Safety, RAX);
                x.Mov32(RCX, RBP, W_TagAddr);
                Align(RCX);
                x.MovMem32(RBP, W_TagAddr, RCX);
                // The tag in main RAM, read straight; anything else is the managed loop's.
                x.Test32Imm(RCX, unchecked((int)0x80000000u));
                toHandover.Add(x.JnzRel32Placeholder());
                x.Cmp32Imm(RCX, 0x01FFFFF0);
                toHandover.Add(x.JaRel32Placeholder());
                x.MovReg64Imm64(R8, eeRam);
                x.Mov32BaseIndex(RAX, R8, RCX);
                x.MovMem32(RBP, W_Tag0, RAX);
                x.Mov32BaseIndexDisp(RDX, R8, RCX, 4);
                Align(RDX);
                x.MovMem32(RBP, W_Addr, RDX);
                x.MovReg32Reg32(RDX, RAX);
                x.And32Imm(RDX, 0xFFFF);
                x.MovMem32(RBP, W_TagQwc, RDX);
                x.MovReg32Reg32(R9, RAX);
                x.Shr32Imm(R9, 28);
                x.And32Imm(R9, 7);
                x.MovMem32(RBP, W_Id, R9);
                x.MovReg32Imm32(RDX, 16);
                Increment(RCX, RDX);
                x.MovMem32(RBP, W_NextTag, RCX);
                x.Mov32(RDX, RBP, W_TagQwc);
                x.Shl32Imm(RDX, 4);
                Increment(RCX, RDX);
                x.MovMem32(RBP, W_NextAfter, RCX);
                // The next tag and the start of its payload, on their way into the cache while
                // this one is walked (the ring is read once, in order, long after it was written).
                // A prefetch has no effect but timing: an SPR or out-of-range address is harmless.
                for (int line = 0; line < 4; line++)
                {
                    x.Code.Add(0x41); x.Code.Add(0x0F); x.Code.Add(0x18); x.Code.Add(0x8C); x.Code.Add(0x08);   // prefetcht0 [r8 + rcx + disp32]
                    int disp = line * 64;
                    x.Code.Add((byte)disp); x.Code.Add((byte)(disp >> 8)); x.Code.Add(0); x.Code.Add(0);
                }
                // Handed back untouched: REFS, a CALL with both ASRs full, a payload reaching
                // the bus-error region.
                x.Mov32(R9, RBP, W_Id);
                x.Cmp32Imm(R9, 4);
                toHandover.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(R9, 5);
                int cNotFullCall = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(RBP, W_Asp, 2);
                toHandover.Add(x.JaeRel32Placeholder());
                x.PatchRel32(cNotFullCall, x.Position);
                x.Cmp32Imm(R9, 0); int cDataAddr0 = x.JeRel32Placeholder();
                x.Cmp32Imm(R9, 3); int cDataAddr3 = x.JeRel32Placeholder();
                x.Mov32(RAX, RBP, W_NextTag);
                int cDataPicked = x.JmpRel32Placeholder();
                x.PatchRel32(cDataAddr0, x.Position);
                x.PatchRel32(cDataAddr3, x.Position);
                x.Mov32(RAX, RBP, W_Addr);
                x.PatchRel32(cDataPicked, x.Position);
                x.MovMem32(RBP, T_Addr, RAX);
                x.Mov32(RDX, RBP, W_TagQwc);
                x.MovMem32(RBP, T_Qwc, RDX);
                PlainRangeCheck(toHandover);

                // TADR, QWC, then CHCR.TAG latches the tag's upper half (here and in the request).
                x.Mov32(RCX, RBP, W_TagAddr);
                x.MovMem32(R14, HwD1Tadr, RCX);
                x.Mov32(RAX, RBP, W_TagQwc);
                x.MovMem32(R14, HwD1Qwc, RAX);
                x.Mov32(RAX, RBP, W_Tag0);
                x.And32Imm(RAX, unchecked((int)0xFFFF0000u));
                x.Mov32(RCX, R14, HwD1Chcr);
                x.And32Imm(RCX, 0xFFFF);
                x.Or32RegReg(RCX, RAX);
                x.MovMem32(R14, HwD1Chcr, RCX);
                x.Mov32(RCX, R15, Rq(nameof(Dmac.DmaRequestNative.Chcr)));
                x.And32Imm(RCX, 0xFFFF);
                x.Or32RegReg(RCX, RAX);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Chcr)), RCX);

                // TTE: the tag's upper two words go to VIF first, unless a resume already took them.
                x.Mov32(RCX, RBP, W_TagAddr);
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainSkipTte)), 0);
                int cNoSkip = x.JzRel32Placeholder();
                x.Cmp32(RCX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainTagAddr)));
                int cNoSkip2 = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainSkipTte)), 0);
                int cAfterTte = x.JmpRel32Placeholder();
                x.PatchRel32(cNoSkip, x.Position);
                x.PatchRel32(cNoSkip2, x.Position);
                x.Mov32(RAX, RBP, W_Chcr);
                x.Test32Imm(RAX, 0x40);
                int cNoTte = x.JzRel32Placeholder();
                EmitTagWords(x, state, parser, Commit, Managed, AnyStall, VpsAfter, SynchronizedStop, RetainedBlocked, stateBase, dmacNative, eeRam, vu1Run);
                x.CmpMem32Imm8(RBP, TW_Drained, 0);
                int cTagWordsTaken = x.JnzRel32Placeholder();
                PauseFrom(-1, HwD1Madr, -1, skip: 0, payloadResume: 0, plain: 0, skipFromAccepted: 1);
                x.PatchRel32(cTagWordsTaken, x.Position);
                Promote();
                x.Cmp32Imm(RAX, 0);
                int cNoTteStall = x.JzRel32Placeholder();
                PauseFrom(-1, HwD1Madr, -1, skip: 1, payloadResume: 0, plain: 0);
                x.PatchRel32(cNoTteStall, x.Position);
                x.PatchRel32(cNoTte, x.Position);
                x.PatchRel32(cAfterTte, x.Position);

                // ---- the payload (T_Addr, T_Qwc set above), then where the chain goes ----
                PlainTransfer();
                x.Mov32(RAX, RBP, T_Next);
                x.MovMem32(RBP, W_PostMadr, RAX);
                x.Mov32(RAX, RBP, T_Remaining);
                x.MovMem32(RBP, W_Remaining, RAX);
                var cIdDone = new List<int>();
                x.Mov32(R9, RBP, W_Id);
                x.Cmp32Imm(R9, 1); int cIsCnt = x.JeRel32Placeholder();
                x.Cmp32Imm(R9, 2); int cIsNext = x.JeRel32Placeholder();
                x.Cmp32Imm(R9, 3); int cIsRef = x.JeRel32Placeholder();
                x.Cmp32Imm(R9, 5); int cIsCall = x.JeRel32Placeholder();
                x.Cmp32Imm(R9, 6); int cIsRet = x.JeRel32Placeholder();
                x.Cmp32Imm(R9, 0); int cIsRefe = x.JeRel32Placeholder();
                // END
                x.MovMem32Imm32(RBP, W_Done, 1);
                cIdDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cIsRefe, x.Position);
                x.Mov32(RAX, RBP, W_NextTag);
                x.MovMem32(RBP, W_TagAddr, RAX);
                x.MovMem32Imm32(RBP, W_Done, 1);
                cIdDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cIsCnt, x.Position);
                x.Mov32(RAX, RBP, W_NextAfter);
                x.MovMem32(RBP, W_TagAddr, RAX);
                cIdDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cIsNext, x.Position);
                x.Mov32(RAX, RBP, W_Addr);
                x.MovMem32(RBP, W_TagAddr, RAX);
                cIdDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cIsRef, x.Position);
                x.Mov32(RAX, RBP, W_NextTag);
                x.MovMem32(RBP, W_TagAddr, RAX);
                cIdDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cIsCall, x.Position);
                // ASR[asp] = the tag after this payload; ASP + 1 here and in CHCR; on to ADDR.
                x.Mov32(RAX, RBP, W_NextAfter);
                Align(RAX);
                x.Mov32(RCX, RBP, W_Asp);
                x.MovReg32Reg32(RDX, RCX);
                x.Shl32Imm(RDX, 4);
                x.MovReg64Reg64(R8, R14);
                x.Add64RegReg(R8, RDX);
                x.MovMem32(R8, HwD1Asr0, RAX);
                x.Add32Imm(RCX, 1);
                x.MovMem32(RBP, W_Asp, RCX);
                EmitStoreAsp(x);
                x.Mov32(RAX, RBP, W_Addr);
                x.MovMem32(RBP, W_TagAddr, RAX);
                cIdDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cIsRet, x.Position);
                x.Mov32(RCX, RBP, W_Asp);
                x.Cmp32Imm(RCX, 0);
                int cRetEnds = x.JzRel32Placeholder();
                x.Sub32Imm(RCX, 1);
                x.MovMem32(RBP, W_Asp, RCX);
                EmitStoreAsp(x);
                x.Mov32(RCX, RBP, W_Asp);
                x.Shl32Imm(RCX, 4);
                x.MovReg64Reg64(R8, R14);
                x.Add64RegReg(R8, RCX);
                x.Mov32(RAX, R8, HwD1Asr0);
                Align(RAX);
                x.MovMem32(RBP, W_TagAddr, RAX);
                cIdDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(cRetEnds, x.Position);
                x.MovMem32Imm32(RBP, W_Done, 1);
                foreach (int j in cIdDone) x.PatchRel32(j, x.Position);

                // MADR / TADR / QWC after the tag; TIE with the tag's IRQ ends the chain.
                x.Mov32(RAX, RBP, W_PostMadr);
                Align(RAX);
                x.MovMem32(R14, HwD1Madr, RAX);
                x.Mov32(RAX, RBP, W_TagAddr);
                Align(RAX);
                x.MovMem32(R14, HwD1Tadr, RAX);
                x.MovMem32Imm32(R14, HwD1Qwc, 0);
                x.Mov32(RAX, RBP, W_Tag0);
                x.Test32Imm(RAX, unchecked((int)0x80000000u));
                int cNoIrq = x.JzRel32Placeholder();
                x.Mov32(RAX, RBP, W_Chcr);
                x.Test32Imm(RAX, 0x80);
                int cNoTie = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBP, W_Done, 1);
                x.PatchRel32(cNoIrq, x.Position);
                x.PatchRel32(cNoTie, x.Position);
                x.CmpMem32Imm8(RBP, W_Drained, 0);
                int cPayloadDrained = x.JnzRel32Placeholder();
                x.Mov32(RAX, RBP, W_Done);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)), RAX);
                PauseFrom(W_PostMadr, 0, W_Remaining, skip: 0, payloadResume: 1, plain: 0);
                x.PatchRel32(cPayloadDrained, x.Position);
                x.CmpMem32Imm8(RBP, W_Done, 0);
                int cDoneTag = x.JnzRel32Placeholder();
                Promote();
                x.Cmp32Imm(RAX, 0);
                int cNoPayloadStall = x.JzRel32Placeholder();
                PauseFrom(W_PostMadr, 0, -1, skip: 0, payloadResume: 0, plain: 0);
                x.PatchRel32(cNoPayloadStall, x.Position);
                x.PatchRel32(x.JmpRel32Placeholder(), cLoop);
                // A tag that ends the chain: does it end the DMA (REFE/END, or TIE with IRQ)?
                x.PatchRel32(cDoneTag, x.Position);
                x.Mov32(RCX, RBP, W_Tag0);
                x.Mov32(RDX, RBP, W_Chcr);
                ChainTagEnds(RCX, RDX);
                x.Cmp32Imm(RAX, 0);
                int cNotEnding = x.JzRel32Placeholder();
                ChainTerminalFlags();
                x.PatchRel32(cNotEnding, x.Position);
                x.PatchRel32(x.JmpRel32Placeholder(), cLoop);

                // The walk limit: pause on the next tag and let the DMAC resume it.
                x.PatchRel32(cWalkLimit, x.Position);
                x.Mov32(RAX, R14, HwD1Madr);
                x.MovMem32(RBP, P_Madr, RAX);
                x.Mov32(RAX, RBP, W_TagAddr);
                x.MovMem32(RBP, P_Tag, RAX);
                x.MovMem32Imm32(RBP, P_Qwc, 0);
                x.MovMem32Imm32(RBP, P_Skip, 0);
                x.MovMem32Imm32(RBP, P_PayloadResume, 0);
                x.MovMem32Imm32(RBP, P_Plain, 0);
                x.MovMem32Imm32(RBP, W_Drained, -1);                        // marks the limit for the pause block
                toPause.Add(x.JmpRel32Placeholder());

                // ---------------- PauseVifChain (source chain) ----------------
                foreach (int j in toPause) x.PatchRel32(j, x.Position);
                x.Mov32(RAX, RBP, P_Madr);
                Align(RAX);                                                  // storedMadr
                x.Mov32(RCX, RBP, P_Tag);
                Align(RCX);                                                  // storedTadr
                x.MovMem32(R14, HwD1Madr, RAX);
                x.MovMem32(R14, HwD1Tadr, RCX);
                x.Mov32(RDX, RBP, P_Qwc);
                x.MovMem32(R14, HwD1Qwc, RDX);
                x.Mov32(R8, R14, HwD1Chcr);                                  // storedChcr
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Madr)), RAX);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), RDX);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Chcr)), R8);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Tadr)), RCX);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 1);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 0);
                x.Mov32(RAX, RBP, P_Skip);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainSkipTte)), RAX);
                x.Xor32RegReg(RAX, RAX);
                x.CmpMem32Imm8(RBP, P_PayloadResume, 0);
                int cNoPr = x.JzRel32Placeholder();
                x.Cmp32Imm(RDX, 0);
                int cNoPr2 = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                x.PatchRel32(cNoPr, x.Position);
                x.PatchRel32(cNoPr2, x.Position);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), RAX);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), 0);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainChcr)), R8);
                x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainTagAddr)), RCX);
                x.CmpMem32Imm8(RBP, W_Drained, -1);
                toRan.Add(x.JnzRel32Placeholder());
                Managed(Dmac.NativeScheduleVif1AtomicResumeEntry);
                toRan.Add(x.JmpRel32Placeholder());
            }
            // SourceChainTagEndsDma(tag, chcr) -> EAX: REFE/END, or TIE with the tag's IRQ.
            void ChainTagEnds(X64Reg tag, X64Reg chcrReg)
            {
                x.MovReg32Reg32(RAX, tag);
                x.Shr32Imm(RAX, 28);
                x.And32Imm(RAX, 7);
                x.Cmp32Imm(RAX, 0); int ends0 = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 7); int ends7 = x.JeRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                x.Test32Imm(tag, unchecked((int)0x80000000u));
                int notEnds = x.JzRel32Placeholder();
                x.Test32Imm(chcrReg, 0x80);
                int notEnds2 = x.JzRel32Placeholder();
                x.PatchRel32(ends0, x.Position);
                x.PatchRel32(ends7, x.Position);
                x.MovReg32Imm32(RAX, 1);
                x.PatchRel32(notEnds, x.Position);
                x.PatchRel32(notEnds2, x.Position);
            }
            // The terminal tag's payload is delivered: a resume while VIF holds the completion
            // completes the channel instead of walking the tag again.
            void ChainTerminalFlags()
            {
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 1);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 0);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)), 1);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), 0);
                x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), 0);
            }

            // ---------------- entry ----------------
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -WalkFrame);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, stateBase);
            x.MovReg64Imm64(R14, hwBase);
            x.MovReg64Imm64(R10, dmacNative);
            x.Mov64(R15, R10, 8);                                            // Active[1]

            // RunVifDma's route: DIR = 1, the MFIFO drain channel, chain mode.
            x.Mov32(RAX, R14, HwD1Chcr);
            x.Test32Imm(RAX, 1);
            toDecline.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R10, 0x50, 1);
            toDecline.Add(chain ? x.JzRel32Placeholder() : x.JnzRel32Placeholder());
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 2);
            x.And32Imm(RCX, 3);
            x.Cmp32Imm(RCX, 1);
            toDecline.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R10, 0xB0 + 4, 0);                               // PendingCount[1]
            toDecline.Add(x.JnzRel32Placeholder());
            x.MovReg64Imm64(R11, sched);
            x.CmpMem32Imm8(R11, 12, 0);                                      // VU1 on its thread
            toDecline.Add(x.JnzRel32Placeholder());
            if (chain)
            {
                // The payload this walk would send first -- a resume's remainder, or a fresh
                // start's MADR/QWC -- reaching the bus-error region.
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 0);
                int chkFresh = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 0);
                int chkFresh2 = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
                int chkOk1 = x.JzRel32Placeholder();
                x.Mov32(RDX, R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)));
                x.Cmp32Imm(RDX, 0);
                int chkOk2 = x.JzRel32Placeholder();
                x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.Madr)));
                PlainRangeCheck(toDecline);
                int chkOk3 = x.JmpRel32Placeholder();
                x.PatchRel32(chkFresh, x.Position);
                x.PatchRel32(chkFresh2, x.Position);
                x.Mov32(RDX, R14, HwD1Qwc);
                x.Cmp32Imm(RDX, 0);
                int chkOk4 = x.JzRel32Placeholder();
                x.Mov32(RAX, R14, HwD1Madr);
                PlainRangeCheck(toDecline);
                foreach (int j in new[] { chkOk1, chkOk2, chkOk3, chkOk4 })
                    x.PatchRel32(j, x.Position);
            }
            else
            {
            // The ring inside main RAM (ReadDma32 of a tag is then a plain load).
            x.Mov32(RCX, R14, HwRbsr);
            x.And32Imm(RCX, 0x1FFFFFF0);
            toDecline.Add(x.JzRel32Placeholder());
            x.Mov32(RDX, R14, HwRbor);
            x.And32Imm(RDX, 0x1FFFFFF0);
            x.Add32RegReg(RDX, RCX);
            x.Add32Imm(RDX, 16);
            x.Cmp32Imm(RDX, 0x02000000);
            toDecline.Add(x.JaRel32Placeholder());
            // A plain-RAM payload this walk would send first.
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 0);
            int notResuming = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 0);
            int notResuming2 = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
            int rangeOk = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), 0);
            int rangeOk2 = x.JzRel32Placeholder();
            x.Mov32(RDX, R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)));
            x.Cmp32Imm(RDX, 0);
            int rangeOk3 = x.JzRel32Placeholder();
            x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.Madr)));
            PlainRangeCheck(toDecline);
            int rangeOk4 = x.JmpRel32Placeholder();
            x.PatchRel32(notResuming, x.Position);
            x.PatchRel32(notResuming2, x.Position);
            x.Mov32(RDX, R14, HwD1Qwc);
            x.Cmp32Imm(RDX, 0);
            int rangeOk5 = x.JzRel32Placeholder();
            x.Mov32(RAX, R14, HwD1Chcr);
            x.Shr32Imm(RAX, 28);
            x.And32Imm(RAX, 7);
            x.Cmp32Imm(RAX, 0); int plainTag0 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 3); int plainTag3 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 4); int plainTag4 = x.JeRel32Placeholder();
            int rangeOk6 = x.JmpRel32Placeholder();
            x.PatchRel32(plainTag0, x.Position);
            x.PatchRel32(plainTag3, x.Position);
            x.PatchRel32(plainTag4, x.Position);
            x.Mov32(RAX, R14, HwD1Madr);
            PlainRangeCheck(toDecline);
            foreach (int j in new[] { rangeOk, rangeOk2, rangeOk3, rangeOk4, rangeOk5, rangeOk6 })
                x.PatchRel32(j, x.Position);
            }

            // ---- the handler runs: HandlerExecuting, and the parser may run VU1 ----
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.HandlerExecuting)), 1);
            x.MovReg64Imm64(R13, sched);
            x.MovMem32Imm32(R13, 20, 1);

            if (chain)
                EmitChainBody();
            else
            {
            // ---- RunVif1MfifoDma(MADR, QWC, CHCR, TADR) ----
            x.Mov32(RAX, R14, HwD1Chcr);
            x.MovMem32(RBP, W_Chcr, RAX);
            x.MovMem32Imm32(RBP, W_Resuming, 0);
            x.Mov32(RAX, R14, HwD1Tadr);
            x.MovMem32(RBP, W_TagAddr, RAX);
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 0);
            int fresh = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 0);
            int fresh2 = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBP, W_Resuming, 1);
            x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainTagAddr)));
            x.MovMem32(RBP, W_TagAddr, RAX);
            int resumeSetup = x.JmpRel32Placeholder();
            x.PatchRel32(fresh, x.Position);
            x.PatchRel32(fresh2, x.Position);
            // A fresh start with QWC != 0: the payload CHCR's tag left goes first, as a resume.
            x.Mov32(RAX, R14, HwD1Qwc);
            x.Cmp32Imm(RAX, 0);
            int noInitial = x.JzRel32Placeholder();
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), RAX);
            x.Mov32(RAX, R14, HwD1Madr);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Madr)), RAX);
            x.Mov32(RAX, RBP, W_Chcr);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainChcr)), RAX);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 1);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 28);
            x.And32Imm(RCX, 7);
            x.Xor32RegReg(RDX, RDX);                                         // plain: REFE/REF/REFS
            x.Cmp32Imm(RCX, 0); int p0 = x.JeRel32Placeholder();
            x.Cmp32Imm(RCX, 3); int p3 = x.JeRel32Placeholder();
            x.Cmp32Imm(RCX, 4); int p4 = x.JeRel32Placeholder();
            int pNo = x.JmpRel32Placeholder();
            x.PatchRel32(p0, x.Position); x.PatchRel32(p3, x.Position); x.PatchRel32(p4, x.Position);
            x.MovReg32Imm32(RDX, 1);
            x.PatchRel32(pNo, x.Position);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), RDX);
            // InitialSourceChainPayloadEndsDma: REFE/END, or TIE with the tag's IRQ.
            x.Xor32RegReg(RDX, RDX);
            x.Cmp32Imm(RCX, 0); int e0 = x.JeRel32Placeholder();
            x.Cmp32Imm(RCX, 7); int e7 = x.JeRel32Placeholder();
            x.Test32Imm(RAX, 0x80);
            int eNo = x.JzRel32Placeholder();
            x.Test32Imm(RAX, unchecked((int)0x80000000u));
            int eNo2 = x.JzRel32Placeholder();
            x.PatchRel32(e0, x.Position); x.PatchRel32(e7, x.Position);
            x.MovReg32Imm32(RDX, 1);
            x.PatchRel32(eNo, x.Position); x.PatchRel32(eNo2, x.Position);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)), RDX);
            x.MovMem32Imm32(RBP, W_Resuming, 1);
            x.PatchRel32(resumeSetup, x.Position);
            x.PatchRel32(noInitial, x.Position);

            x.CmpMem32Imm8(RBP, W_Resuming, 0);
            int notResumed = x.JzRel32Placeholder();
            x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainChcr)));
            x.MovMem32(RBP, W_Chcr, RAX);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 0);
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
            int noPayloadResume = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), 0);
            int emptyPayloadResume = x.JzRel32Placeholder();
            // The unaccepted remainder of the payload.
            x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)));
            x.MovMem32(RBP, W_Plain, RAX);
            x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.Madr)));
            x.MovMem32(RBP, T_Addr, RAX);
            x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)));
            x.MovMem32(RBP, T_Qwc, RAX);
            x.CmpMem32Imm8(RBP, W_Plain, 0);
            int resumeRing = x.JzRel32Placeholder();
            PlainTransfer();
            int resumeSent = x.JmpRel32Placeholder();
            x.PatchRel32(resumeRing, x.Position);
            MfifoTransfer();
            x.PatchRel32(resumeSent, x.Position);
            x.CmpMem32Imm8(RBP, W_Drained, 0);
            int resumeDrained = x.JnzRel32Placeholder();
            PauseFrom(T_Next, 0, T_Remaining, skip: 0, payloadResume: 1, plain: 0, plainSpill: W_Plain);
            x.PatchRel32(resumeDrained, x.Position);
            x.Mov32(RCX, RBP, T_Next);
            x.CmpMem32Imm8(RBP, W_Plain, 0);
            int nextRing = x.JzRel32Placeholder();
            Align(RCX);
            int nextDone = x.JmpRel32Placeholder();
            x.PatchRel32(nextRing, x.Position);
            Wrap(RCX, RDX);
            x.PatchRel32(nextDone, x.Position);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Madr)), RCX);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), 0);
            // (a sent remainder and an empty one both end with the resume flags clear)
            x.PatchRel32(emptyPayloadResume, x.Position);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), 0);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), 0);
            x.PatchRel32(noPayloadResume, x.Position);
            x.PatchRel32(notResumed, x.Position);

            x.Mov32(RAX, RBP, W_Chcr);
            x.Shr32Imm(RAX, 4);
            x.And32Imm(RAX, 3);
            x.MovMem32(RBP, W_Asp, RAX);
            x.MovMem32Imm32(RBP, W_Safety, 0);
            x.Mov32(RAX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)));
            x.MovMem32(RBP, W_Done, RAX);
            x.Cmp32Imm(RAX, 0);
            int walkTags = x.JzRel32Placeholder();
            // A finished chain stays finished: the empty interrupt when the ring is drained.
            x.Mov32(RCX, RBP, W_TagAddr);
            Wrap(RCX, RDX);
            x.Mov32(RAX, R14, HwD8Madr);
            x.And32Imm(RAX, 0x1FFFFFF0);
            x.Cmp32RegReg(RAX, RCX);
            toComplete.Add(x.JnzRel32Placeholder());
            FireMfifoEmpty();
            toComplete.Add(x.JmpRel32Placeholder());

            // ---------------- the tag loop ----------------
            x.PatchRel32(walkTags, x.Position);
            int tagLoop = x.Position;
            x.CmpMem32Imm8(RBP, W_Done, 0);
            int loopDone = x.JnzRel32Placeholder();
            x.Mov32(RAX, RBP, W_Safety);
            x.Cmp32Imm(RAX, 4096);
            int walkLimit = x.JgeRel32Placeholder();
            x.Add32Imm(RAX, 1);
            x.MovMem32(RBP, W_Safety, RAX);
            x.Mov32(RCX, RBP, W_TagAddr);
            Wrap(RCX, RDX);
            x.MovMem32(RBP, W_TagAddr, RCX);
            QwcInMfifo();
            x.Cmp32Imm(RAX, 0);
            int tagAvailable = x.JnzRel32Placeholder();
            FireMfifoEmpty();
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)), 0);
            toComplete.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBP, W_TagAddr);
            x.MovMem32(R14, HwD1Tadr, RAX);
            x.MovMem32Imm32(R14, HwD1Qwc, 0);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 1);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 1);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainSkipTte)), 0);
            x.Mov32(RCX, RBP, W_Chcr);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainChcr)), RCX);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainTagAddr)), RAX);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Tadr)), RAX);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), 0);
            toRan.Add(x.JmpRel32Placeholder());
            x.PatchRel32(tagAvailable, x.Position);

            // The tag, straight from the ring in main RAM.
            x.Mov32(RCX, RBP, W_TagAddr);
            x.MovReg64Imm64(R8, eeRam);
            x.Mov32BaseIndex(RAX, R8, RCX);
            x.MovMem32(RBP, W_Tag0, RAX);
            x.Mov32BaseIndexDisp(RDX, R8, RCX, 4);
            Align(RDX);
            x.MovMem32(RBP, W_Addr, RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBP, W_TagQwc, RDX);
            x.MovReg32Reg32(R9, RAX);
            x.Shr32Imm(R9, 28);
            x.And32Imm(R9, 7);
            x.MovMem32(RBP, W_Id, R9);
            x.MovReg32Reg32(RAX, RCX);
            x.Add32Imm(RAX, 16);
            Wrap(RAX, R8);
            x.MovMem32(RBP, W_NextTag, RAX);
            x.Shl32Imm(RDX, 4);
            x.Add32RegReg(RDX, RCX);
            x.Add32Imm(RDX, 16);
            Wrap(RDX, R8);
            x.MovMem32(RBP, W_NextAfter, RDX);
            // The next tag and the start of its payload, on their way into the cache while this
            // one is walked (the ring is read once, in order, long after it was written).
            x.MovReg64Imm64(R8, eeRam);
            for (int line = 0; line < 4; line++)
            {
                x.Code.Add(0x41); x.Code.Add(0x0F); x.Code.Add(0x18); x.Code.Add(0x8C); x.Code.Add(0x10);   // prefetcht0 [r8 + rdx + disp32]
                int disp = line * 64;
                x.Code.Add((byte)disp); x.Code.Add((byte)(disp >> 8)); x.Code.Add(0); x.Code.Add(0);
            }
            // Tags handed back untouched: a CALL with both ASRs full, and a plain-RAM payload
            // whose range reaches the bus-error region (only managed code raises that fault).
            x.Mov32(R9, RBP, W_Id);
            x.Cmp32Imm(R9, 5);
            int notFullCall = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(RBP, W_Asp, 2);
            toHandover.Add(x.JaeRel32Placeholder());
            x.PatchRel32(notFullCall, x.Position);
            x.Cmp32Imm(R9, 0); int rangePlain0 = x.JeRel32Placeholder();
            x.Cmp32Imm(R9, 3); int rangePlain3 = x.JeRel32Placeholder();
            x.Cmp32Imm(R9, 4); int rangePlain4 = x.JeRel32Placeholder();
            int rangeChecked = x.JmpRel32Placeholder();
            x.PatchRel32(rangePlain0, x.Position); x.PatchRel32(rangePlain3, x.Position); x.PatchRel32(rangePlain4, x.Position);
            x.Mov32(RAX, RBP, W_Addr);
            x.Mov32(RDX, RBP, W_TagQwc);
            PlainRangeCheck(toHandover);
            x.PatchRel32(rangeChecked, x.Position);
            x.Mov32(RCX, RBP, W_TagAddr);
            x.MovMem32(R14, HwD1Tadr, RCX);

            // TTE: the tag's upper two words go to VIF first, unless a resume already took them.
            x.CmpMem32Imm8(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainSkipTte)), 0);
            int noSkip = x.JzRel32Placeholder();
            x.Cmp32(RCX, R15, Rq(nameof(Dmac.DmaRequestNative.VifChainTagAddr)));
            int noSkip2 = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainSkipTte)), 0);
            int afterTte = x.JmpRel32Placeholder();
            x.PatchRel32(noSkip, x.Position);
            x.PatchRel32(noSkip2, x.Position);
            x.Mov32(RAX, RBP, W_Chcr);
            x.Test32Imm(RAX, 0x40);
            int noTte = x.JzRel32Placeholder();
            EmitTagWords(x, state, parser, Commit, Managed, AnyStall, VpsAfter, SynchronizedStop, RetainedBlocked, stateBase, dmacNative, eeRam, vu1Run);
            x.CmpMem32Imm8(RBP, TW_Drained, 0);
            int tagWordsTaken = x.JnzRel32Placeholder();
            PauseFrom(-1, HwD1Madr, -1, skip: 0, payloadResume: 0, plain: 1, skipFromAccepted: 1);
            x.PatchRel32(tagWordsTaken, x.Position);
            Promote();
            x.Cmp32Imm(RAX, 0);
            int noStall = x.JzRel32Placeholder();
            PauseFrom(-1, HwD1Madr, -1, skip: 1, payloadResume: 0, plain: 1);
            x.PatchRel32(noStall, x.Position);
            x.PatchRel32(noTte, x.Position);
            x.PatchRel32(afterTte, x.Position);

            // QWC, then CHCR.TAG latches the tag's upper half (here and in the request).
            x.Mov32(RAX, RBP, W_TagQwc);
            x.MovMem32(R14, HwD1Qwc, RAX);
            x.Mov32(RAX, RBP, W_Tag0);
            x.And32Imm(RAX, unchecked((int)0xFFFF0000u));
            x.Mov32(RCX, R14, HwD1Chcr);
            x.And32Imm(RCX, 0xFFFF);
            x.Or32RegReg(RCX, RAX);
            x.MovMem32(R14, HwD1Chcr, RCX);
            x.Mov32(RCX, R15, Rq(nameof(Dmac.DmaRequestNative.Chcr)));
            x.And32Imm(RCX, 0xFFFF);
            x.Or32RegReg(RCX, RAX);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Chcr)), RCX);

            // ---- the payload by tag ID ----
            x.Mov32(R9, RBP, W_Id);
            x.Cmp32Imm(R9, 0); int idPlain0 = x.JeRel32Placeholder();
            x.Cmp32Imm(R9, 3); int idPlain3 = x.JeRel32Placeholder();
            x.Cmp32Imm(R9, 4); int idPlain4 = x.JeRel32Placeholder();
            // CNT/NEXT/CALL/RET/END: from the ring, after the tag.
            x.Mov32(RAX, RBP, W_NextTag);
            x.MovMem32(RBP, T_Addr, RAX);
            x.Mov32(RAX, RBP, W_TagQwc);
            x.MovMem32(RBP, T_Qwc, RAX);
            x.MovMem32Imm32(RBP, W_Plain, 0);
            MfifoTransfer();
            x.Mov32(RAX, RBP, T_Next);
            x.MovMem32(RBP, W_PostMadr, RAX);
            x.Mov32(RAX, RBP, T_Remaining);
            x.MovMem32(RBP, W_Remaining, RAX);
            x.Mov32(R9, RBP, W_Id);
            x.Cmp32Imm(R9, 1); int isCnt = x.JeRel32Placeholder();
            x.Cmp32Imm(R9, 2); int isNext = x.JeRel32Placeholder();
            x.Cmp32Imm(R9, 5); int isCall = x.JeRel32Placeholder();
            x.Cmp32Imm(R9, 6); int isRet = x.JeRel32Placeholder();
            // END
            x.MovMem32Imm32(RBP, W_Done, 1);
            var ringDone = new List<int> { x.JmpRel32Placeholder() };
            x.PatchRel32(isCnt, x.Position);
            x.Mov32(RAX, RBP, W_NextAfter);
            x.MovMem32(RBP, W_TagAddr, RAX);
            ringDone.Add(x.JmpRel32Placeholder());
            x.PatchRel32(isNext, x.Position);
            x.Mov32(RAX, RBP, W_Addr);
            x.MovMem32(RBP, W_TagAddr, RAX);
            ringDone.Add(x.JmpRel32Placeholder());
            x.PatchRel32(isCall, x.Position);
            // ASR[asp] = the tag after this payload; ASP + 1 here and in CHCR; on to ADDR.
            x.Mov32(RAX, RBP, W_NextAfter);
            Align(RAX);
            x.Mov32(RCX, RBP, W_Asp);
            x.MovReg32Reg32(RDX, RCX);
            x.Shl32Imm(RDX, 4);
            x.MovReg64Reg64(R8, R14);
            x.Add64RegReg(R8, RDX);
            x.MovMem32(R8, HwD1Asr0, RAX);
            x.Add32Imm(RCX, 1);
            x.MovMem32(RBP, W_Asp, RCX);
            EmitStoreAsp(x);
            x.Mov32(RAX, RBP, W_Addr);
            x.MovMem32(RBP, W_TagAddr, RAX);
            ringDone.Add(x.JmpRel32Placeholder());
            x.PatchRel32(isRet, x.Position);
            x.Mov32(RCX, RBP, W_Asp);
            x.Cmp32Imm(RCX, 0);
            int retDone = x.JzRel32Placeholder();
            x.Sub32Imm(RCX, 1);
            x.MovMem32(RBP, W_Asp, RCX);
            EmitStoreAsp(x);
            x.Mov32(RCX, RBP, W_Asp);
            x.Shl32Imm(RCX, 4);
            x.MovReg64Reg64(R8, R14);
            x.Add64RegReg(R8, RCX);
            x.Mov32(RAX, R8, HwD1Asr0);
            Align(RAX);
            x.MovMem32(RBP, W_TagAddr, RAX);
            ringDone.Add(x.JmpRel32Placeholder());
            x.PatchRel32(retDone, x.Position);
            x.MovMem32Imm32(RBP, W_Done, 1);
            foreach (int j in ringDone) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, RBP, W_PostMadr);
            Wrap(RAX, RDX);
            x.MovMem32(RBP, W_PostMadr, RAX);
            int payloadSent = x.JmpRel32Placeholder();

            // REFE/REF/REFS: from plain RAM at ADDR.
            x.PatchRel32(idPlain0, x.Position);
            x.PatchRel32(idPlain3, x.Position);
            x.PatchRel32(idPlain4, x.Position);
            x.Mov32(RAX, RBP, W_Addr);
            x.MovMem32(RBP, T_Addr, RAX);
            x.Mov32(RAX, RBP, W_TagQwc);
            x.MovMem32(RBP, T_Qwc, RAX);
            x.MovMem32Imm32(RBP, W_Plain, 1);
            PlainTransfer();
            x.Mov32(RAX, RBP, T_Next);
            x.MovMem32(RBP, W_PostMadr, RAX);
            x.Mov32(RAX, RBP, T_Remaining);
            x.MovMem32(RBP, W_Remaining, RAX);
            x.Mov32(RAX, RBP, W_NextTag);
            x.MovMem32(RBP, W_TagAddr, RAX);
            x.CmpMem32Imm8(RBP, W_Id, 0);
            int notRefe = x.JnzRel32Placeholder();
            x.MovMem32Imm32(RBP, W_Done, 1);
            x.PatchRel32(notRefe, x.Position);
            x.PatchRel32(payloadSent, x.Position);

            // MADR / TADR / QWC after the tag; TIE with the tag's IRQ ends the chain.
            x.Mov32(RAX, RBP, W_PostMadr);
            x.MovMem32(R14, HwD1Madr, RAX);
            x.Mov32(RAX, RBP, W_TagAddr);
            Wrap(RAX, RDX);
            x.MovMem32(R14, HwD1Tadr, RAX);
            x.MovMem32Imm32(R14, HwD1Qwc, 0);
            x.Mov32(RAX, RBP, W_Tag0);
            x.Test32Imm(RAX, unchecked((int)0x80000000u));
            int noIrq = x.JzRel32Placeholder();
            x.Mov32(RAX, RBP, W_Chcr);
            x.Test32Imm(RAX, 0x80);
            int noTie = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBP, W_Done, 1);
            x.PatchRel32(noIrq, x.Position);
            x.PatchRel32(noTie, x.Position);
            x.Mov32(RAX, RBP, W_Done);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainDone)), RAX);
            x.CmpMem32Imm8(RBP, W_Drained, 0);
            int payloadDrained = x.JnzRel32Placeholder();
            x.Mov32(RAX, RBP, W_Plain);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), RAX);
            PauseFrom(W_PostMadr, 0, W_Remaining, skip: 0, payloadResume: 1, plain: 0, plainSpill: W_Plain);
            x.PatchRel32(payloadDrained, x.Position);
            x.CmpMem32Imm8(RBP, W_Done, 0);
            int nextTagWalk = x.JnzRel32Placeholder();
            Promote();
            x.Cmp32Imm(RAX, 0);
            int noPayloadStall = x.JzRel32Placeholder();
            PauseFrom(W_PostMadr, 0, -1, skip: 0, payloadResume: 0, plain: 0);
            x.PatchRel32(noPayloadStall, x.Position);
            x.PatchRel32(nextTagWalk, x.Position);
            x.PatchRel32(x.JmpRel32Placeholder(), tagLoop);

            // The walk limit: pause on the next tag and let the DMAC resume it.
            x.PatchRel32(walkLimit, x.Position);
            x.Mov32(RAX, R14, HwD1Madr);
            x.MovMem32(RBP, P_Madr, RAX);
            x.Mov32(RAX, RBP, W_TagAddr);
            x.MovMem32(RBP, P_Tag, RAX);
            x.MovMem32Imm32(RBP, P_Qwc, 0);
            x.MovMem32Imm32(RBP, P_Skip, 0);
            x.MovMem32Imm32(RBP, P_PayloadResume, 0);
            x.MovMem32Imm32(RBP, P_Plain, 0);
            x.MovMem32Imm32(RBP, W_Drained, -1);                            // marks the limit for the pause block
            toPause.Add(x.JmpRel32Placeholder());

            x.PatchRel32(loopDone, x.Position);
            toComplete.Add(x.JmpRel32Placeholder());

            // ---------------- PauseVifChain (MFIFO) ----------------
            foreach (int j in toPause) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, RBP, P_Madr);
            x.CmpMem32Imm8(RBP, P_Plain, 0);
            int storedPlain = x.JnzRel32Placeholder();
            Wrap(RAX, RDX);
            int storedDone = x.JmpRel32Placeholder();
            x.PatchRel32(storedPlain, x.Position);
            Align(RAX);
            x.PatchRel32(storedDone, x.Position);
            x.MovMem32(RBP, P_Madr, RAX);                                    // storedMadr
            x.Mov32(RCX, RBP, P_Tag);
            Wrap(RCX, RDX);
            x.MovMem32(RBP, P_Tag, RCX);                                     // storedTadr
            x.MovMem32(R14, HwD1Madr, RAX);
            // TADR is the ring's consumer pointer while a ring payload is part drained.
            x.MovReg32Reg32(RDX, RCX);
            x.CmpMem32Imm8(RBP, P_PayloadResume, 0);
            int tadrTag = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RBP, P_Plain, 0);
            int tadrTag2 = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(RBP, P_Qwc, 0);
            int tadrTag3 = x.JzRel32Placeholder();
            x.MovReg32Reg32(RDX, RAX);
            x.PatchRel32(tadrTag, x.Position);
            x.PatchRel32(tadrTag2, x.Position);
            x.PatchRel32(tadrTag3, x.Position);
            x.MovMem32(R14, HwD1Tadr, RDX);
            x.Mov32(RDX, RBP, P_Qwc);
            x.MovMem32(R14, HwD1Qwc, RDX);
            x.Mov32(R8, R14, HwD1Chcr);                                      // storedChcr
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Madr)), RAX);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Qwc)), RDX);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Chcr)), R8);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.Tadr)), RCX);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainResume)), 1);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainMfifoResume)), 1);
            x.Mov32(RAX, RBP, P_Skip);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainSkipTte)), RAX);
            x.Xor32RegReg(RAX, RAX);
            x.CmpMem32Imm8(RBP, P_PayloadResume, 0);
            int noPr = x.JzRel32Placeholder();
            x.Cmp32Imm(RDX, 0);
            int noPr2 = x.JzRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            x.PatchRel32(noPr, x.Position);
            x.PatchRel32(noPr2, x.Position);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPayloadResume)), RAX);
            x.Mov32(RAX, RBP, P_Plain);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainPlainPayloadResume)), RAX);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainChcr)), R8);
            x.MovMem32(R15, Rq(nameof(Dmac.DmaRequestNative.VifChainTagAddr)), RCX);
            x.CmpMem32Imm8(RBP, W_Drained, -1);
            toRan.Add(x.JnzRel32Placeholder());
            Managed(Dmac.NativeScheduleVif1AtomicResumeEntry);
            toRan.Add(x.JmpRel32Placeholder());
            }

            // ---------------- exits ----------------
            int exitCommon;
            foreach (int j in toHandover) x.PatchRel32(j, x.Position);
            x.MovReg64Imm64(R10, dmacNative);
            x.MovMem32Imm32(R10, (int)Marshal.OffsetOf<Dmac.DmacRuntimeState>(nameof(Dmac.DmacRuntimeState.WalkHandover)), chain ? 2 : 1);
            x.Mov32(RAX, RBP, W_TagAddr);
            x.MovMem32(R10, (int)Marshal.OffsetOf<Dmac.DmacRuntimeState>(nameof(Dmac.DmacRuntimeState.HandoverTagAddr)), RAX);
            x.Mov32(RAX, RBP, W_Chcr);
            x.MovMem32(R10, (int)Marshal.OffsetOf<Dmac.DmacRuntimeState>(nameof(Dmac.DmacRuntimeState.HandoverChcr)), RAX);
            x.MovReg32Imm32(RAX, 3);
            int handoverOut = x.JmpRel32Placeholder();

            foreach (int j in toComplete) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RAX, 2);
            x.CmpMem32Imm8(RBX, St.DmaCompletionPendingFlag, 0);
            int completeOut = x.JzRel32Placeholder();
            foreach (int j in toRan) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RAX, 1);
            exitCommon = x.Position;
            x.PatchRel32(handoverOut, exitCommon);
            x.PatchRel32(completeOut, exitCommon);
            x.MovMem32Imm32(R15, Rq(nameof(Dmac.DmaRequestNative.HandlerExecuting)), 0);
            x.MovReg64Imm64(R11, sched);
            x.MovMem32Imm32(R11, 20, 0);
            int epilogue = x.JmpRel32Placeholder();

            foreach (int j in toDecline) x.PatchRel32(j, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(epilogue, x.Position);
            x.Add64Imm(X64Reg.RSP, WalkFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            // ================= VifUnit.DmaTransfer(D_Madr, D_Qwc), entered by CALL =================
            int transferEntry = x.Position;
            foreach (int c in calls) x.PatchRel32(c, transferEntry);
            x.Add64Imm(X64Reg.RSP, -TransferFrame);
            var dtRet = new List<int>();
            var dtManaged = new List<int>();
            // Refused while CheckQueue's processing runs.
            x.CmpMem32Imm8(RBX, sQueueProcessing, 0);
            int notRefused = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, sLastAccepted, 0);
            x.MovMem32Imm32(RBX, sSourcePause, 1);
            x.MovMem32Imm32(RBX, sRefused, 1);
            x.Xor32RegReg(RAX, RAX);
            dtRet.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notRefused, x.Position);
            x.CmpMem32Imm8(RBP, D_Qwc, 0);
            int someQwords = x.JnzRel32Placeholder();
            x.MovMem32Imm32(RBX, sSourcePause, 0);
            x.MovMem32Imm32(RBX, sLatchedThisInput, 0);
            x.MovMem32Imm32(RBX, sLastAccepted, 0);
            x.MovReg32Imm32(RAX, 1);
            dtRet.Add(x.JmpRel32Placeholder());
            x.PatchRel32(someQwords, x.Position);
            // Retained input in front of this transfer, behind a VU1 that has not stopped:
            // DmaTransfer's retained-input drain returns at once, nothing accepted.
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, St.DeferredInputCount);
            int noRetained = x.JgeRel32Placeholder();
            x.MovMem32Imm32(RBX, sSourcePause, 0);
            x.MovMem32Imm32(RBX, sLatchedThisInput, 0);
            x.MovMem32Imm32(RBX, sLastAccepted, 0);
            x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 1);
            RetainedBlocked(dtManaged);
            x.MovMem32Imm32(RBX, sLastAccepted, 0);
            x.MovMem32Imm32(RBX, sSourcePause, 1);
            x.Xor32RegReg(RAX, RAX);
            dtRet.Add(x.JmpRel32Placeholder());
            x.PatchRel32(noRetained, x.Position);
            // ---- the payload of an open DIRECT (DmaTransfer's mid-DIRECT branch) ----
            // A tag's TTE words open the DIRECT and this transfer is its payload. Where the whole
            // transfer is DIRECT payload the GIF takes at once -- PATH2 enabled, idle or PATH2's,
            // nothing queued (a 16-qword window), the transfer within it -- and the emitted PATH2
            // publish takes it (Path2Staged's own call, with SchedulerNative[5] clear as for any
            // managed call), the unit is left as that branch leaves it. Anything else -- including
            // the publish declining, which touches nothing -- is managed DmaTransfer, as before.
            {
                int gifRun = (int)System.Runtime.InteropServices.Marshal.OffsetOf<GifRuntimeState>(nameof(GifRuntimeState.ActivePath));
                int gifDisabled = (int)System.Runtime.InteropServices.Marshal.OffsetOf<GifRuntimeState>(nameof(GifRuntimeState.DisabledPathMask));
                int gifPath2 = (int)System.Runtime.InteropServices.Marshal.OffsetOf<GifRuntimeState>(nameof(GifRuntimeState.Path2Count));
                int sDirectWords = Off(nameof(VifRuntimeState.DirectWordCount));
                int sDirectQwc = Off(nameof(VifRuntimeState.PendingDirectQwc));
                int sDirectHl = Off(nameof(VifRuntimeState.PendingDirectHl));
                int sDirectQwords = Off(nameof(VifRuntimeState.DirectQwordCount));
                x.CmpMem32Imm8(RBX, St.PendingDirect, 0);
                int noOpenDirect = x.JzRel32Placeholder();
                x.Mov32(RAX, RBX, sDirectWords);
                x.Or32(RAX, RBX, St.WaitingExecCommandValid);
                x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
                x.Or32(RAX, RBX, St.DeferredWaitForVu);
                x.Or32(RAX, RBX, sGifWait);
                x.Or32(RAX, RBX, St.StalledStop);
                x.Or32(RAX, RBX, St.StalledForceBreak);
                x.Or32(RAX, RBX, St.StalledInterrupt);
                x.Cmp32Imm(RAX, 0);
                dtManaged.Add(x.JnzRel32Placeholder());
                x.Mov32(RCX, RBP, D_Qwc);
                x.Cmp32(RCX, RBX, sDirectQwc);
                dtManaged.Add(x.JaRel32Placeholder());                       // the transfer goes past the DIRECT
                x.Cmp32Imm(RCX, 16);
                dtManaged.Add(x.JaRel32Placeholder());                       // past the GIF's window
                x.MovReg64Imm64(R11, (long)GIFx86.CurrentState);
                x.Mov64(R11, R11, 0);
                x.Test64RegReg(R11, R11);
                dtManaged.Add(x.JzRel32Placeholder());
                x.Mov32(RAX, R11, gifDisabled);
                x.Test32Imm(RAX, 1 << 2);
                dtManaged.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R11, gifRun);
                x.Cmp32Imm(RAX, 0);
                int gifOwnerOk = x.JzRel32Placeholder();
                x.Cmp32Imm(RAX, 2);
                dtManaged.Add(x.JnzRel32Placeholder());
                x.PatchRel32(gifOwnerOk, x.Position);
                x.CmpMem32Imm8(R11, gifPath2, 0);
                dtManaged.Add(x.JnzRel32Placeholder());
                x.MovReg64Imm64(R10, (long)GIFx86.Path2PublishCell);
                x.Mov64(R10, R10, 0);
                x.Test64RegReg(R10, R10);
                dtManaged.Add(x.JzRel32Placeholder());
                // TrySendDirectDmaBlockToGif's source: main RAM or the scratchpad, in range.
                x.Mov32(RDX, RBP, D_Madr);
                Align(RDX);
                x.MovReg32Reg32(R9, RCX);
                x.Shl32Imm(R9, 4);                                           // bytes
                x.Test32Imm(RDX, unchecked((int)0x80000000u));
                int directSpr = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RAX, RDX);
                x.Sub32Imm(RAX, 0x10000000);
                x.Cmp32Imm(RAX, 0x4000);
                int directSpr2 = x.JbRel32Placeholder();
                x.Cmp32Imm(RDX, 0x01FFFFFF);
                dtManaged.Add(x.JaRel32Placeholder());
                x.MovReg32Reg32(RAX, RDX);
                x.Add32RegReg(RAX, R9);
                x.Cmp32Imm(RAX, 0x02000000);
                dtManaged.Add(x.JaRel32Placeholder());
                x.MovReg64Imm64(RAX, eeRam);
                int directBacked = x.JmpRel32Placeholder();
                x.PatchRel32(directSpr, x.Position);
                x.PatchRel32(directSpr2, x.Position);
                x.And32Imm(RDX, 0x3FFF);
                x.MovReg32Reg32(RAX, RDX);
                x.Add32RegReg(RAX, R9);
                x.Cmp32Imm(RAX, 0x4000);
                dtManaged.Add(x.JaRel32Placeholder());
                x.MovReg64Imm64(RAX, scratchpad);
                x.PatchRel32(directBacked, x.Position);
                x.Add64RegReg(RDX, RAX);                                     // the words
                x.Mov32(R8, RBX, sDirectHl);
                x.MovReg64Imm64(R11, sched);
                x.MovMem32Imm32(R11, 20, 0);
                x.CallReg(R10);
                x.MovReg64Imm64(R11, sched);
                x.MovMem32Imm32(R11, 20, 1);
                x.Cmp32Imm(RAX, 0);
                dtManaged.Add(x.JzRel32Placeholder());                       // declined, nothing touched
                // Sent: the branch's bookkeeping, then its whole-transfer tail.
                x.MovMem32Imm32(RBX, sLatchedThisInput, 0);
                x.Mov32(RCX, RBP, D_Qwc);
                x.Mov64(RAX, RBX, sDirectQwords);
                x.Add64RegReg(RAX, RCX);
                x.MovMem64(RBX, sDirectQwords, RAX);
                x.Mov32(RAX, RBX, sDirectQwc);
                x.Sub32RegReg(RAX, RCX);
                x.MovMem32(RBX, sDirectQwc, RAX);
                x.MovReg32Reg32(RDX, RAX);
                x.MovReg32Imm32(R8, 0xFF);
                x.Cmp32Imm(RDX, 0xFF);
                x.Cmovg32RegReg(RDX, R8);
                x.MovMem32(RBX, St.Num, RDX);
                x.Cmp32Imm(RAX, 0);
                int directOpen = x.JnzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.PendingDirect, 0);
                x.MovMem32Imm32(RBX, sDirectHl, 0);
                x.PatchRel32(directOpen, x.Position);
                x.MovMem32(RBX, sLastAccepted, RCX);
                x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 0);
                x.MovMem32Imm32(RBX, sSourcePause, 0);
                x.Mov32(RAX, RBX, St.PendingCommandWords);
                x.Or32(RAX, RBX, St.PendingDirect);
                x.Xor32RegReg(RDX, RDX);
                x.Cmp32Imm(RAX, 0);
                int vpsIdle = x.JzRel32Placeholder();
                x.MovReg32Imm32(RDX, 1);                                     // STAT_VPS_WAIT
                x.PatchRel32(vpsIdle, x.Position);
                x.MovMem32(RBX, St.Vps, RDX);
                Commit();
                x.MovReg32Imm32(RAX, 1);
                dtRet.Add(x.JmpRel32Placeholder());
                x.PatchRel32(noOpenDirect, x.Position);
            }
            // The direct path's conditions, before any write (TryProcessContiguousDmaDirect;
            // an open DIRECT, retained input and the synchronised states go to managed code).
            x.Mov32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Or32(RAX, RBX, St.DeferredWaitForVu);
            x.Or32(RAX, RBX, sGifWait);
            x.Or32(RAX, RBX, St.StalledStop);
            x.Or32(RAX, RBX, St.StalledForceBreak);
            x.Or32(RAX, RBX, St.StalledInterrupt);
            x.Cmp32Imm(RAX, 0);
            dtManaged.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBP, D_Qwc);
            x.Cmp32Imm(RAX, 1024);
            dtManaged.Add(x.JaRel32Placeholder());
            x.Mov32(RCX, RBP, D_Madr);
            Align(RCX);
            // scratch: the SPR bit, or 0x10000000..0x10004000
            x.MovMem32Imm32(RBP, D_Scratch, 1);
            x.Test32Imm(RCX, unchecked((int)0x80000000u));
            int isScratch = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RDX, RCX);
            x.Sub32Imm(RDX, 0x10000000);
            x.Cmp32Imm(RDX, 0x4000);
            int isScratch2 = x.JbRel32Placeholder();
            x.MovMem32Imm32(RBP, D_Scratch, 0);
            x.Cmp32Imm(RCX, 0x01FFFFFF);
            dtManaged.Add(x.JaRel32Placeholder());
            x.MovMem32(RBP, D_ByteOffset, RCX);
            x.Shl32Imm(RAX, 4);
            x.Add32RegReg(RAX, RCX);
            x.Cmp32Imm(RAX, 0x02000000);
            dtManaged.Add(x.JaRel32Placeholder());
            x.MovReg64Imm64(RSI, eeRam);
            int haveBacking = x.JmpRel32Placeholder();
            x.PatchRel32(isScratch, x.Position);
            x.PatchRel32(isScratch2, x.Position);
            x.And32Imm(RCX, 0x3FFF);
            x.MovMem32(RBP, D_ByteOffset, RCX);
            x.Shl32Imm(RAX, 4);
            x.Add32RegReg(RAX, RCX);
            x.Cmp32Imm(RAX, 0x4000);
            dtManaged.Add(x.JaRel32Placeholder());
            x.MovReg64Imm64(RSI, scratchpad);
            x.PatchRel32(haveBacking, x.Position);
            x.Add64RegReg(RSI, RCX);                                         // source
            x.Shr32Imm(RCX, 2);
            x.And32Imm(RCX, 3);
            x.MovMem32(RBP, D_StartSlot, RCX);
            // ---- accepted onto the direct path ----
            x.MovMem32Imm32(RBX, sSourcePause, 0);
            x.MovMem32Imm32(RBX, sLatchedThisInput, 0);
            x.MovMem32Imm32(RBX, sLastAccepted, 0);
            x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 1);
            x.MovReg64Imm64(RAX, vu1Run);
            x.Mov32(RAX, RAX, VuRunningOffset);
            x.MovMem32(RBX, St.VuExecuting, RAX);
            x.MovMem32Imm32(RBX, St.DeferredResumeScheduled, 0);
            x.Mov32(R12, RBP, D_Qwc);
            x.Shl32Imm(R12, 2);                                              // totalWords
            x.Xor32RegReg(RDI, RDI);                                         // wordIndex

            // ---- DirectLoop ----
            var dlLoopBack = new List<int>();
            var dlContinue = new List<int>();
            var dlRetain = new List<int>();
            var dlDrainedFalse = new List<int>();
            int dlLoop = x.Position;
            x.Cmp32RegReg(RDI, R12);
            int dlEnd = x.JgeRel32Placeholder();
            AnyStall(RAX);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Cmp32Imm(RAX, 0);
            dlContinue.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RBX, sPendingUnpack, 0);
            int notOpen = x.JzRel32Placeholder();
            // An open UNPACK whose whole payload is here: the parser's open-UNPACK entry.
            x.CmpMem32Imm8(RBX, St.UnpackPayloadOffset, 0);
            dlContinue.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBX, St.UnpackWordsRemaining);
            x.Cmp32Imm(RAX, 0);
            dlContinue.Add(x.JzRel32Placeholder());
            x.Cmp32(RAX, RBX, St.PendingCommandWords);
            dlContinue.Add(x.JnzRel32Placeholder());
            x.MovReg32Reg32(RDX, RAX);
            x.Shl64Imm(RDX, 2);
            x.Mov32(RCX, RBX, St.UnpackPayloadBytes);
            x.Movsxd32To64(RCX, RCX);
            x.Cmp64RegReg(RDX, RCX);
            dlContinue.Add(x.JgRel32Placeholder());
            x.MovReg32Reg32(RDX, RDI);
            x.Add32RegReg(RDX, RAX);
            x.Cmp32RegReg(RDX, R12);
            dlContinue.Add(x.JgRel32Placeholder());
            x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
            dlContinue.Add(x.JnzRel32Placeholder());
            x.Lea64(RCX, RSI, -4);
            x.Mov32(RDX, RBP, D_StartSlot);
            x.Add32Imm(RDX, 3);
            x.And32Imm(RDX, 3);
            x.MovReg32Reg32(R8, R12);
            x.Add32Imm(R8, 1);
            x.MovReg32Reg32(R9, RDI);
            x.Add32Imm(R9, 1);
            x.MovMem64Imm32(X64Reg.RSP, 0x20, 0);
            x.MovReg64Imm64(RAX, openUnpack);
            x.CallReg(RAX);
            x.Sub32Imm(RAX, 1);
            x.Cmp32RegReg(RAX, RDI);
            dlContinue.Add(x.JlRel32Placeholder());                          // declined: managed decode
            x.MovReg32Reg32(RDI, RAX);
            IfSynchronized(dlRetain);
            dlLoopBack.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notOpen, x.Position);
            // Any other open command (payload words, STROW, MPG) is the managed parser's.
            x.CmpMem32Imm8(RBX, St.PendingCommandWords, 0);
            dlContinue.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
            dlContinue.Add(x.JnzRel32Placeholder());
            x.MovReg64Reg64(RCX, RSI);
            x.Mov32(RDX, RBP, D_StartSlot);
            x.MovReg32Reg32(R8, R12);
            x.MovReg32Reg32(R9, RDI);
            x.MovMem64Imm32(X64Reg.RSP, 0x20, 0);
            x.MovReg64Imm64(RAX, parser);
            x.CallReg(RAX);
            x.Cmp32RegReg(RAX, RDI);
            int parserStopped = x.JeRel32Placeholder();
            x.MovReg32Reg32(RDI, RAX);
            IfSynchronized(dlRetain);
            dlLoopBack.Add(x.JmpRel32Placeholder());
            // A word the parser does not own: ProcessWord.
            x.PatchRel32(parserStopped, x.Position);
            x.Mov32BaseIndexScale4Disp32(RCX, RSI, RDI, 0);
            x.Mov32(RDX, RBP, D_StartSlot);
            x.Add32RegReg(RDX, RDI);
            x.And32Imm(RDX, 3);
            x.MovReg32Reg32(R8, R12);
            x.Sub32RegReg(R8, RDI);
            x.Sub32Imm(R8, 1);
            Managed(Vif.NativeVif1ProcessWordEntry);
            x.Add32Imm(RDI, 1);
            IfSynchronized(dlRetain);
            dlLoopBack.Add(x.JmpRel32Placeholder());
            foreach (int j in dlLoopBack) x.PatchRel32(j, dlLoop);

            // The rest of the transfer in managed DirectLoop (it ends DmaTransfer itself).
            foreach (int j in dlContinue) x.PatchRel32(j, x.Position);
            x.MovReg64Reg64(RCX, RSI);
            x.Mov32(RDX, RBP, D_Scratch);
            x.Mov32(R8, RBP, D_ByteOffset);
            x.Mov32(R9, RBP, D_StartSlot);
            x.MovMem32(X64Reg.RSP, 0x20, R12);
            x.MovMem32(X64Reg.RSP, 0x28, RDI);
            Managed(Vif.NativeVif1ContinueDirectTransferEntry);
            dtRet.Add(x.JmpRel32Placeholder());

            // RetainAfterSynchronizedCommand: the rest of the transfer into the retained input.
            foreach (int j in dlRetain) x.PatchRel32(j, x.Position);
            x.Cmp32RegReg(RDI, R12);
            int nothingLeft = x.JgeRel32Placeholder();
            x.Mov32(RAX, RBX, St.DeferredInputCount);
            x.Sub32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32Imm(RAX, 0);
            int retainNative = x.JzRel32Placeholder();
            // Live retained words to keep in front: AppendDeferredPointer moves them.
            x.Lea64BaseIndexScale4(RCX, RSI, RDI);
            x.Mov32(RDX, RBP, D_StartSlot);
            x.Add32RegReg(RDX, RDI);
            x.MovReg32Reg32(R8, R12);
            x.Sub32RegReg(R8, RDI);
            Managed(Vif.NativeVif1RetainEntry);
            int retained = x.JmpRel32Placeholder();
            x.PatchRel32(retainNative, x.Position);
            x.MovMem32Imm32(RBX, St.DeferredInputRead, 0);
            x.MovReg32Reg32(RCX, R12);
            x.Sub32RegReg(RCX, RDI);
            x.MovMem32(RBX, St.DeferredInputCount, RCX);
            x.Lea64BaseIndexScale4(R8, RSI, RDI);
            x.MovReg64Imm64(R9, stateBase + DeferredWordsOffset);
            x.MovReg64Imm64(R10, stateBase + DeferredSlotsOffset);
            x.Mov32(RAX, RBP, D_StartSlot);
            x.Add32RegReg(RAX, RDI);
            x.And32Imm(RAX, 3);
            // Four words at a time: one 16-byte copy, and their four slots as one dword --
            // (slot + k) & 3 for k = 0..3, the same four bytes every time round. The slot is
            // back where it started after four, so the word loop below takes the rest.
            x.Imul32RegRegImm32(RDX, RAX, 0x01010101);
            x.Add32Imm(RDX, 0x03020100);
            x.And32Imm(RDX, 0x03030303);
            int quad = x.Position;
            x.Cmp32Imm(RCX, 4);
            int quadsDone = x.JbRel32Placeholder();
            x.MovdquLoad(0, R8, 0);
            x.MovdquStore(R9, 0, 0);
            x.MovMem32(R10, 0, RDX);
            x.Add64Imm(R8, 16);
            x.Add64Imm(R9, 16);
            x.Add64Imm(R10, 4);
            x.Sub32Imm(RCX, 4);
            x.PatchRel32(x.JmpRel32Placeholder(), quad);
            x.PatchRel32(quadsDone, x.Position);
            x.Cmp32Imm(RCX, 0);
            int noTail = x.JzRel32Placeholder();
            int copy = x.Position;
            x.Mov32(RDX, R8, 0);
            x.MovMem32(R9, 0, RDX);
            x.MovMem8FromReg8(R10, 0, RAX);
            x.Add64Imm(R8, 4);
            x.Add64Imm(R9, 4);
            x.Add64Imm(R10, 1);
            x.Add32Imm(RAX, 1);
            x.And32Imm(RAX, 3);
            x.Sub32Imm(RCX, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), copy);
            x.PatchRel32(noTail, x.Position);
            x.PatchRel32(retained, x.Position);
            x.PatchRel32(nothingLeft, x.Position);
            SynchronizedStop(dlDrainedFalse);

            // The loop ran to the end of the transfer.
            x.PatchRel32(dlEnd, x.Position);
            x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
            x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
            int noLatch = x.JzRel32Placeholder();
            x.Mov32(RAX, RBX, St.PendingCommandWords);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, St.WaitingExecCommandValid);
            x.Cmp32Imm(RAX, 0);
            int noLatch2 = x.JnzRel32Placeholder();
            x.Xor32RegReg(RCX, RCX);
            Managed(Vif.NativeVif1LatchPendingInterruptEntry);
            x.PatchRel32(noLatch, x.Position);
            x.PatchRel32(noLatch2, x.Position);
            VpsAfter(countRetained: false);
            Commit();
            x.MovMem32Imm32(RBP, D_Drained, 1);
            int dlTail = x.JmpRel32Placeholder();
            foreach (int j in dlDrainedFalse) x.PatchRel32(j, x.Position);
            x.MovMem32Imm32(RBP, D_Drained, 0);
            x.PatchRel32(dlTail, x.Position);
            // DmaTransfer's tail: the whole transfer accepted.
            x.Mov32(RAX, RBP, D_Qwc);
            x.MovMem32(RBX, sLastAccepted, RAX);
            var notComplete = new List<int>();
            x.CmpMem32Imm8(RBP, D_Drained, 0); notComplete.Add(x.JzRel32Placeholder());
            x.Mov32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.DeferredWaitForVu);
            x.Or32(RAX, RBX, sGifWait);
            x.Cmp32Imm(RAX, 0); notComplete.Add(x.JnzRel32Placeholder());
            x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 0);
            x.MovMem32Imm32(RBX, sSourcePause, 0);
            x.MovReg32Imm32(RAX, 1);
            dtRet.Add(x.JmpRel32Placeholder());
            foreach (int j in notComplete) x.PatchRel32(j, x.Position);
            x.MovMem32Imm32(RBX, sSourcePause, 1);
            x.Xor32RegReg(RAX, RAX);
            dtRet.Add(x.JmpRel32Placeholder());

            // The whole transfer in managed DmaTransfer.
            foreach (int j in dtManaged) x.PatchRel32(j, x.Position);
            x.Mov32(RCX, RBP, D_Madr);
            x.Mov32(RDX, RBP, D_Qwc);
            x.Mov32(R8, RBP, W_Chcr);
            Managed(Vif.NativeVif1DmaTransferEntry);
            foreach (int j in dtRet) x.PatchRel32(j, x.Position);
            x.Add64Imm(X64Reg.RSP, TransferFrame);
            x.Ret();

            System.IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "VIF1 MFIFO walk",
                new[] { "walk", "DmaTransfer" }, new[] { 0, transferEntry });
            return code;
        }

        // CHCR.ASP from W_Asp, here and in the local CHCR.
        private static void EmitStoreAsp(X64Emitter x)
        {
            x.Mov32(RCX, RBP, W_Asp);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 4);
            x.Mov32(RAX, RBP, W_Chcr);
            x.And32Imm(RAX, ~0x30);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(RBP, W_Chcr, RAX);
            x.Mov32(RAX, R14, HwD1Chcr);
            x.And32Imm(RAX, ~0x30);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(R14, HwD1Chcr, RAX);
        }

        // TransferVifTagWords -> VifUnit.DmaTransferWords: the tag's upper two words, with
        // the CheckQueueCore(completeDma: false, maxWords: 2) pass over them. TW_Drained.
        private static void EmitTagWords(X64Emitter x, VifRuntimeState* state, nint parser,
            Action commit, Action<nint> managed, Action<X64Reg> anyStall,
            Action<bool> vpsAfter, Action<List<int>> synchronizedStop, Action<List<int>> retainedBlocked,
            long stateBase, long dmacNative, long eeRam, long vu1Run)
        {
            int sQueueProcessing = Off(nameof(VifRuntimeState.QueueProcessing));
            int sRefused = Off(nameof(VifRuntimeState.DmaRefusedDuringQueue));
            int sSourcePause = Off(nameof(VifRuntimeState.DmaSourceChainPause));
            int sLatchedThisInput = Off(nameof(VifRuntimeState.InterruptLatchedThisInput));
            int sTagWordsAccepted = Off(nameof(VifRuntimeState.LastDmaTagWordsAccepted));
            var done = new List<int>();
            var tail = new List<int>();
            var drainedFalse = new List<int>();

            x.Mov32(RCX, RBP, W_TagAddr);
            x.MovReg64Imm64(R8, eeRam);
            x.Mov32BaseIndexDisp(RAX, R8, RCX, 8);
            x.MovMem32(RBP, TW_W0, RAX);
            x.Mov32BaseIndexDisp(RAX, R8, RCX, 12);
            x.MovMem32(RBP, TW_W1, RAX);
            x.MovReg64Imm64(R10, dmacNative);
            x.Add32Imm(RCX, 8);
            x.MovMem32(R10, 0x58, RCX);                                      // LastVif1TransferMadr
            x.MovMem32Imm32(R10, 0x5C, 1);
            x.CmpMem32Imm8(RBX, sQueueProcessing, 0);
            int notRefused = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, sTagWordsAccepted, 0);
            x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 1);
            x.MovMem32Imm32(RBX, sSourcePause, 1);
            x.MovMem32Imm32(RBX, sRefused, 1);
            x.MovMem32Imm32(RBP, TW_Drained, 0);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notRefused, x.Position);
            // Retained input, a latched or launched command, a queued start, an open command,
            // a stall or a pending interrupt: managed DmaTransferWords, before any write.
            // Retained input in front of the words, behind a VU1 that has not stopped: the
            // drain returns at once and the words are not taken.
            var wholeManagedList = new List<int>();
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, St.DeferredInputCount);
            int noRetained = x.JgeRel32Placeholder();
            x.MovMem32Imm32(RBX, sLatchedThisInput, 0);
            x.MovMem32Imm32(RBX, sTagWordsAccepted, 0);
            retainedBlocked(wholeManagedList);
            x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 1);
            x.MovMem32Imm32(RBX, sSourcePause, 1);
            x.MovMem32Imm32(RBP, TW_Drained, 0);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(noRetained, x.Position);
            anyStall(RAX);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Or32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.QueuedVuCount);
            x.Or32(RAX, RBX, St.PendingInterruptStall);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, St.PendingCommandWords);
            x.Cmp32Imm(RAX, 0);
            int wholeManaged2 = x.JnzRel32Placeholder();
            x.MovMem32Imm32(RBX, sLatchedThisInput, 0);
            x.MovMem32Imm32(RBX, sTagWordsAccepted, 0);
            // EnsureDeferredCapacity(2) on an empty FIFO, then the two words in slots 2 and 3.
            x.MovReg64Imm64(R9, stateBase + DeferredWordsOffset);
            x.MovReg64Imm64(R10, stateBase + DeferredSlotsOffset);
            x.Mov32(RAX, RBP, TW_W0);
            x.MovMem32(R9, 0, RAX);
            x.Mov32(RAX, RBP, TW_W1);
            x.MovMem32(R9, 4, RAX);
            x.MovMem8Imm8(R10, 0, 2);
            x.MovMem8Imm8(R10, 1, 3);
            x.MovMem32Imm32(RBX, St.DeferredInputRead, 0);
            x.MovMem32Imm32(RBX, St.DeferredInputCount, 2);
            x.MovMem32Imm32(RBX, sTagWordsAccepted, 1);
            // CheckQueueCore's prologue.
            x.MovReg64Imm64(RAX, vu1Run);
            x.Mov32(RAX, RAX, VuRunningOffset);
            x.MovMem32(RBX, St.VuExecuting, RAX);
            x.MovMem32Imm32(RBX, St.DeferredResumeScheduled, 0);
            x.MovMem32Imm32(RBP, TW_Processed, 0);
            var loopBack = new List<int>();
            var stopped = new List<int>();
            int loop = x.Position;
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, St.DeferredInputCount);
            int loopEnd = x.JgeRel32Placeholder();
            x.CmpMem32Imm8(RBP, TW_Processed, 2);
            int loopEnd2 = x.JgeRel32Placeholder();
            // An open command, a stall or a pending interrupt: the rest of the pass in managed.
            anyStall(RAX);
            x.Or32(RAX, RBX, St.PendingInterruptStall);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, St.PendingCommandWords);
            x.Cmp32Imm(RAX, 0);
            int continueManaged = x.JnzRel32Placeholder();
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.MovReg64Imm64(RCX, stateBase + DeferredWordsOffset);
            x.Lea64BaseIndexScale4(RCX, RCX, RAX);
            x.MovReg64Imm64(RDX, stateBase + DeferredSlotsOffset);
            x.Add64RegReg(RDX, RAX);
            x.MovMem64(X64Reg.RSP, 0x20, RDX);
            x.Mov32(R8, RBX, St.DeferredInputCount);
            x.Sub32RegReg(R8, RAX);
            x.MovReg32Imm32(RDX, 2);
            x.Sub32(RDX, RBP, TW_Processed);
            x.Cmp32RegReg(R8, RDX);
            int availOk = x.JleRel32Placeholder();
            x.MovReg32Reg32(R8, RDX);
            x.PatchRel32(availOk, x.Position);
            x.Xor32RegReg(RDX, RDX);
            x.Xor32RegReg(R9, R9);
            x.MovReg64Imm64(RAX, parser);
            x.CallReg(RAX);
            x.Cmp32Imm(RAX, 0);
            int parsedNone = x.JzRel32Placeholder();
            // read += parsed, processed += parsed: both began at 0 with the two words, so
            // processed is the read cursor throughout this pass.
            x.Add32(RAX, RBX, St.DeferredInputRead);
            x.MovMem32(RBX, St.DeferredInputRead, RAX);
            x.MovMem32(RBP, TW_Processed, RAX);
            x.Mov32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Cmp32Imm(RAX, 0);
            stopped.Add(x.JnzRel32Placeholder());
            loopBack.Add(x.JmpRel32Placeholder());
            // A word the parser does not own: ProcessWord (the read cursor steps first).
            x.PatchRel32(parsedNone, x.Position);
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.MovReg64Imm64(R8, stateBase + DeferredWordsOffset);
            x.Mov32BaseIndexScale4Disp32(RCX, R8, RAX, 0);
            x.MovReg64Imm64(R8, stateBase + DeferredSlotsOffset);
            x.Add64RegReg(R8, RAX);
            x.Movzx32FromMem8(RDX, R8, 0);
            x.And32Imm(RDX, 3);
            x.Add32Imm(RAX, 1);
            x.MovMem32(RBX, St.DeferredInputRead, RAX);
            x.MovReg32Imm32(R8, -1);
            managed(Vif.NativeVif1ProcessWordEntry);
            x.Mov32(RAX, RBP, TW_Processed);
            x.Add32Imm(RAX, 1);
            x.MovMem32(RBP, TW_Processed, RAX);
            x.Mov32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Cmp32Imm(RAX, 0);
            stopped.Add(x.JnzRel32Placeholder());
            loopBack.Add(x.JmpRel32Placeholder());
            foreach (int j in loopBack) x.PatchRel32(j, loop);

            foreach (int j in stopped) x.PatchRel32(j, x.Position);
            synchronizedStop(drainedFalse);

            x.PatchRel32(continueManaged, x.Position);
            x.MovReg32Imm32(RCX, 2);
            x.Sub32(RCX, RBP, TW_Processed);
            managed(Vif.NativeVif1ContinueTransferWordsEntry);
            x.MovMem32(RBP, TW_Drained, RAX);
            done.Add(x.JmpRel32Placeholder());

            foreach (int j in wholeManagedList) x.PatchRel32(j, x.Position);
            x.PatchRel32(wholeManaged2, x.Position);
            x.Mov32(RCX, RBP, TW_W0);
            x.Mov32(RDX, RBP, TW_W1);
            x.Mov32(R8, RBP, W_TagAddr);
            managed(Vif.NativeVif1DmaTransferWordsEntry);
            x.MovMem32(RBP, TW_Drained, RAX);
            done.Add(x.JmpRel32Placeholder());

            // The pass ran out of words (or of its two).
            x.PatchRel32(loopEnd, x.Position);
            x.PatchRel32(loopEnd2, x.Position);
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, St.DeferredInputCount);
            int notEmpty = x.JlRel32Placeholder();
            x.MovMem32Imm32(RBX, St.DeferredInputRead, 0);
            x.MovMem32Imm32(RBX, St.DeferredInputCount, 0);
            x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
            x.PatchRel32(notEmpty, x.Position);
            x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
            int noLatch = x.JzRel32Placeholder();
            x.Mov32(RAX, RBX, St.PendingCommandWords);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, St.WaitingExecCommandValid);
            x.Cmp32Imm(RAX, 0);
            int noLatch2 = x.JnzRel32Placeholder();
            x.Xor32RegReg(RCX, RCX);
            managed(Vif.NativeVif1LatchPendingInterruptEntry);
            x.PatchRel32(noLatch, x.Position);
            x.PatchRel32(noLatch2, x.Position);
            vpsAfter(false);
            commit();
            x.MovMem32Imm32(RBP, TW_Drained, 1);
            tail.Add(x.JmpRel32Placeholder());
            foreach (int j in drainedFalse) x.PatchRel32(j, x.Position);
            x.MovMem32Imm32(RBP, TW_Drained, 0);
            foreach (int j in tail) x.PatchRel32(j, x.Position);
            // DmaTransferWords' tail.
            x.CmpMem32Imm8(RBP, TW_Drained, 0);
            int drained = x.JnzRel32Placeholder();
            x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 1);
            x.MovMem32Imm32(RBX, sSourcePause, 1);
            int tailDone = x.JmpRel32Placeholder();
            x.PatchRel32(drained, x.Position);
            x.MovMem32Imm32(RBX, sSourcePause, 0);
            x.PatchRel32(tailDone, x.Position);
            foreach (int j in done) x.PatchRel32(j, x.Position);
        }
    }
}
