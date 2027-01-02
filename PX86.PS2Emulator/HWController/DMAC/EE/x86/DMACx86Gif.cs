using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  DMA channel 2 (GIF / PATH3), emitted: normal, interleave and source-chain mode
    //  (REFE/CNT/NEXT/REF/REFS/CALL/RET/END, TTE, the REFS stall, TIE), the MFIFO drain
    //  (the GIF as drain channel), every payload into the PATH3 ring with one drain per
    //  activation, completion held until PATH3 has taken the transfer, the atomic retry,
    //  a bus error (the channel aborted, D_STAT.BEIS), VU1 brought level first (an
    //  XGKICK that already happened queues ahead of this transfer).
    //
    //  The handler: ECX 2, EDX resume; EAX 1 when the DMAC completes the transfer.
    // ============================================================================
    internal static unsafe partial class DmacNative
    {
        private const int NQwordsToDevice2 = 0x60 + 2 * 8;
        private const int NMaxVifGif = 0x100, NOverBudget = 0x108, NOd1 = 0x110, NOd2 = 0x118;
        private static readonly int SAwaitingRetire = S(nameof(Dmac.DmacState.GifDmaAwaitingPath3Retirement));
        private static readonly int SFinishAfterRetire = S(nameof(Dmac.DmacState.GifDmaFinishAfterRetirement));
        private static readonly int STerminalResumeChcr = S(nameof(Dmac.DmacState.TerminalResumeChcr));
        private static readonly int STerminalResumeTadr = S(nameof(Dmac.DmacState.TerminalResumeTadr));
        private static readonly int GP3Count = (int)Marshal.OffsetOf<GifRuntimeState>(nameof(GifRuntimeState.Path3Count));
        private static readonly int GP3DrainWake = (int)Marshal.OffsetOf<GifRuntimeState>(nameof(GifRuntimeState.Path3DrainWake));

        private const uint Spr = 0x80000000u;
        private const int MainSize = 0x02000000, QwordMask = 0x1FFFFFF0;

        // The handler's frame while it runs (a bus error unwinds to it).
        private static readonly long* AbortCell = (long*)NativeMemory.AllocZeroed(8);
        // A wrapped or out-of-RAM payload is gathered here first (QWC is 16 bits).
        internal static readonly byte* GatherBuffer = (byte*)NativeMemory.AlignedAlloc(0x10000 * 16, 64);
        // VU1 for the level-up before a transfer: [0] its RuntimeState (0: none yet),
        // [1] the sync to call, [2] nonzero: call it without the level test (VU1 on its own
        // thread, or the sync not resolved yet).
        internal static readonly long* Vu1SyncCells = (long*)NativeMemory.AllocZeroed(4, 8);

        private static readonly int Vu1Running = (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VU1.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.Running));
        private static readonly int Vu1Count = (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VU1.RuntimeState>(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.Count));

        // The VU1 sync the gate calls until resolved: VU1's own native sync for the mode it
        // runs in (kept while VU1 is not on its own thread), then the sync.
        [UnmanagedCallersOnly]
        private static void SyncVu1Resolve()
        {
            Vif vif = Vif.instance;
            PX86.PS2Emulator.VU.VU1.VU1 vu1 = Vif.LinkedVu1;
            if (vif != null && vu1 != null && !vif.vu1Threaded)
            {
                long target = vif.vu1CdMode ? (long)vu1.SyncX86 :
                    vif.vu1SmartVuMode ? (long)vu1.SmartSyncX86 :
                    vif.vu1SmartV2Mode ? (long)vu1.SmartV2SyncX86 : 0;
                if (target != 0)
                {
                    Vu1SyncCells[0] = (long)vu1.runState;
                    Vu1SyncCells[1] = target;
                    Vu1SyncCells[2] = 0;
                }
            }
            Vif.SyncVu1ToEe();
        }

        // Whenever VU1 is (re)linked: resolved again on the next transfer.
        internal static void ResetVu1Sync()
        {
            Vu1SyncCells[0] = 0;
            Vu1SyncCells[1] = (long)(delegate* unmanaged<void>)&SyncVu1Resolve;
            Vu1SyncCells[2] = 1;
        }

        // Frame locals.
        private const int GTagLo = 32, GNext = 40, GNextAfter = 44, GQ = 48, GId = 52, GAddr = 56, GPost = 60,
            GSafety = 64, GDone = 68, GSavedAbort = 72, GBefore = 80, GFrame = 0x58;

        internal static void BuildGifChannel()
        {
            ResetVu1Sync();
            var x = new X64Emitter();
            long hwRegs = SprKickX86.HwRegsAddress;
            long ram = (long)X86.NativeHelpers.EeRamPtr;
            long spr = (long)X86.NativeHelpers.EeScratchpadPtr;
            long copy = X86.NativeHelpers.CopyRoutine;

            var sTransfer = new Sub();
            var sGather = new Sub();
            var sRead = new Sub();
            var sFinishAtRetire = new Sub();
            var sMfifoTransfer = new Sub();
            var sWrap = new Sub();
            var sTagEnds = new Sub();
            var sRemember = new Sub();
            var sStall = new Sub();
            var abort = new Sub();

            // ================= the handler =================
            int eHandler = x.Position;
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.SubRspImm32(GFrame);
            x.MovReg64Imm64(R15, (long)Dmac.S);
            x.MovReg64Imm64(R14, hwRegs);
            x.MovReg64Imm64(R13, (long)Dmac.Native);
            x.MovReg64Imm64(R12, (long)GIFx86.CurrentState);
            x.Mov64(R12, R12, 0);
            x.MovReg64Imm64(RAX, (long)AbortCell);
            x.Mov64(RCX, RAX, 0);
            x.MovMem64(X64Reg.RSP, GSavedAbort, RCX);
            x.MovReg64Reg64(RCX, X64Reg.RSP);
            x.MovMem64(RAX, 0, RCX);
            var result = new List<int>();                               // EAX the result
            var ret0 = new List<int>();
            var ret1 = new List<int>();

            x.Mov64(RAX, R13, NQwordsToDevice2);
            x.MovMem64(X64Reg.RSP, GBefore, RAX);

            // The whole payload already queued: done once PATH3 has taken it.
            x.CmpMem8Imm8(R15, SGifDrainWait, 0);
            int notWaiting = x.JeRel32Placeholder();
            x.CmpMem32Imm8(R12, GP3Count, 0); ret0.Add(x.JnzRel32Placeholder());
            x.MovMem8Imm8(R15, SGifDrainWait, 0);
            ret1.Add(x.JmpRel32Placeholder());
            Here(x, notWaiting);

            // VU1 level first.
            {
                x.MovReg64Imm64(RBX, (long)Vu1SyncCells);
                x.CmpMem64Imm8(RBX, 16, 0);
                int call = x.JnzRel32Placeholder();
                x.Mov64(RAX, RBX, 0);
                x.Test64RegReg(RAX, RAX);
                int skip = x.JzRel32Placeholder();
                x.CmpMem32Imm8(RAX, Vu1Running, 0);
                int skip2 = x.JzRel32Placeholder();
                x.MovReg64Imm64(RCX, (long)IntcNative.Ptr);
                x.Mov64(RCX, RCX, 8);                                     // the EE's COP0 registers
                x.Mov32(RCX, RCX, 9 * 4);                                 // COUNT
                x.Cmp32(RCX, RAX, Vu1Count);
                int skip3 = x.JeRel32Placeholder();
                Here(x, call);
                x.Mov64(RAX, RBX, 8);
                x.CallReg(RAX);
                Here(x, skip, skip2, skip3);
            }

            // ---- RunGifDma: ESI the CHCR ----
            x.Mov32(RSI, R14, 0xA000);
            {
                // A completed transfer still retiring from the GIF: nothing is read again.
                x.CmpMem8Imm8(R15, SAwaitingRetire, 0);
                int notAwaiting = x.JeRel32Placeholder();
                x.CmpMem32Imm8(R12, GP3Count, 0);
                int retired = x.JeRel32Placeholder();
                EmitAtomic2(x);
                ret0.Add(x.JmpRel32Placeholder());
                Here(x, retired);
                x.MovMem8Imm8(R15, SAwaitingRetire, 0);
                x.Movzx32FromMem8(RAX, R15, SFinishAfterRetire);
                x.MovMem8Imm8(R15, SFinishAfterRetire, 0);
                x.Test32RegReg(RAX, RAX);
                ret1.Add(x.JzRel32Placeholder());
                EmitGifCell(x, 3);                                        // FinishPath3Dma
                ret1.Add(x.JmpRel32Placeholder());
                Here(x, notAwaiting);
            }
            x.MovReg32Reg32(RDI, RSI);
            x.Shr32Imm(RDI, 2);
            x.And32Imm(RDI, 3);                                           // the mode
            x.Cmp32Imm(RDI, 1);
            int notChain = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R13, NMfifoDrain, 2);
            int toMfifo = x.JeRel32Placeholder();
            int toChain = x.JmpRel32Placeholder();
            Here(x, notChain);
            x.Cmp32Imm(RDI, 3); ret1.Add(x.JeRel32Placeholder());       // undefined: ends
            EmitGifCell(x, 4);                                            // CanAcceptPath3Dma
            x.Test32RegReg(RAX, RAX); ret0.Add(x.JzRel32Placeholder());
            x.Cmp32Imm(RDI, 2);
            int interleave = x.JeRel32Placeholder();
            // Normal: the whole payload, drained at once.
            x.Mov32(RCX, R14, 0xA010);
            x.Mov32(RDX, R14, 0xA020);
            x.MovReg32Imm32(R8, 1);
            sTransfer.Call(x);
            x.Xor32RegReg(RCX, RCX);
            sFinishAtRetire.Call(x);
            result.Add(x.JmpRel32Placeholder());

            // Interleave: SQWC.TQWC qwords at a time, SQWC.SQWC skipped between.
            Here(x, interleave);
            {
                x.Mov32(RBX, R14, 0xA010);                               // address
                x.Mov32(RBP, R14, 0xA020);                               // remaining
                x.Mov32(RDI, R14, 0xE030);
                x.Shr32Imm(RDI, 16);
                x.And32Imm(RDI, 0xFF);                                     // TQWC
                x.Test32RegReg(RDI, RDI);
                int sliced = x.JnzRel32Placeholder();
                x.Test32RegReg(RBP, RBP);
                int empty = x.JzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Reg32(RDX, RBP);
                x.MovReg32Imm32(R8, 1);
                sTransfer.Call(x);
                Here(x, empty);
                int toFinish = x.JmpRel32Placeholder();
                Here(x, sliced);
                x.Test32RegReg(RBP, RBP);
                int none = x.JzRel32Placeholder();
                int top = x.Position;
                x.MovReg32Reg32(RDX, RBP);
                x.Cmp32RegReg(RDX, RDI);
                int k = x.JbeRel32Placeholder();
                x.MovReg32Reg32(RDX, RDI);
                Here(x, k);
                x.MovMem32(X64Reg.RSP, GQ, RDX);
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(R8, R8);
                sTransfer.Call(x);
                x.Mov32(RDX, X64Reg.RSP, GQ);
                x.Sub32RegReg(RBP, RDX);
                x.Mov32(RAX, R14, 0xE030);
                x.And32Imm(RAX, 0xFF);
                x.Add32RegReg(RAX, RDX);
                x.Shl32Imm(RAX, 4);
                x.Add32RegReg(RBX, RAX);
                x.Test32RegReg(RBP, RBP);
                x.PatchRel32(x.JnzRel32Placeholder(), top);
                Here(x, none);
                EmitGifCell(x, 2);                                        // DrainInline
                Here(x, toFinish);
                x.MovReg32Imm32(RCX, 1);
                sFinishAtRetire.Call(x);
                result.Add(x.JmpRel32Placeholder());
            }

            // ---- source chain, plain and as the MFIFO drain ----
            var stalled = new List<int>();
            for (int mf = 0; mf < 2; mf++)
            {
                bool mfifo = mf == 1;
                Here(x, mfifo ? toMfifo : toChain);
                if (!mfifo)
                {
                    // A resumed QWC first, then that tag's own end.
                    x.Mov32(RDX, R14, 0xA020);
                    x.Test32RegReg(RDX, RDX);
                    int noQwc = x.JzRel32Placeholder();
                    x.Mov32(RCX, R14, 0xA010);
                    x.MovReg32Imm32(R8, 1);
                    sTransfer.Call(x);
                    x.MovReg32Reg32(RCX, RSI);
                    x.MovReg32Reg32(RDX, RSI);
                    sTagEnds.Call(x);
                    x.Test32RegReg(RAX, RAX);
                    int goesOn = x.JzRel32Placeholder();
                    sRemember.Call(x);
                    x.MovReg32Imm32(RCX, 1);
                    sFinishAtRetire.Call(x);
                    result.Add(x.JmpRel32Placeholder());
                    Here(x, noQwc, goesOn);
                }
                x.Mov32(RBX, R14, 0xA030);                               // the tag address
                x.MovReg32Reg32(RDI, RSI);
                x.Shr32Imm(RDI, 4);
                x.And32Imm(RDI, 3);                                       // ASP
                x.MovMem32Imm32(X64Reg.RSP, GDone, 0);
                x.MovMem32Imm32(X64Reg.RSP, GSafety, 0);
                int loop = x.Position;
                var loopEnd = new List<int>();
                x.CmpMem32Imm8(X64Reg.RSP, GDone, 0); loopEnd.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, X64Reg.RSP, GSafety);
                x.Add32Imm(RAX, 1);
                x.MovMem32(X64Reg.RSP, GSafety, RAX);
                x.Cmp32Imm(RAX, 4096); loopEnd.Add(x.JgRel32Placeholder());
                if (mfifo)
                {
                    x.MovReg32Reg32(RCX, RBX);
                    sWrap.Call(x);
                    x.MovReg32Reg32(RBX, RAX);
                    // Nothing in the ring: MFIFO empty, the channel waits for the producer.
                    EmitQwcInMfifo(x);
                    x.Test32RegReg(RAX, RAX);
                    int avail = x.JnzRel32Placeholder();
                    x.MovReg32Imm32(RAX, 1 << 14);
                    x.Or32MemReg(R14, 0xE010, RAX);
                    EmitCheckInterrupt(x);
                    x.MovMem32(R14, 0xA030, RBX);
                    x.MovMem32Imm32(R14, 0xA020, 0);
                    EmitGifCell(x, 2);
                    ret0.Add(x.JmpRel32Placeholder());
                    Here(x, avail);
                }
                else
                {
                    EmitAlign(x, RBX, RAX);
                    x.MovReg32Reg32(RBX, RAX);
                }
                // The tag.
                x.MovReg32Reg32(RCX, RBX);
                sRead.Call(x);
                x.MovMem64(X64Reg.RSP, GTagLo, RAX);
                x.MovReg32Reg32(RCX, RAX);
                x.And32Imm(RCX, 0xFFFF);
                x.MovMem32(X64Reg.RSP, GQ, RCX);
                x.MovReg32Reg32(RCX, RAX);
                x.Shr32Imm(RCX, 28);
                x.And32Imm(RCX, 7);
                x.MovMem32(X64Reg.RSP, GId, RCX);
                x.MovReg64Reg64(RCX, RAX);
                x.Shr64Imm(RCX, 32);
                EmitAlign(x, RCX, RDX);
                x.MovMem32(X64Reg.RSP, GAddr, RDX);
                if (mfifo)
                {
                    x.Lea32(RCX, RBX, 16);
                    sWrap.Call(x);
                    x.MovMem32(X64Reg.RSP, GNext, RAX);
                    x.Mov32(RCX, X64Reg.RSP, GQ);
                    x.Shl32Imm(RCX, 4);
                    x.Add32RegReg(RCX, RBX);
                    x.Add32Imm(RCX, 16);
                    sWrap.Call(x);
                    x.MovMem32(X64Reg.RSP, GNextAfter, RAX);
                }
                // TADR, QWC; the tag latched into CHCR[31:16] (and the request's copy).
                x.MovMem32(R14, 0xA030, RBX);
                x.Mov32(RCX, X64Reg.RSP, GQ);
                x.MovMem32(R14, 0xA020, RCX);
                x.Mov32(RCX, X64Reg.RSP, GTagLo);
                x.And32Imm(RCX, unchecked((int)0xFFFF0000));
                x.Mov32(RDX, R14, 0xA000);
                x.And32Imm(RDX, 0xFFFF);
                x.Or32RegReg(RDX, RCX);
                x.MovMem32(R14, 0xA000, RDX);
                x.Mov32(RDX, R15, SActiveMask);
                x.Or32(RDX, R15, SPendingMask);
                x.Test32Imm(RDX, 4);
                int noBlock = x.JzRel32Placeholder();
                int blockChcr = SBlocks + 2 * RSize + RChcr;
                x.Mov32(RDX, R15, blockChcr);
                x.And32Imm(RDX, 0xFFFF);
                x.Or32RegReg(RDX, RCX);
                x.MovMem32(R15, blockChcr, RDX);
                Here(x, noBlock);
                // TTE: the tag's upper half (when the program put data there) to the GIF.
                x.Test32Imm(RSI, 0x40);
                int noTte = x.JzRel32Placeholder();
                x.Lea32(RCX, RBX, 8);
                sRead.Call(x);
                x.Test64RegReg(RAX, RAX);
                int noTte2 = x.JzRel32Placeholder();
                x.MovReg64Reg64(RCX, RAX);
                x.Xor32RegReg(RDX, RDX);
                EmitGifCell(x, 1);
                Here(x, noTte, noTte2);

                // ---- by tag ID ----
                var after = new List<int>();
                var ids = new int[8];
                x.Mov32(RAX, X64Reg.RSP, GId);
                for (int id = 0; id < 7; id++)
                {
                    x.Cmp32Imm(RAX, id);
                    ids[id] = x.JeRel32Placeholder();
                }
                ids[7] = x.JmpRel32Placeholder();

                // The payload after the tag (plain: R(BX)+16; MFIFO: in-ring from the next slot).
                void AfterTag()
                {
                    if (mfifo)
                    {
                        x.Mov32(RCX, X64Reg.RSP, GNext);
                        x.Mov32(RDX, X64Reg.RSP, GQ);
                        sMfifoTransfer.Call(x);
                        x.Mov32(RAX, X64Reg.RSP, GNextAfter);
                        x.MovMem32(X64Reg.RSP, GPost, RAX);
                    }
                    else
                    {
                        EmitIncrementImm(x, RBX, 16, RBP);                // the data
                        x.MovReg32Reg32(RCX, RBP);
                        x.Mov32(RDX, X64Reg.RSP, GQ);
                        x.Xor32RegReg(R8, R8);
                        sTransfer.Call(x);
                        x.Mov32(RDX, X64Reg.RSP, GQ);
                        x.Shl32Imm(RDX, 4);
                        EmitIncrementReg(x, RBP, RDX, RAX);
                        x.MovMem32(X64Reg.RSP, GPost, RAX);
                    }
                }
                // The payload at ADDR.
                void AtAddr()
                {
                    x.Mov32(RCX, X64Reg.RSP, GAddr);
                    x.Mov32(RDX, X64Reg.RSP, GQ);
                    x.Xor32RegReg(R8, R8);
                    sTransfer.Call(x);
                    x.Mov32(RCX, X64Reg.RSP, GAddr);
                    x.Mov32(RDX, X64Reg.RSP, GQ);
                    x.Shl32Imm(RDX, 4);
                    EmitIncrementReg(x, RCX, RDX, RAX);
                    x.MovMem32(X64Reg.RSP, GPost, RAX);
                }
                // The next tag is the qword after this one.
                void NextAfterTag()
                {
                    if (mfifo)
                        x.Mov32(RBX, X64Reg.RSP, GNext);
                    else
                    {
                        EmitIncrementImm(x, RBX, 16, RAX);
                        x.MovReg32Reg32(RBX, RAX);
                    }
                }
                void Done() => x.MovMem32Imm32(X64Reg.RSP, GDone, 1);

                // 0 REFE: from ADDR, then end.
                Here(x, ids[0]);
                AtAddr();
                NextAfterTag();
                Done();
                after.Add(x.JmpRel32Placeholder());
                // 1 CNT: after the tag; the next tag follows its payload.
                Here(x, ids[1]);
                AfterTag();
                x.Mov32(RBX, X64Reg.RSP, GPost);
                after.Add(x.JmpRel32Placeholder());
                // 2 NEXT: after the tag; the next tag at ADDR.
                Here(x, ids[2]);
                AfterTag();
                x.Mov32(RBX, X64Reg.RSP, GAddr);
                after.Add(x.JmpRel32Placeholder());
                // 3 REF, 4 REFS: from ADDR (REFS under stall control), then the next tag.
                Here(x, ids[3]);
                Here(x, ids[4]);
                x.Mov32(RCX, X64Reg.RSP, GAddr);
                x.Mov32(RDX, X64Reg.RSP, GQ);
                x.Mov32(R8, X64Reg.RSP, GId);
                sStall.Call(x);
                x.Test32RegReg(RAX, RAX);
                int noStall = x.JzRel32Placeholder();
                x.Mov32(RCX, X64Reg.RSP, GAddr);
                x.MovMem32(R14, 0xA010, RCX);
                x.MovMem32(R14, 0xA030, RBX);
                x.MovMem32Imm32(R14, 0xA020, 0);
                x.MovReg32Imm32(RAX, 1 << 13);
                x.Or32MemReg(R14, 0xE010, RAX);
                EmitCheckInterrupt(x);
                stalled.Add(x.JmpRel32Placeholder());
                Here(x, noStall);
                AtAddr();
                NextAfterTag();
                after.Add(x.JmpRel32Placeholder());
                // 5 CALL: after the tag; the return pushed, on at ADDR.
                Here(x, ids[5]);
                AfterTag();
                x.Cmp32Imm(RDI, 2);
                int overflow = x.JaeRel32Placeholder();
                x.Mov32(RAX, X64Reg.RSP, GPost);
                EmitAlign(x, RAX, RCX);
                EmitAsrAddress(x, RDX);
                x.MovMem32(RDX, 0, RCX);
                x.Add32Imm(RDI, 1);
                EmitStoreAsp(x);
                x.Mov32(RBX, X64Reg.RSP, GAddr);
                after.Add(x.JmpRel32Placeholder());
                Here(x, overflow);
                Done();
                after.Add(x.JmpRel32Placeholder());
                // 6 RET: after the tag; the return popped, or the end.
                Here(x, ids[6]);
                AfterTag();
                x.Test32RegReg(RDI, RDI);
                int retEnd = x.JzRel32Placeholder();
                x.Sub32Imm(RDI, 1);
                EmitStoreAsp(x);
                EmitAsrAddress(x, RDX);
                x.Mov32(RCX, RDX, 0);
                EmitAlign(x, RCX, RBX);
                after.Add(x.JmpRel32Placeholder());
                Here(x, retEnd);
                Done();
                after.Add(x.JmpRel32Placeholder());
                // 7 END: after the tag, then end.
                Here(x, ids[7]);
                x.Mov32(RAX, X64Reg.RSP, GId);
                x.Cmp32Imm(RAX, 7);
                int other = x.JnzRel32Placeholder();
                AfterTag();
                Done();
                after.Add(x.JmpRel32Placeholder());
                Here(x, other);                                           // (unreachable: ID is 3 bits)
                x.MovMem32(X64Reg.RSP, GPost, RBX);
                Done();

                // ---- after the tag: MADR, TADR, QWC 0; TIE; the end remembered ----
                Here(x, after);
                x.Mov32(RAX, X64Reg.RSP, GPost);
                if (mfifo)
                {
                    // In-ring postings (CNT/NEXT/CALL/RET/END) wrap; MADR is not aligned again.
                    x.Mov32(RCX, X64Reg.RSP, GId);
                    x.Test32RegReg(RCX, RCX);
                    int asIs = x.JzRel32Placeholder();
                    x.Cmp32Imm(RCX, 3);
                    int asIs2 = x.JeRel32Placeholder();
                    x.Cmp32Imm(RCX, 4);
                    int asIs3 = x.JeRel32Placeholder();
                    x.MovReg32Reg32(RCX, RAX);
                    sWrap.Call(x);
                    Here(x, asIs, asIs2, asIs3);
                    x.MovMem32(R14, 0xA010, RAX);
                    x.MovReg32Reg32(RCX, RBX);
                    sWrap.Call(x);
                    x.MovMem32(R14, 0xA030, RAX);
                }
                else
                {
                    EmitAlign(x, RAX, RCX);
                    x.MovMem32(R14, 0xA010, RCX);
                    EmitAlign(x, RBX, RCX);
                    x.MovMem32(R14, 0xA030, RCX);
                }
                x.MovMem32Imm32(R14, 0xA020, 0);
                x.Mov32(RAX, X64Reg.RSP, GTagLo);
                x.Test32Imm(RAX, unchecked((int)0x80000000));
                int noIrq = x.JzRel32Placeholder();
                x.Test32Imm(RSI, 0x80);
                int noIrq2 = x.JzRel32Placeholder();
                Done();
                Here(x, noIrq, noIrq2);
                x.CmpMem32Imm8(X64Reg.RSP, GDone, 0);
                int notDone = x.JzRel32Placeholder();
                x.Mov32(RCX, X64Reg.RSP, GTagLo);
                x.MovReg32Reg32(RDX, RSI);
                sTagEnds.Call(x);
                x.Test32RegReg(RAX, RAX);
                int noEnd = x.JzRel32Placeholder();
                sRemember.Call(x);
                Here(x, notDone, noEnd);
                x.PatchRel32(x.JmpRel32Placeholder(), loop);

                // ---- the walk's end: one drain; incomplete retries, complete holds for PATH3 ----
                Here(x, loopEnd);
                EmitGifCell(x, 2);
                x.CmpMem32Imm8(X64Reg.RSP, GDone, 0);
                int finished = x.JnzRel32Placeholder();
                EmitAtomic2(x);
                ret0.Add(x.JmpRel32Placeholder());
                Here(x, finished);
                x.MovReg32Imm32(RCX, 1);
                sFinishAtRetire.Call(x);
                result.Add(x.JmpRel32Placeholder());
            }
            // A REFS stall: one drain, incomplete.
            Here(x, stalled);
            EmitGifCell(x, 2);
            ret0.Add(x.JmpRel32Placeholder());

            // ---- the handler's tail: the transfer's size, the PATH3 hold, the retry ----
            Here(x, ret0);
            x.Xor32RegReg(RAX, RAX);
            int toTail = x.JmpRel32Placeholder();
            Here(x, ret1);
            x.MovReg32Imm32(RAX, 1);
            Here(x, toTail);
            Here(x, result);
            x.MovReg32Reg32(RBX, RAX);
            {
                // RecordVifGifAllAtOnceTransferBytes (diagnostic counters).
                x.Mov64(RAX, R13, NQwordsToDevice2);
                x.Sub64(RAX, X64Reg.RSP, GBefore);
                x.Shl64Imm(RAX, 4);
                x.Cmp64(RAX, R13, NMaxVifGif);
                int notMax = x.JbeRel32Placeholder();
                x.MovMem64(R13, NMaxVifGif, RAX);
                Here(x, notMax);
                x.Cmp64Imm(RAX, 16384);
                int od1 = x.JaeRel32Placeholder();
                x.Cmp64Imm(RAX, 16384 / 7);
                int notOd = x.JbRel32Placeholder();
                x.AddMem64Imm8(R13, NOd2, 1);
                x.AddMem64Imm8(R13, NOverBudget, 1);
                int recorded = x.JmpRel32Placeholder();
                Here(x, od1);
                x.AddMem64Imm8(R13, NOd1, 1);
                x.AddMem64Imm8(R13, NOverBudget, 1);
                Here(x, notOd, recorded);
            }
            var epilogue = new List<int>();
            x.Test32RegReg(RBX, RBX);
            int incomplete = x.JzRel32Placeholder();
            // Accepted into the PATH3 ring is not taken by the GIF: D2 ends when PATH3 has it.
            x.CmpMem32Imm8(R12, GP3Count, 0);
            int taken = x.JeRel32Placeholder();
            x.MovMem8Imm8(R15, SGifDrainWait, 1);
            x.MovMem32Imm32(R12, GP3DrainWake, 1);
            x.Xor32RegReg(RAX, RAX);
            epilogue.Add(x.JmpRel32Placeholder());
            Here(x, taken);
            x.MovReg32Imm32(RAX, 1);
            epilogue.Add(x.JmpRel32Placeholder());
            Here(x, incomplete);
            EmitGifCell(x, 4);
            x.Test32RegReg(RAX, RAX);
            int noRetry = x.JzRel32Placeholder();
            EmitAtomic2(x);
            Here(x, noRetry);
            x.Xor32RegReg(RAX, RAX);
            epilogue.Add(x.JmpRel32Placeholder());

            // ---- a bus error: back to the handler's frame, the channel aborted ----
            abort.Place(x);
            x.MovReg64Imm64(RAX, (long)AbortCell);
            x.Mov64(X64Reg.RSP, RAX, 0);
            EmitGifCell(x, 12);                                       // SettlePath3Lent
            x.MovReg32Imm32(RCX, 2);
            x.MovReg64Imm64(RAX, CancelEntry);
            x.CallReg(RAX);
            x.Mov32(RAX, R14, 0xA000);
            x.And32Imm(RAX, ~0x100);
            x.MovMem32(R14, 0xA000, RAX);
            x.MovReg32Imm32(RAX, 0x8000 | (1 << 2));
            x.Or32MemReg(R14, 0xE010, RAX);
            EmitCheckInterrupt(x);
            x.Xor32RegReg(RAX, RAX);

            Here(x, epilogue);
            x.MovReg64Imm64(RCX, (long)AbortCell);
            x.Mov64(RDX, X64Reg.RSP, GSavedAbort);
            x.MovMem64(RCX, 0, RDX);
            x.AddRspImm32(GFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            // ================= Transfer(ECX address, EDX qwords, R8D drain) =================
            sTransfer.Place(x);
            {
                var ret = new List<int>();
                x.Test32RegReg(RDX, RDX);
                int any = x.JnzRel32Placeholder();
                x.Ret();
                Here(x, any);
                x.Push(RBX); x.Push(RSI); x.Push(RDI);
                x.SubRspImm32(48);
                x.MovReg32Reg32(RSI, RDX);
                x.MovReg32Reg32(RDI, R8);
                x.Mov64(RAX, R13, NQwordsToDevice2);
                x.Add64RegReg(RAX, RDX);
                x.MovMem64(R13, NQwordsToDevice2, RAX);
                EmitAlign(x, RCX, RBX);                                    // EBX the address
                x.MovReg32Reg32(R9, RSI);
                x.Shl32Imm(R9, 4);                                         // bytes
                var gather = new List<int>();
                var enqueue = new List<int>();
                x.Test32Imm(RBX, unchecked((int)Spr));
                int sprAddr = x.JnzRel32Placeholder();
                x.Cmp32Imm(RBX, MainSize);
                int notMain = x.JaeRel32Placeholder();
                // Main RAM, contiguous: straight from it.
                x.MovReg32Reg32(RAX, RBX);
                x.Add64RegReg(RAX, R9);
                x.Cmp64Imm(RAX, MainSize); gather.Add(x.JaRel32Placeholder());
                x.MovReg64Imm64(RCX, ram);
                x.Add64RegReg(RCX, RBX);
                enqueue.Add(x.JmpRel32Placeholder());
                Here(x, notMain);
                x.Cmp32Imm(RBX, 0x10000000); gather.Add(x.JbRel32Placeholder());
                x.Cmp32Imm(RBX, 0x10004000); gather.Add(x.JaeRel32Placeholder());
                Here(x, sprAddr);
                // The scratchpad, contiguous: straight from it.
                x.MovReg32Reg32(RCX, RBX);
                x.And32Imm(RCX, 0x3FFF);
                x.MovReg32Reg32(RAX, RCX);
                x.Add32RegReg(RAX, R9);
                x.Cmp32Imm(RAX, 0x4000); gather.Add(x.JaRel32Placeholder());
                x.MovReg64Imm64(RAX, spr);
                x.Add64RegReg(RCX, RAX);
                enqueue.Add(x.JmpRel32Placeholder());
                Here(x, gather);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Reg32(RDX, RSI);
                sGather.Call(x);
                x.MovReg64Imm64(RCX, (long)GatherBuffer);
                Here(x, enqueue);
                // RCX the payload (a gathered one is outside guest memory), R9 its bytes.
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => x.MovReg32Reg32(RDX, R9), write: false);
                x.MovReg32Reg32(RDX, RSI);
                x.MovReg32Reg32(R8, RDI);
                EmitGifCell(x, 0);
                // MADR past the payload, QWC 0.
                x.MovReg32Reg32(RDX, RSI);
                x.Shl32Imm(RDX, 4);
                EmitIncrementReg(x, RBX, RDX, RAX);
                x.MovMem32(R14, 0xA010, RAX);
                x.MovMem32Imm32(R14, 0xA020, 0);
                x.AddRspImm32(48);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= Gather(ECX address, EDX qwords) into GatherBuffer =================
            sGather.Place(x);
            {
                x.Push(RBX); x.Push(RSI); x.Push(RDI);
                x.SubRspImm32(48);
                x.MovReg32Reg32(RBX, RCX);                                 // current
                x.MovReg32Reg32(RSI, RDX);
                x.Shl32Imm(RSI, 4);                                        // bytes left
                x.Xor32RegReg(RDI, RDI);                                   // destination offset
                int top = x.Position;
                var next = new List<int>();
                var fromSpr = new List<int>();
                x.Test32Imm(RBX, unchecked((int)Spr)); fromSpr.Add(x.JnzRel32Placeholder());
                x.Cmp32Imm(RBX, 0x10000000);
                int below = x.JbRel32Placeholder();
                x.Cmp32Imm(RBX, 0x10004000); fromSpr.Add(x.JbRel32Placeholder());
                abort.Jump(x);                                             // past the scratchpad: a bus error
                Here(x, below);
                x.Cmp32Imm(RBX, MainSize);
                int unpopulated = x.JaeRel32Placeholder();
                // Main RAM up to its end.
                x.MovReg32Imm32(R10, MainSize);
                x.Sub32RegReg(R10, RBX);
                x.Cmp32RegReg(R10, RSI);
                int k1 = x.JbeRel32Placeholder();
                x.MovReg32Reg32(R10, RSI);
                Here(x, k1);
                x.MovMem64(X64Reg.RSP, 32, R10);
                x.MovReg64Imm64(RCX, ram);
                x.MovReg32Reg32(RDX, RBX);
                x.MovReg64Imm64(R8, (long)GatherBuffer);
                x.MovReg32Reg32(R9, RDI);
                x.MovReg64Imm64(RAX, copy);
                x.CallReg(RAX);
                next.Add(x.JmpRel32Placeholder());
                // Unpopulated RAM reads zero.
                Here(x, unpopulated);
                x.MovReg32Imm32(R10, 0x10000000);
                x.Sub32RegReg(R10, RBX);
                x.Cmp32RegReg(R10, RSI);
                int k2 = x.JbeRel32Placeholder();
                x.MovReg32Reg32(R10, RSI);
                Here(x, k2);
                x.MovMem64(X64Reg.RSP, 32, R10);
                x.Push(RDI);
                x.MovReg64Imm64(RAX, (long)GatherBuffer);
                x.Add64RegReg(RDI, RAX);
                x.MovReg32Reg32(RCX, R10);
                x.Xor32RegReg(RAX, RAX);
                x.U8(0xF3); x.U8(0xAA);                                    // rep stosb
                x.Pop(RDI);
                next.Add(x.JmpRel32Placeholder());
                // The scratchpad up to its end.
                Here(x, fromSpr);
                x.MovReg32Reg32(RDX, RBX);
                x.And32Imm(RDX, 0x3FFF);
                x.MovReg32Imm32(R10, 0x4000);
                x.Sub32RegReg(R10, RDX);
                x.Cmp32RegReg(R10, RSI);
                int k3 = x.JbeRel32Placeholder();
                x.MovReg32Reg32(R10, RSI);
                Here(x, k3);
                x.MovMem64(X64Reg.RSP, 32, R10);
                x.MovReg64Imm64(RCX, spr);
                x.MovReg64Imm64(R8, (long)GatherBuffer);
                x.MovReg32Reg32(R9, RDI);
                x.MovReg64Imm64(RAX, copy);
                x.CallReg(RAX);
                // On by the chunk.
                Here(x, next);
                x.Mov32(R10, X64Reg.RSP, 32);
                x.Add32RegReg(RDI, R10);
                x.Sub32RegReg(RSI, R10);
                EmitIncrementReg(x, RBX, R10, RAX);
                x.MovReg32Reg32(RBX, RAX);
                x.Test32RegReg(RSI, RSI);
                x.PatchRel32(x.JnzRel32Placeholder(), top);
                x.AddRspImm32(48);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= Read(ECX address) -> RAX: a DMA tag's 64 bits =================
            sRead.Place(x);
            {
                var fromSpr = new List<int>();
                x.Test32Imm(RCX, unchecked((int)Spr)); fromSpr.Add(x.JnzRel32Placeholder());
                x.And32Imm(RCX, 0x1FFFFFFF);
                x.Cmp32Imm(RCX, MainSize);
                int notMain = x.JaeRel32Placeholder();
                x.MovReg64Imm64(RAX, ram);
                x.Add64RegReg(RAX, RCX);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 8); x.MovReg64Reg64(RCX, RAX); }, write: false);
                x.Mov64(RAX, RAX, 0);
                x.Ret();
                Here(x, notMain);
                x.Cmp32Imm(RCX, 0x10000000);
                int notZero = x.JaeRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                x.Ret();
                Here(x, notZero);
                x.Cmp32Imm(RCX, 0x10004000); fromSpr.Add(x.JbRel32Placeholder());
                abort.Jump(x);
                Here(x, fromSpr);
                x.And32Imm(RCX, 0x3FF8);
                x.MovReg64Imm64(RAX, spr);
                x.Add64RegReg(RAX, RCX);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 8); x.MovReg64Reg64(RCX, RAX); }, write: false);
                x.Mov64(RAX, RAX, 0);
                x.Ret();
            }

            // ================= FinishAtRetirement(ECX finishGs) -> EAX =================
            sFinishAtRetire.Place(x);
            {
                x.SubRspImm32(40);
                x.CmpMem32Imm8(R12, GP3Count, 0);
                int drained = x.JeRel32Placeholder();
                x.MovMem8Imm8(R15, SAwaitingRetire, 1);
                x.MovMem8FromReg8(R15, SFinishAfterRetire, RCX);
                EmitAtomic2(x);
                x.Xor32RegReg(RAX, RAX);
                int out1 = x.JmpRel32Placeholder();
                Here(x, drained);
                x.Test32RegReg(RCX, RCX);
                int noFinish = x.JzRel32Placeholder();
                EmitGifCell(x, 3);
                Here(x, noFinish);
                x.MovReg32Imm32(RAX, 1);
                Here(x, out1);
                x.AddRspImm32(40);
                x.Ret();
            }

            // ================= MfifoTransfer(ECX address, EDX qwords): split at the ring's end =================
            sMfifoTransfer.Place(x);
            {
                x.Push(RBX); x.Push(RSI);
                x.SubRspImm32(40);
                x.MovReg32Reg32(RSI, RDX);
                x.Test32RegReg(RSI, RSI);
                int none = x.JzRel32Placeholder();
                sWrap.Call(x);
                x.MovReg32Reg32(RBX, RAX);
                int top = x.Position;
                x.Mov32(RAX, R14, 0xE050);
                x.And32Imm(RAX, QwordMask);
                x.Mov32(RCX, R14, 0xE040);
                x.And32Imm(RCX, QwordMask);
                x.Add32RegReg(RAX, RCX);
                x.Add32Imm(RAX, 16);
                x.Sub32RegReg(RAX, RBX);
                x.Shr32Imm(RAX, 4);                                        // to the ring's end
                x.Test32RegReg(RAX, RAX);
                int some = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                Here(x, some);
                x.MovReg32Reg32(RDX, RSI);
                x.Cmp32RegReg(RDX, RAX);
                int k = x.JbeRel32Placeholder();
                x.MovReg32Reg32(RDX, RAX);
                Here(x, k);
                x.MovMem32(X64Reg.RSP, 32, RDX);
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(R8, R8);
                sTransfer.Call(x);
                x.Mov32(RDX, X64Reg.RSP, 32);
                x.Sub32RegReg(RSI, RDX);
                x.Shl32Imm(RDX, 4);
                x.Lea32BaseIndexDisp(RCX, RBX, RDX, 0);
                sWrap.Call(x);
                x.MovReg32Reg32(RBX, RAX);
                x.Test32RegReg(RSI, RSI);
                x.PatchRel32(x.JnzRel32Placeholder(), top);
                Here(x, none);
                x.AddRspImm32(40);
                x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= Wrap(ECX) -> EAX: an MFIFO ring address =================
            sWrap.Place(x);
            {
                x.Mov32(RDX, R14, 0xE040);
                x.And32Imm(RDX, QwordMask);
                x.MovReg32Reg32(RAX, RCX);
                x.Test32RegReg(RDX, RDX);
                int masked = x.JnzRel32Placeholder();
                x.And32Imm(RAX, QwordMask);
                x.Ret();
                Here(x, masked);
                x.And32RegReg(RAX, RDX);
                x.Mov32(RDX, R14, 0xE050);
                x.And32Imm(RDX, QwordMask);
                x.Add32RegReg(RAX, RDX);
                x.Ret();
            }

            // ================= TagEnds(ECX tag low, EDX CHCR) -> EAX =================
            sTagEnds.Place(x);
            {
                x.MovReg32Imm32(RAX, 1);
                x.MovReg32Reg32(R8, RCX);
                x.Shr32Imm(R8, 28);
                x.And32Imm(R8, 7);
                x.Test32RegReg(R8, R8);
                int yes = x.JzRel32Placeholder();
                x.Cmp32Imm(R8, 7);
                int yes2 = x.JeRel32Placeholder();
                x.Test32Imm(RDX, 0x80);
                int no = x.JzRel32Placeholder();
                x.Test32Imm(RCX, unchecked((int)0x80000000));
                int yes3 = x.JnzRel32Placeholder();
                Here(x, no);
                x.Xor32RegReg(RAX, RAX);
                Here(x, yes, yes2, yes3);
                x.Ret();
            }

            // ================= Remember: channel 2's terminal tag =================
            sRemember.Place(x);
            {
                x.MovMem8Imm8(R15, STerminalResumeRetired + 2, 1);
                x.Mov32(RAX, R14, 0xA000);
                x.MovMem32(R15, STerminalResumeChcr + 2 * 4, RAX);
                x.Mov32(RAX, R14, 0xA030);
                x.MovMem32(R15, STerminalResumeTadr + 2 * 4, RAX);
                x.Ret();
            }

            // ================= Stall(ECX address, EDX qwords, R8D id) -> EAX: a REFS past STADR =================
            sStall.Place(x);
            {
                var no = new List<int>();
                x.Xor32RegReg(RAX, RAX);
                x.CmpMem32Imm8(R15, SStallDrain, 2); no.Add(x.JnzRel32Placeholder());
                x.Cmp32Imm(R8, 4); no.Add(x.JnzRel32Placeholder());
                x.Test32RegReg(RDX, RDX); no.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(R9, RDX);
                x.Shl64Imm(R9, 4);
                x.MovReg32Reg32(R10, RCX);
                x.Add64RegReg(R9, R10);
                x.Mov32(R10, R14, 0xE060);
                x.Cmp64RegReg(R9, R10); no.Add(x.JbeRel32Placeholder());
                x.MovReg32Imm32(RAX, 1);
                Here(x, no);
                x.Ret();
            }

            foreach (Sub s in new[] { sTransfer, sGather, sRead, sFinishAtRetire, sMfifoTransfer, sWrap, sTagEnds, sRemember, sStall, abort })
                s.Patch(x);
            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "EE DMA2",
                new[] { "handler", "transfer", "gather", "read" },
                new[] { eHandler, sTransfer.Entry, sGather.Entry, sRead.Entry });
            HandlerTable[2] = (long)code + eHandler;
        }

        // One of GIFx86.Path3Cells (the GIF's PATH3 DMA side).
        private static void EmitGifCell(X64Emitter x, int cell)
        {
            x.MovReg64Imm64(RAX, (long)(GIFx86.Path3Cells + cell));
            x.Mov64(RAX, RAX, 0);
            x.CallReg(RAX);
        }

        private static void EmitAtomic2(X64Emitter x)
        {
            x.MovReg32Imm32(RCX, 2);
            x.MovReg64Imm64(RAX, ScheduleAtomicResumeEntry);
            x.CallReg(RAX);
        }

        private static void EmitCheckInterrupt(X64Emitter x)
        {
            x.MovReg64Imm64(RAX, CheckInterruptEntry);
            x.CallReg(RAX);
        }

        // dst = AlignDmaAddress(src): the scratchpad's qword, or main memory's.
        private static void EmitAlign(X64Emitter x, X64Reg src, X64Reg dst)
        {
            if (dst != src)
                x.MovReg32Reg32(dst, src);
            x.Test32Imm(dst, unchecked((int)Spr));
            int main = x.JzRel32Placeholder();
            x.And32Imm(dst, 0x3FF0);
            x.Or32Imm(dst, unchecked((int)Spr));
            int done = x.JmpRel32Placeholder();
            Here(x, main);
            x.And32Imm(dst, QwordMask);
            Here(x, done);
        }

        // dst = IncrementDmaAddress(src, bytes): the scratchpad wraps in itself.
        private static void EmitIncrementReg(X64Emitter x, X64Reg src, X64Reg bytes, X64Reg dst)
        {
            x.Lea32BaseIndexDisp(dst, src, bytes, 0);
            x.Test32Imm(src, unchecked((int)Spr));
            int main = x.JzRel32Placeholder();
            x.And32Imm(dst, 0x3FF0);
            x.Or32Imm(dst, unchecked((int)Spr));
            int done = x.JmpRel32Placeholder();
            Here(x, main);
            x.And32Imm(dst, QwordMask);
            Here(x, done);
        }

        private static void EmitIncrementImm(X64Emitter x, X64Reg src, int bytes, X64Reg dst)
        {
            x.Lea32(dst, src, bytes);
            x.Test32Imm(src, unchecked((int)Spr));
            int main = x.JzRel32Placeholder();
            x.And32Imm(dst, 0x3FF0);
            x.Or32Imm(dst, unchecked((int)Spr));
            int done = x.JmpRel32Placeholder();
            Here(x, main);
            x.And32Imm(dst, QwordMask);
            Here(x, done);
        }

        // dst = &D2_ASR[EDI].
        private static void EmitAsrAddress(X64Emitter x, X64Reg dst)
        {
            x.MovReg32Reg32(dst, RDI);
            x.Shl32Imm(dst, 4);
            x.Add64Imm(dst, 0xA040);
            x.Add64RegReg(dst, R14);
        }

        // ESI (the walk's CHCR) and D2_CHCR take ASP = EDI.
        private static void EmitStoreAsp(X64Emitter x)
        {
            x.MovReg32Reg32(RAX, RDI);
            x.Shl32Imm(RAX, 4);
            x.And32Imm(RSI, ~0x30);
            x.Or32RegReg(RSI, RAX);
            x.Mov32(RCX, R14, 0xA000);
            x.And32Imm(RCX, ~0x30);
            x.Or32RegReg(RCX, RAX);
            x.MovMem32(R14, 0xA000, RCX);
        }

        // EAX = the qwords the MFIFO producer has written past EBX (the drain address, wrapped).
        private static void EmitQwcInMfifo(X64Emitter x)
        {
            x.Mov32(RCX, R14, 0xD010);
            x.And32Imm(RCX, QwordMask);                                    // producer
            x.Xor32RegReg(RAX, RAX);
            x.Cmp32RegReg(RCX, RBX);
            int done = x.JeRel32Placeholder();
            int wrapped = x.JbRel32Placeholder();
            x.MovReg32Reg32(RAX, RCX);
            x.Sub32RegReg(RAX, RBX);
            x.Shr32Imm(RAX, 4);
            int done2 = x.JmpRel32Placeholder();
            Here(x, wrapped);
            // (producer - base) + (limit - drain)
            x.Mov32(RDX, R14, 0xE050);
            x.And32Imm(RDX, QwordMask);
            x.MovReg32Reg32(RAX, RCX);
            x.Sub32RegReg(RAX, RDX);
            x.Mov32(R8, R14, 0xE040);
            x.And32Imm(R8, QwordMask);
            x.Add32RegReg(RDX, R8);
            x.Add32Imm(RDX, 16);
            x.Sub32RegReg(RDX, RBX);
            x.Add32RegReg(RAX, RDX);
            x.Shr32Imm(RAX, 4);
            Here(x, done, done2);
        }
    }
}
