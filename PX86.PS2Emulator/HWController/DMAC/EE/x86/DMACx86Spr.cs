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
    //  DMA channels 8 (fromSPR) and 9 (toSPR), emitted: normal, interleave and chain
    //  mode (fromSPR's destination chain CNTS/CNT/END; toSPR's source chain REFE/CNT/
    //  NEXT/REF/REFS/END with TTE), the routes of the SPR map -- EE RAM (copied with the
    //  compiled-code invalidation), the MFIFO ring (fromSPR wraps into it), the
    //  scratchpad itself, the discard page, the VU windows (VU memory: the VU's), a bus
    //  error -- the fromSPR stall source (D_STADR) and the MFIFO drain's wake.
    //
    //  The handlers: ECX 8/9, EDX resume; EAX 1 (an SPR transfer always completes).
    // ============================================================================
    internal static unsafe partial class DmacNative
    {
        private const uint SprMap = 0x70000000u;

        // ---- the VU windows: VU memory and its sync are the VU's ----
        [UnmanagedCallersOnly] private static void SprVuSync(uint phys) => global::PX86.PS2Emulator.HWController.Spr.SyncVu1BeforeSprAccess(phys);
        [UnmanagedCallersOnly]
        private static uint SprVuCopy(uint addr, uint sprAddr, int toSpr)
        {
            global::PX86.PS2Emulator.HWController.Spr.CopyQwordBetweenVuMemAndSpr(addr, ref sprAddr, toSpr != 0);
            if (toSpr == 0)
                global::PX86.PS2Emulator.HWController.Spr.NoteVuCodeWrite(addr);
            return sprAddr;
        }
        [UnmanagedCallersOnly] private static void SprVuPublish() => global::PX86.PS2Emulator.HWController.Spr.PublishVuCodeWrites();
        [UnmanagedCallersOnly] private static uint SprVuRead(uint addr) => global::PX86.PS2Emulator.HWController.Spr.ReadVuWindow32(addr);

        // Frame locals of the SPR handlers.
        private const int PInitialQwc = 32, PRemaining = 36, PTerminal = 40, PTag0 = 44, PTag1 = 48, PTag2 = 52, PTag3 = 56,
            PData = 60, PPost = 64, PInvStart = 68, PSavedAbort = 72, PVu = 80, PFrame = 0x58;

        private static bool sprBuilt;

        internal static void BuildSprChannels()
        {
            if (sprBuilt)
                return;
            sprBuilt = true;
            var x = new X64Emitter();
            long hwRegs = SprKickX86.HwRegsAddress;
            long ram = (long)X86.NativeHelpers.EeRamPtr;
            long spr = (long)X86.NativeHelpers.EeScratchpadPtr;
            long copy = X86.NativeHelpers.CopyRoutine;
            long copyToEe = X86.NativeHelpers.CopyToEeRoutine;
            long move = X86.NativeHelpers.MoveRoutine;
            long invalidate = X86.NativeHelpers.InvalidateEeRangeRoutine;
            long codeCacheCell = (long)(SprKickX86.Ctx + 96 / 8);

            var sFromCopy = new Sub();     // FastCopySprToEe: EBX ee, ESI qwc, EDI spr
            var sToCopy = new Sub();       // FastCopyEeToSpr: same registers
            var sClassify = new Sub();     // ECX -> EAX: 0 RAM, 1 scratchpad, 2 VU, 3 discard, 4 invalid
            var sInRing = new Sub();       // ECX -> EAX
            var sWrapRing = new Sub();     // ECX -> EAX (fromSPR's ring wrap)
            var sStadr = new Sub();        // ECX ee: the fromSPR stall source
            var sDrainWake = new Sub();    // ResumeMfifoDrain
            var sInvalidate = new Sub();   // ECX first word, EDX words
            var sRead32 = new Sub();       // ECX -> EAX (the SPR map's DMA read)
            var abort = new Sub();

            int[] eHandler = new int[2];
            for (int which = 0; which < 2; which++)
            {
                bool from = which == 0;
                int b = from ? 0xD000 : 0xD400;
                eHandler[which] = x.Position;
                x.Vzeroupper();
                x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
                x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(PFrame);
                x.MovReg64Imm64(R15, (long)Dmac.S);
                x.MovReg64Imm64(R14, hwRegs);
                x.MovReg64Imm64(R13, (long)Dmac.Native);
                x.MovReg64Imm64(RAX, (long)AbortCell);
                x.Mov64(RCX, RAX, 0);
                x.MovMem64(X64Reg.RSP, PSavedAbort, RCX);
                x.MovReg64Reg64(RCX, X64Reg.RSP);
                x.MovMem64(RAX, 0, RCX);
                x.MovMem32Imm32(X64Reg.RSP, PVu + 4, from ? 8 : 9);           // for a bus error's abort
                var done = new List<int>();

                x.Mov32(RBX, R14, b + 0x10);                                  // MADR
                x.Mov32(RSI, R14, b + 0x20);                                  // QWC
                x.Mov32(RDI, R14, b + 0x80);
                x.And32Imm(RDI, 0x3FFF);                                       // SADR
                x.Mov32(RBP, R14, b);                                          // CHCR
                x.MovReg32Reg32(RAX, RBP);
                x.Shr32Imm(RAX, 2);
                x.And32Imm(RAX, 3);
                x.Cmp32Imm(RAX, 1);
                int chain = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 2);
                int interleave = x.JeRel32Placeholder();

                // ---- normal ----
                EmitSprAlign(x, RBX, RBX);
                (from ? sFromCopy : sToCopy).Call(x);
                x.MovMem32(R14, b + 0x10, RBX);
                x.MovMem32(R14, b + 0x80, RDI);
                x.MovMem32Imm32(R14, b + 0x20, 0);
                if (from)
                {
                    x.MovReg32Reg32(RCX, RBX);
                    sStadr.Call(x);
                    sDrainWake.Call(x);
                }
                done.Add(x.JmpRel32Placeholder());

                // ---- interleave: SQWC.TQWC at a time (all when 0), SQWC.SQWC skipped ----
                Here(x, interleave);
                {
                    if (from)
                        EmitSprAlign(x, RBX, RBX);
                    x.MovMem32(X64Reg.RSP, PRemaining, RSI);
                    x.Mov32(RAX, R14, 0xE030);
                    x.Shr32Imm(RAX, 16);
                    x.And32Imm(RAX, 0xFF);
                    x.Test32RegReg(RAX, RAX);
                    int tq = x.JnzRel32Placeholder();
                    x.MovReg32Reg32(RAX, RSI);
                    Here(x, tq);
                    x.MovMem32(X64Reg.RSP, PInitialQwc, RAX);                // the chunk
                    x.CmpMem32Imm8(X64Reg.RSP, PRemaining, 0);
                    int none = x.JeRel32Placeholder();
                    int top = x.Position;
                    x.Mov32(RSI, X64Reg.RSP, PRemaining);
                    x.Cmp32(RSI, X64Reg.RSP, PInitialQwc);
                    int k = x.JbeRel32Placeholder();
                    x.Mov32(RSI, X64Reg.RSP, PInitialQwc);
                    Here(x, k);
                    x.Mov32(RAX, X64Reg.RSP, PRemaining);
                    x.Sub32RegReg(RAX, RSI);
                    x.MovMem32(X64Reg.RSP, PRemaining, RAX);
                    (from ? sFromCopy : sToCopy).Call(x);
                    x.Mov32(RAX, R14, 0xE030);
                    x.And32Imm(RAX, 0xFF);
                    x.Shl32Imm(RAX, 4);
                    x.Add32RegReg(RBX, RAX);
                    x.CmpMem32Imm8(X64Reg.RSP, PRemaining, 0);
                    x.PatchRel32(x.JnzRel32Placeholder(), top);
                    Here(x, none);
                    if (from)
                        x.MovMem32(R14, b + 0x10, RBX);
                    else
                    {
                        EmitSprAlign(x, RBX, RAX);
                        x.MovMem32(R14, b + 0x10, RAX);
                    }
                    x.MovMem32(R14, b + 0x80, RDI);
                    x.MovMem32Imm32(R14, b + 0x20, 0);
                    if (from)
                    {
                        x.MovReg32Reg32(RCX, RBX);
                        sStadr.Call(x);
                        sDrainWake.Call(x);
                    }
                    done.Add(x.JmpRel32Placeholder());
                }

                // ---- chain: one tag (or the resumed payload) at a time to its end ----
                Here(x, chain);
                if (from)
                    EmitSprAlign(x, RBX, RBX);
                int chainTop = x.Position;
                var chainDone = new List<int>();
                if (from)
                {
                    // fromSPR's destination chain.
                    x.MovMem32(X64Reg.RSP, PInitialQwc, RSI);
                    x.Test32RegReg(RSI, RSI);
                    int tagStep = x.JzRel32Placeholder();
                    {
                        // The payload the latched tag left.
                        x.Mov32(RAX, R14, 0xD020);
                        x.MovReg32Reg32(RCX, RSI);
                        x.Test32RegReg(RAX, RAX);
                        int useInitial = x.JzRel32Placeholder();
                        x.Cmp32RegReg(RAX, RSI);
                        int useInitial2 = x.JaeRel32Placeholder();
                        x.MovReg32Reg32(RCX, RAX);
                        Here(x, useInitial, useInitial2);                   // ECX = this transfer
                        x.Xor32RegReg(RDX, RDX);
                        x.Cmp32RegReg(RAX, RCX);
                        int noRest = x.JbeRel32Placeholder();
                        x.MovReg32Reg32(RDX, RAX);
                        x.Sub32RegReg(RDX, RCX);
                        Here(x, noRest);
                        x.MovMem32(X64Reg.RSP, PRemaining, RDX);
                        x.MovMem32(X64Reg.RSP, PInvStart, RBX);
                        x.MovReg32Reg32(RSI, RCX);
                        sFromCopy.Call(x);
                        // Done: nothing left, and into the MFIFO ring or after an END.
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 0);
                        x.CmpMem32Imm8(X64Reg.RSP, PRemaining, 0);
                        int notDone = x.JnzRel32Placeholder();
                        x.Mov32(RCX, X64Reg.RSP, PInvStart);
                        sInRing.Call(x);
                        x.Mov32(RCX, R14, 0xD000);
                        x.Shr32Imm(RCX, 28);
                        x.And32Imm(RCX, 7);
                        x.Cmp32Imm(RCX, 7);
                        int isEnd = x.JeRel32Placeholder();
                        x.Test32RegReg(RAX, RAX);
                        int notRing = x.JzRel32Placeholder();
                        Here(x, isEnd);
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 1);
                        Here(x, notRing);
                        // CNTS publishes the post-transfer MADR.
                        x.Test32RegReg(RCX, RCX);
                        int notCnts = x.JnzRel32Placeholder();
                        x.MovReg32Reg32(RCX, RBX);
                        sStadr.Call(x);
                        Here(x, notCnts, notDone);
                        x.Mov32(RAX, X64Reg.RSP, PRemaining);
                        x.MovMem32(R14, 0xD020, RAX);
                    }
                    int tagged = x.JmpRel32Placeholder();
                    Here(x, tagStep);
                    {
                        // A tag in the scratchpad: CNTS/CNT go on, END ends; its ADDR the destination.
                        x.MovReg64Imm64(R8, spr);
                        PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 16); x.MovReg64Reg64(RCX, R8); x.Add64RegReg(RCX, RDI); }, write: false);
                        x.MovReg32Reg32(RCX, RDI);
                        x.Mov32BaseIndex(RAX, R8, RCX);                        // tag0
                        x.MovMem32(X64Reg.RSP, PTag0, RAX);
                        x.Lea32(RCX, RDI, 4);
                        x.And32Imm(RCX, 0x3FFF);
                        x.Mov32BaseIndex(RCX, R8, RCX);                        // tag1
                        x.MovMem32(X64Reg.RSP, PTag1, RCX);
                        x.Add32Imm(RDI, 16);
                        x.And32Imm(RDI, 0x3FFF);
                        x.MovReg32Reg32(RCX, RAX);
                        x.And32Imm(RCX, unchecked((int)0xFFFF0000));
                        x.Mov32(RDX, R14, 0xD000);
                        x.And32Imm(RDX, 0xFFFF);
                        x.Or32RegReg(RDX, RCX);
                        x.MovMem32(R14, 0xD000, RDX);
                        x.Mov32(RCX, X64Reg.RSP, PTag1);
                        EmitSprAlign(x, RCX, RBX);
                        x.Mov32(RSI, X64Reg.RSP, PTag0);
                        x.And32Imm(RSI, 0xFFFF);
                        sFromCopy.Call(x);
                        x.Mov32(RAX, X64Reg.RSP, PTag0);
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 1);
                        x.MovReg32Reg32(RCX, RAX);
                        x.Shr32Imm(RCX, 28);
                        x.And32Imm(RCX, 7);
                        x.Cmp32Imm(RCX, 7);
                        int ends = x.JeRel32Placeholder();
                        x.Test32Imm(RBP, 0x80);
                        int noTie = x.JzRel32Placeholder();
                        x.Test32Imm(RAX, unchecked((int)0x80000000));
                        int ends2 = x.JnzRel32Placeholder();
                        Here(x, noTie);
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 0);
                        Here(x, ends, ends2);
                        x.Test32RegReg(RCX, RCX);
                        int notCnts = x.JnzRel32Placeholder();
                        x.MovReg32Reg32(RCX, RBX);
                        sStadr.Call(x);
                        Here(x, notCnts);
                        x.MovMem32Imm32(R14, 0xD020, 0);
                    }
                    Here(x, tagged);
                    x.MovMem32(R14, 0xD010, RBX);
                    x.MovMem32(R14, 0xD080, RDI);
                    x.CmpMem32Imm8(X64Reg.RSP, PTerminal, 0);
                    chainDone.Add(x.JnzRel32Placeholder());
                    // On from what this step published.
                    x.Mov32(RCX, R14, 0xD010);
                    EmitSprAlign(x, RCX, RBX);
                    x.Mov32(RSI, R14, 0xD020);
                    x.Mov32(RDI, R14, 0xD080);
                    x.And32Imm(RDI, 0x3FFF);
                    x.Mov32(RBP, R14, 0xD000);
                    x.PatchRel32(x.JmpRel32Placeholder(), chainTop);
                    Here(x, chainDone);
                    sDrainWake.Call(x);
                    done.Add(x.JmpRel32Placeholder());
                }
                else
                {
                    // toSPR's source chain.
                    x.Test32RegReg(RSI, RSI);
                    int tagStep = x.JzRel32Placeholder();
                    {
                        // The payload of the latched tag.
                        x.MovReg64Imm64(RAX, (long)global::PX86.PS2Emulator.HWController.Spr.ToSprTerminalCell);
                        x.Mov32(RCX, RAX, 0);
                        x.MovMem32(X64Reg.RSP, PTerminal, RCX);
                        x.Test32RegReg(RCX, RCX);
                        int haveTerminal = x.JnzRel32Placeholder();
                        // REFE/END, or IRQ with TIE: terminal after this payload.
                        x.MovReg32Reg32(RCX, RBP);
                        x.Shr32Imm(RCX, 28);
                        x.And32Imm(RCX, 7);
                        x.Test32RegReg(RCX, RCX);
                        int term = x.JzRel32Placeholder();
                        x.Cmp32Imm(RCX, 7);
                        int term2 = x.JeRel32Placeholder();
                        x.Test32Imm(RBP, 0x80);
                        int notTerm = x.JzRel32Placeholder();
                        x.Test32Imm(RBP, unchecked((int)0x80000000));
                        int notTerm2 = x.JzRel32Placeholder();
                        Here(x, term, term2);
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 1);
                        Here(x, haveTerminal, notTerm, notTerm2);
                        x.Mov32(RAX, R14, 0xD420);                            // remaining
                        x.MovReg32Reg32(RCX, RSI);
                        x.Test32RegReg(RAX, RAX);
                        int whole = x.JzRel32Placeholder();
                        x.Cmp32RegReg(RAX, RSI);
                        int whole2 = x.JaeRel32Placeholder();
                        x.MovReg32Reg32(RCX, RAX);
                        Here(x, whole, whole2);
                        x.Xor32RegReg(RDX, RDX);
                        x.Cmp32RegReg(RAX, RCX);
                        int noRest = x.JbeRel32Placeholder();
                        x.MovReg32Reg32(RDX, RAX);
                        x.Sub32RegReg(RDX, RCX);
                        Here(x, noRest);
                        x.MovMem32(X64Reg.RSP, PRemaining, RDX);
                        x.MovReg32Reg32(RSI, RCX);
                        sToCopy.Call(x);
                        EmitSprAlign(x, RBX, RAX);
                        x.MovMem32(R14, 0xD410, RAX);
                        x.Mov32(RCX, R14, 0xD400);
                        x.Shr32Imm(RCX, 28);
                        x.And32Imm(RCX, 7);
                        x.Cmp32Imm(RCX, 1);
                        int notCnt = x.JnzRel32Placeholder();
                        x.MovMem32(R14, 0xD430, RAX);
                        Here(x, notCnt);
                        x.MovMem32(R14, 0xD480, RDI);
                        x.Mov32(RAX, X64Reg.RSP, PRemaining);
                        x.MovMem32(R14, 0xD420, RAX);
                        x.Test32RegReg(RAX, RAX);
                        int more = x.JnzRel32Placeholder();
                        x.MovReg64Imm64(RAX, (long)global::PX86.PS2Emulator.HWController.Spr.ToSprTerminalCell);
                        x.MovMem32Imm32(RAX, 0, 0);
                        x.CmpMem32Imm8(X64Reg.RSP, PTerminal, 0);
                        chainDone.Add(x.JnzRel32Placeholder());
                        Here(x, more);
                    }
                    int next = x.JmpRel32Placeholder();
                    Here(x, tagStep);
                    {
                        // The tag at TADR.
                        x.Mov32(RCX, R14, 0xD430);
                        EmitSprAlign(x, RCX, R12);                            // R12D the tag address
                        x.MovReg32Reg32(RCX, R12);
                        sClassify.Call(x);
                        x.Cmp32Imm(RAX, 2);
                        int notVu = x.JnzRel32Placeholder();
                        x.MovReg32Reg32(RCX, R12);
                        EmitCallThunk(x, (long)(delegate* unmanaged<uint, void>)&SprVuSync);
                        Here(x, notVu);
                        for (int w = 0; w < 4; w++)
                        {
                            x.Lea32(RCX, R12, w * 4);
                            sRead32.Call(x);
                            x.MovMem32(X64Reg.RSP, PTag0 + w * 4, RAX);
                        }
                        // ADDR (a VU window kept whole), the next tag, by ID.
                        x.Mov32(RCX, X64Reg.RSP, PTag1);
                        EmitSprAlign(x, RCX, R9);                             // addr
                        EmitSprIncrementImm(x, R12, 16, R10);                 // next tag
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 0);
                        x.Mov32(RAX, X64Reg.RSP, PTag0);
                        x.Shr32Imm(RAX, 28);
                        x.And32Imm(RAX, 7);
                        var set = new List<int>();
                        x.Cmp32Imm(RAX, 0);
                        int n0 = x.JnzRel32Placeholder();
                        x.MovMem32(X64Reg.RSP, PData, R9); x.MovMem32(X64Reg.RSP, PPost, R10);
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 1);
                        set.Add(x.JmpRel32Placeholder());
                        Here(x, n0);
                        x.Cmp32Imm(RAX, 1);
                        int n1 = x.JnzRel32Placeholder();
                        x.MovMem32(X64Reg.RSP, PData, R10); x.MovMem32(X64Reg.RSP, PPost, R10);
                        set.Add(x.JmpRel32Placeholder());
                        Here(x, n1);
                        x.Cmp32Imm(RAX, 2);
                        int n2 = x.JnzRel32Placeholder();
                        x.MovMem32(X64Reg.RSP, PData, R10); x.MovMem32(X64Reg.RSP, PPost, R9);
                        set.Add(x.JmpRel32Placeholder());
                        Here(x, n2);
                        x.Cmp32Imm(RAX, 5);
                        int n34 = x.JbRel32Placeholder();
                        x.Cmp32Imm(RAX, 7);
                        chainDone.Add(x.JnzRel32Placeholder());               // CALL/RET: ends
                        x.MovMem32(X64Reg.RSP, PData, R10); x.MovMem32(X64Reg.RSP, PPost, R12);
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 1);
                        set.Add(x.JmpRel32Placeholder());
                        Here(x, n34);
                        x.MovMem32(X64Reg.RSP, PData, R9); x.MovMem32(X64Reg.RSP, PPost, R10);
                        Here(x, set);
                        x.Mov32(RAX, X64Reg.RSP, PTag0);
                        x.Test32Imm(RAX, unchecked((int)0x80000000));
                        int noIrq = x.JzRel32Placeholder();
                        x.Test32Imm(RBP, 0x80);
                        int noIrq2 = x.JzRel32Placeholder();
                        x.MovMem32Imm32(X64Reg.RSP, PTerminal, 1);
                        Here(x, noIrq, noIrq2);
                        // CHCR takes the tag; MADR, TADR, QWC its payload.
                        x.MovReg32Reg32(RCX, RAX);
                        x.And32Imm(RCX, unchecked((int)0xFFFF0000));
                        x.MovReg32Reg32(RDX, RBP);
                        x.And32Imm(RDX, 0xFFFF);
                        x.Or32RegReg(RCX, RDX);
                        x.Mov32(RDX, R14, 0xD400);
                        x.And32Imm(RDX, 0xFFFF);
                        x.Or32RegReg(RCX, RDX);
                        x.MovMem32(R14, 0xD400, RCX);
                        x.Mov32(RCX, X64Reg.RSP, PData);
                        x.MovMem32(R14, 0xD410, RCX);
                        x.Mov32(RCX, X64Reg.RSP, PPost);
                        x.MovMem32(R14, 0xD430, RCX);
                        x.And32Imm(RAX, 0xFFFF);
                        x.MovMem32(R14, 0xD420, RAX);
                        x.Mov32(RCX, X64Reg.RSP, PTerminal);
                        x.MovReg64Imm64(RDX, (long)global::PX86.PS2Emulator.HWController.Spr.ToSprTerminalCell);
                        x.MovMem32(RDX, 0, RCX);
                        // TTE: the whole tag into the scratchpad.
                        x.Test32Imm(RBP, 0x40);
                        int noTte = x.JzRel32Placeholder();
                        x.MovReg64Imm64(R8, spr);
                        PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 16); x.MovReg64Reg64(RCX, R8); x.Add64RegReg(RCX, RDI); }, write: true);
                        for (int w = 0; w < 4; w++)
                        {
                            x.Mov32(RCX, X64Reg.RSP, PTag0 + w * 4);
                            x.MovMem32BaseIndex(R8, RDI, RCX);
                            x.Add32Imm(RDI, 4);
                            x.And32Imm(RDI, 0x3FFF);
                        }
                        x.MovMem32(R14, 0xD480, RDI);
                        Here(x, noTte);
                        // An empty terminal tag ends here.
                        x.CmpMem32Imm8(X64Reg.RSP, PTerminal, 0);
                        int goOn = x.JzRel32Placeholder();
                        x.Test32Imm(RAX, 0xFFFF);
                        chainDone.Add(x.JzRel32Placeholder());
                        Here(x, goOn);
                    }
                    Here(x, next);
                    x.Mov32(RBX, R14, 0xD410);
                    x.Mov32(RSI, R14, 0xD420);
                    x.Mov32(RDI, R14, 0xD480);
                    x.And32Imm(RDI, 0x3FFF);
                    x.Mov32(RBP, R14, 0xD400);
                    x.PatchRel32(x.JmpRel32Placeholder(), chainTop);
                    Here(x, chainDone);
                    done.Add(x.JmpRel32Placeholder());
                }

                Here(x, done);
                x.MovReg32Imm32(RAX, 1);
                int epi = x.JmpRel32Placeholder();
                // A bus error (reached with the frame back): the channel aborted.
                abortFor[which] = x.Position;
                x.MovReg32Imm32(RCX, from ? 8 : 9);
                x.MovReg64Imm64(RAX, CancelEntry);
                x.CallReg(RAX);
                x.Mov32(RAX, R14, b);
                x.And32Imm(RAX, ~0x100);
                x.MovMem32(R14, b, RAX);
                x.MovReg32Imm32(RAX, 0x8000 | (1 << (from ? 8 : 9)));
                x.Or32MemReg(R14, 0xE010, RAX);
                EmitCheckInterrupt(x);
                x.Xor32RegReg(RAX, RAX);
                Here(x, epi);
                x.MovReg64Imm64(RCX, (long)AbortCell);
                x.Mov64(RDX, X64Reg.RSP, PSavedAbort);
                x.MovMem64(RCX, 0, RDX);
                x.AddRspImm32(PFrame);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
                x.Ret();
            }

            // ---- the bus error: back to the running handler's frame, its abort ----
            abort.Place(x);
            {
                x.MovReg64Imm64(RAX, (long)AbortCell);
                x.Mov64(X64Reg.RSP, RAX, 0);
                // Which handler: the channel it recorded in its frame.
                x.Mov32(RAX, X64Reg.RSP, PVu + 4);
                x.Cmp32Imm(RAX, 9);
                int to9 = x.JeRel32Placeholder();
                abortJumps[0] = x.JmpRel32Placeholder();
                Here(x, to9);
                abortJumps[1] = x.JmpRel32Placeholder();
            }

            // ================= FastCopySprToEe: EBX ee, ESI qwc, EDI spr =================
            sFromCopy.Place(x);
            {
                var ret = new List<int>();
                x.Test32RegReg(RSI, RSI);
                int any = x.JnzRel32Placeholder();
                x.Ret();
                Here(x, any);
                x.Push(R12);
                x.SubRspImm32(64);                                           // 8 + 8 + 64: aligned
                EmitSprAlign(x, RBX, RBX);
                x.And32Imm(RDI, 0x3FF0);
                x.MovMem32Imm32(X64Reg.RSP, 56, 0);                         // a VU qword written
                x.MovReg32Reg32(RCX, RBX);
                sClassify.Call(x);
                x.MovReg32Reg32(R12, RAX);
                x.Cmp32Imm(RAX, 2);
                int notVu = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.And32Imm(RCX, QwordMask);
                EmitCallThunk(x, (long)(delegate* unmanaged<uint, void>)&SprVuSync);
                Here(x, notVu);
                // RAM, outside the ring, neither side wrapping: one copy (and invalidation).
                var routed = new List<int>();
                x.Test32RegReg(R12, R12); routed.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(RCX, RBX);
                x.And32Imm(RCX, QwordMask);
                sInRing.Call(x);
                x.Test32RegReg(RAX, RAX); routed.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(RAX, RSI);
                x.Shl32Imm(RAX, 4);
                x.MovReg32Reg32(RCX, RBX);
                x.And32Imm(RCX, QwordMask);
                x.Add64RegReg(RCX, RAX);
                x.Cmp64Imm(RCX, MainSize); routed.Add(x.JaRel32Placeholder());
                x.Lea32BaseIndexDisp(RCX, RDI, RAX, 0);
                x.Cmp32Imm(RCX, 0x4000); routed.Add(x.JaRel32Placeholder());
                x.MovMem64(X64Reg.RSP, 32, RAX);
                x.MovReg64Imm64(RCX, codeCacheCell);
                x.Mov64(RCX, RCX, 0);
                x.MovMem64(X64Reg.RSP, 40, RCX);
                x.MovReg64Imm64(RCX, spr);
                x.MovReg32Reg32(RDX, RDI);
                x.MovReg64Imm64(R8, ram);
                x.MovReg32Reg32(R9, RBX);
                x.And32Imm(R9, QwordMask);
                x.MovReg64Imm64(RAX, copyToEe);
                x.CallReg(RAX);
                x.Mov64(RAX, X64Reg.RSP, 32);
                x.And32Imm(RBX, QwordMask);
                x.Add32RegReg(RBX, RAX);
                x.And32Imm(RBX, QwordMask);
                x.Add32RegReg(RDI, RAX);
                x.And32Imm(RDI, 0x3FFF);
                ret.Add(x.JmpRel32Placeholder());

                Here(x, routed);
                x.MovReg32Reg32(RAX, RBX);
                x.And32Imm(RAX, 0x1FFFFFF);
                x.Shr32Imm(RAX, 2);
                x.MovMem32(X64Reg.RSP, 48, RAX);                            // the routed run's first word
                x.MovMem32(X64Reg.RSP, 52, RSI);                            // its qwords
                // Into the MFIFO ring: whole runs to the ring's end or the scratchpad's.
                x.Test32RegReg(R12, R12);
                int perQword = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                sInRing.Call(x);
                x.Test32RegReg(RAX, RAX);
                int perQword2 = x.JzRel32Placeholder();
                {
                    x.MovReg32Reg32(RCX, RBX);
                    sWrapRing.Call(x);
                    x.And32Imm(RAX, 0x1FFFFFF);
                    x.MovReg32Reg32(RBX, RAX);                               // ring destination
                    x.Shl32Imm(RSI, 4);                                      // bytes left
                    int top = x.Position;
                    // chunk = min(left, ring end - dst, 16K - src)
                    x.Mov32(RAX, R14, 0xE050);
                    x.And32Imm(RAX, QwordMask);
                    x.Mov32(RCX, R14, 0xE040);
                    x.And32Imm(RCX, QwordMask);
                    x.Add32RegReg(RAX, RCX);
                    x.Add32Imm(RAX, 16);
                    x.Sub32RegReg(RAX, RBX);
                    x.MovReg32Imm32(RCX, 0x4000);
                    x.Sub32RegReg(RCX, RDI);
                    x.Cmp32RegReg(RAX, RCX);
                    int k1 = x.JbeRel32Placeholder();
                    x.MovReg32Reg32(RAX, RCX);
                    Here(x, k1);
                    x.Cmp32RegReg(RAX, RSI);
                    int k2 = x.JbeRel32Placeholder();
                    x.MovReg32Reg32(RAX, RSI);
                    Here(x, k2);
                    x.MovMem64(X64Reg.RSP, 32, RAX);
                    x.MovReg64Imm64(RCX, codeCacheCell);
                    x.Mov64(RCX, RCX, 0);
                    x.MovMem64(X64Reg.RSP, 40, RCX);
                    x.MovReg64Imm64(RCX, spr);
                    x.MovReg32Reg32(RDX, RDI);
                    x.MovReg64Imm64(R8, ram);
                    x.MovReg32Reg32(R9, RBX);
                    x.MovReg64Imm64(RAX, copyToEe);
                    x.CallReg(RAX);
                    x.Mov64(RAX, X64Reg.RSP, 32);
                    x.Sub32RegReg(RSI, RAX);
                    x.Add32RegReg(RDI, RAX);
                    x.And32Imm(RDI, 0x3FFF);
                    x.Lea32BaseIndexDisp(RCX, RBX, RAX, 0);
                    sWrapRing.Call(x);
                    x.And32Imm(RAX, 0x1FFFFFF);
                    x.MovReg32Reg32(RBX, RAX);
                    x.Test32RegReg(RSI, RSI);
                    x.PatchRel32(x.JnzRel32Placeholder(), top);
                    int routedDone = x.JmpRel32Placeholder();
                    // ---- qword by qword, each routed ----
                    Here(x, perQword, perQword2);
                    int qTop = x.Position;
                    x.MovReg32Reg32(RCX, RBX);
                    sClassify.Call(x);
                    var qNext = new List<int>();
                    x.Cmp32Imm(RAX, 4);
                    abortJumpsFromCopy.Add(x.JeRel32Placeholder());
                    x.Cmp32Imm(RAX, 3);
                    int discard = x.JeRel32Placeholder();
                    x.Cmp32Imm(RAX, 2);
                    int vu = x.JeRel32Placeholder();
                    x.Cmp32Imm(RAX, 1);
                    int toSprItself = x.JeRel32Placeholder();
                    // RAM: into the ring (wrapping), or straight; a scratchpad wrap split.
                    x.MovReg32Reg32(RCX, RBX);
                    sInRing.Call(x);
                    x.Test32RegReg(RAX, RAX);
                    int plain = x.JzRel32Placeholder();
                    x.MovReg32Reg32(RCX, RBX);
                    sWrapRing.Call(x);
                    x.And32Imm(RAX, 0x1FFFFFF);
                    x.MovReg32Reg32(R12, RAX);                               // destination
                    EmitSprQwordToRam(x, copyToEe, codeCacheCell, spr, ram, true);
                    x.Lea32(RCX, RBX, 16);
                    sWrapRing.Call(x);
                    x.MovReg32Reg32(RBX, RAX);
                    qNext.Add(x.JmpRel32Placeholder());
                    Here(x, plain);
                    x.MovReg32Reg32(R12, RBX);
                    x.And32Imm(R12, 0x1FFFFFF);
                    EmitSprQwordToRam(x, copy, 0, spr, ram, false);
                    x.Add32Imm(RBX, 16);
                    x.And32Imm(RBX, QwordMask);
                    qNext.Add(x.JmpRel32Placeholder());
                    // The scratchpad itself.
                    Here(x, toSprItself);
                    x.MovMem64Imm32(X64Reg.RSP, 32, 16);
                    x.MovReg64Imm64(RCX, spr);
                    x.MovReg32Reg32(RDX, RDI);
                    x.MovReg64Imm64(R8, spr);
                    x.MovReg32Reg32(R9, RBX);
                    x.And32Imm(R9, 0x3FFF);
                    x.MovReg64Imm64(RAX, move);
                    x.CallReg(RAX);
                    EmitSprIncrementImm(x, RBX, 16, RAX);
                    x.MovReg32Reg32(RBX, RAX);
                    qNext.Add(x.JmpRel32Placeholder());
                    // A VU window: VU memory, the code range noted.
                    Here(x, vu);
                    x.MovReg32Reg32(RCX, RBX);
                    x.MovReg32Reg32(RDX, RDI);
                    x.Xor32RegReg(R8, R8);
                    EmitCallThunk(x, (long)(delegate* unmanaged<uint, uint, int, uint>)&SprVuCopy);
                    x.MovMem32Imm32(X64Reg.RSP, 56, 1);
                    Here(x, discard);
                    EmitSprIncrementImm(x, RBX, 16, RAX);
                    x.MovReg32Reg32(RBX, RAX);
                    Here(x, qNext);
                    x.Add32Imm(RDI, 16);
                    x.And32Imm(RDI, 0x3FFF);
                    x.Sub32Imm(RSI, 1);
                    x.PatchRel32(x.JnzRel32Placeholder(), qTop);
                    // One invalidation over the routed run's RAM words; the VU code noted.
                    Here(x, routedDone);
                    x.Mov32(RCX, X64Reg.RSP, 48);
                    x.Mov32(RDX, X64Reg.RSP, 52);
                    x.Shl32Imm(RDX, 2);
                    sInvalidate.Call(x);
                    x.CmpMem32Imm8(X64Reg.RSP, 56, 0);
                    ret.Add(x.JzRel32Placeholder());
                    EmitCallThunk(x, (long)(delegate* unmanaged<void>)&SprVuPublish);
                }
                Here(x, ret);
                x.AddRspImm32(64);
                x.Pop(R12);
                x.Ret();
            }

            // ================= FastCopyEeToSpr: EBX ee, ESI qwc, EDI spr =================
            sToCopy.Place(x);
            {
                var ret = new List<int>();
                x.Test32RegReg(RSI, RSI);
                int any = x.JnzRel32Placeholder();
                x.Ret();
                Here(x, any);
                x.Push(R12);
                x.SubRspImm32(48);
                EmitSprAlign(x, RBX, RBX);
                x.And32Imm(RDI, 0x3FF0);
                x.MovReg32Reg32(RAX, RBX);
                x.And32Imm(RAX, 0x70000000);
                x.Cmp32Imm(RAX, 0x70000000);
                int notScratch = x.JnzRel32Placeholder();
                {
                    // Scratchpad to scratchpad: moves, split where either side wraps.
                    x.Shl32Imm(RSI, 4);
                    x.And32Imm(RBX, 0x3FFF);
                    int top = x.Position;
                    x.MovReg32Imm32(RAX, 0x4000);
                    x.Sub32RegReg(RAX, RBX);
                    x.MovReg32Imm32(RCX, 0x4000);
                    x.Sub32RegReg(RCX, RDI);
                    x.Cmp32RegReg(RAX, RCX);
                    int k1 = x.JbeRel32Placeholder();
                    x.MovReg32Reg32(RAX, RCX);
                    Here(x, k1);
                    x.Cmp32RegReg(RAX, RSI);
                    int k2 = x.JbeRel32Placeholder();
                    x.MovReg32Reg32(RAX, RSI);
                    Here(x, k2);
                    x.MovMem64(X64Reg.RSP, 32, RAX);
                    x.MovReg64Imm64(RCX, spr);
                    x.MovReg32Reg32(RDX, RBX);
                    x.MovReg64Imm64(R8, spr);
                    x.MovReg32Reg32(R9, RDI);
                    x.MovReg64Imm64(RAX, move);
                    x.CallReg(RAX);
                    x.Mov64(RAX, X64Reg.RSP, 32);
                    x.Sub32RegReg(RSI, RAX);
                    x.Add32RegReg(RBX, RAX);
                    x.And32Imm(RBX, 0x3FFF);
                    x.Add32RegReg(RDI, RAX);
                    x.And32Imm(RDI, 0x3FFF);
                    x.Test32RegReg(RSI, RSI);
                    x.PatchRel32(x.JnzRel32Placeholder(), top);
                    x.And32Imm(RBX, 0x3FF0);
                    x.Or32Imm(RBX, 0x70000000);
                    ret.Add(x.JmpRel32Placeholder());
                }
                Here(x, notScratch);
                x.MovReg32Reg32(RCX, RBX);
                sClassify.Call(x);
                x.MovReg32Reg32(R12, RAX);
                x.Cmp32Imm(RAX, 2);
                int notVu = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                EmitCallThunk(x, (long)(delegate* unmanaged<uint, void>)&SprVuSync);
                Here(x, notVu);
                var routed = new List<int>();
                x.Test32RegReg(R12, R12); routed.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(RAX, RSI);
                x.Shl32Imm(RAX, 4);
                x.MovReg32Reg32(RCX, RBX);
                x.And32Imm(RCX, QwordMask);
                x.Add64RegReg(RCX, RAX);
                x.Cmp64Imm(RCX, MainSize); routed.Add(x.JaRel32Placeholder());
                x.Lea32BaseIndexDisp(RCX, RDI, RAX, 0);
                x.Cmp32Imm(RCX, 0x4000); routed.Add(x.JaRel32Placeholder());
                x.MovMem64(X64Reg.RSP, 32, RAX);
                x.MovReg64Imm64(RCX, ram);
                x.MovReg32Reg32(RDX, RBX);
                x.And32Imm(RDX, QwordMask);
                x.MovReg64Imm64(R8, spr);
                x.MovReg32Reg32(R9, RDI);
                x.MovReg64Imm64(RAX, copy);
                x.CallReg(RAX);
                x.Mov64(RAX, X64Reg.RSP, 32);
                x.And32Imm(RBX, QwordMask);
                x.Add32RegReg(RBX, RAX);
                x.And32Imm(RBX, QwordMask);
                x.Add32RegReg(RDI, RAX);
                x.And32Imm(RDI, 0x3FFF);
                ret.Add(x.JmpRel32Placeholder());
                // Qword by qword, each routed.
                Here(x, routed);
                int qTop = x.Position;
                x.MovReg32Reg32(RCX, RBX);
                sClassify.Call(x);
                var qNext = new List<int>();
                x.Cmp32Imm(RAX, 2);
                int vu = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 3);
                int discard = x.JeRel32Placeholder();
                x.Test32RegReg(RAX, RAX);
                abortJumpsFromCopy.Add(x.JnzRel32Placeholder());           // invalid (or a scratchpad mid-run)
                x.MovMem64Imm32(X64Reg.RSP, 32, 16);
                x.MovReg64Imm64(RCX, ram);
                x.MovReg32Reg32(RDX, RBX);
                x.MovReg64Imm64(R8, spr);
                x.MovReg32Reg32(R9, RDI);
                x.MovReg64Imm64(RAX, copy);
                x.CallReg(RAX);
                x.Add32Imm(RDI, 16);
                x.And32Imm(RDI, 0x3FFF);
                qNext.Add(x.JmpRel32Placeholder());
                Here(x, vu);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Reg32(RDX, RDI);
                x.MovReg32Imm32(R8, 1);
                EmitCallThunk(x, (long)(delegate* unmanaged<uint, uint, int, uint>)&SprVuCopy);
                x.MovReg32Reg32(RDI, RAX);
                qNext.Add(x.JmpRel32Placeholder());
                Here(x, discard);
                x.MovReg64Imm64(RAX, spr);
                x.Add64RegReg(RAX, RDI);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 16); x.MovReg64Reg64(RCX, RAX); }, write: true);
                x.PxorXmm(0, 0);
                x.MovdquStore(RAX, 0, 0);
                x.Add32Imm(RDI, 16);
                x.And32Imm(RDI, 0x3FFF);
                Here(x, qNext);
                EmitSprIncrementImm(x, RBX, 16, RAX);
                x.MovReg32Reg32(RBX, RAX);
                x.Sub32Imm(RSI, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), qTop);
                Here(x, ret);
                x.AddRspImm32(48);
                x.Pop(R12);
                x.Ret();
            }

            // ================= Classify(ECX) -> EAX =================
            sClassify.Place(x);
            {
                x.MovReg32Reg32(RAX, RCX);
                x.And32Imm(RAX, 0x70000000);
                x.Cmp32Imm(RAX, 0x70000000);
                int notScratch = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                Here(x, notScratch);
                x.MovReg32Reg32(RDX, RCX);
                x.And32Imm(RDX, QwordMask);
                x.Xor32RegReg(RAX, RAX);
                x.Cmp32Imm(RDX, MainSize);
                int r = x.JbRel32Placeholder();
                x.MovReg32Imm32(RAX, 3);
                x.Cmp32Imm(RDX, 0x10000000);
                int r2 = x.JbRel32Placeholder();
                x.MovReg32Imm32(RAX, 4);
                x.Cmp32Imm(RDX, 0x11000000);
                int r3 = x.JbRel32Placeholder();
                x.Cmp32Imm(RDX, 0x11010000);
                int r4 = x.JaeRel32Placeholder();
                x.MovReg32Imm32(RAX, 2);
                Here(x, r, r2, r3, r4);
                x.Ret();
            }

            // ================= InRing(ECX) -> EAX: inside the MFIFO ring =================
            sInRing.Place(x);
            {
                x.Xor32RegReg(RAX, RAX);
                x.Mov32(RDX, R14, 0xE040);
                x.Test32RegReg(RDX, RDX);
                int no = x.JzRel32Placeholder();
                x.Mov32(R8, R14, 0xE050);
                x.And32Imm(R8, QwordMask);                                  // base
                x.Add32RegReg(RDX, R8);
                x.Add32Imm(RDX, 16);                                         // end
                x.MovReg32Reg32(R9, RCX);
                x.And32Imm(R9, QwordMask);
                x.Cmp32RegReg(R9, R8);
                int no2 = x.JbRel32Placeholder();
                x.Cmp32RegReg(R9, RDX);
                int no3 = x.JaeRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                Here(x, no, no2, no3);
                x.Ret();
            }

            // ================= WrapRing(ECX) -> EAX =================
            sWrapRing.Place(x);
            {
                x.Mov32(RAX, R14, 0xE040);
                x.And32Imm(RAX, QwordMask);
                x.And32RegReg(RAX, RCX);
                x.Mov32(RDX, R14, 0xE050);
                x.And32Imm(RDX, QwordMask);
                x.Add32RegReg(RAX, RDX);
                x.Ret();
            }

            // ================= Stadr(ECX): fromSPR as the stall source =================
            sStadr.Place(x);
            {
                x.Mov32(RAX, R14, 0xE000);
                x.Shr32Imm(RAX, 4);
                x.And32Imm(RAX, 3);
                x.Cmp32Imm(RAX, 2);
                int no = x.JnzRel32Placeholder();
                x.MovMem32(R14, 0xE060, RCX);
                // NotifyStallSourceProgress: the drain channel resumes.
                x.Mov32(RAX, R15, SStallDrain);
                x.MovReg32Imm32(RCX, 1);
                x.Cmp32Imm(RAX, 1);
                int resume = x.JeRel32Placeholder();
                x.MovReg32Imm32(RCX, 2);
                x.Cmp32Imm(RAX, 2);
                int resume2 = x.JeRel32Placeholder();
                x.MovReg32Imm32(RCX, 6);
                x.Cmp32Imm(RAX, 3);
                int resume3 = x.JeRel32Placeholder();
                x.Ret();
                Here(x, resume, resume2, resume3);
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, ResumeEntry);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                Here(x, no);
                x.Ret();
            }

            // ================= DrainWake: ResumeMfifoDrain =================
            sDrainWake.Place(x);
            {
                x.Mov32(RCX, R13, NMfifoDrain);
                x.Cmp32Imm(RCX, 1);
                int go = x.JeRel32Placeholder();
                x.Cmp32Imm(RCX, 2);
                int go2 = x.JeRel32Placeholder();
                x.Ret();
                Here(x, go, go2);
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, ResumeEntry);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                x.Ret();
            }

            // ================= Invalidate(ECX first word, EDX words) =================
            sInvalidate.Place(x);
            {
                const int RamWords = MainSize / 4;
                x.Test32RegReg(RDX, RDX);
                int any = x.JnzRel32Placeholder();
                x.Ret();
                Here(x, any);
                x.Cmp32Imm(RCX, RamWords);
                int inside = x.JbRel32Placeholder();
                x.Ret();
                Here(x, inside);
                x.MovReg32Imm32(RAX, RamWords);
                x.Sub32RegReg(RAX, RCX);
                x.Cmp32RegReg(RDX, RAX);
                int fits = x.JbeRel32Placeholder();
                x.MovReg32Reg32(RDX, RAX);
                Here(x, fits);
                x.MovReg32Reg32(R8, RDX);
                x.MovReg32Reg32(RDX, RCX);
                x.MovReg64Imm64(RCX, codeCacheCell);
                x.Mov64(RCX, RCX, 0);
                x.MovReg64Imm64(RAX, invalidate);
                x.JmpReg(RAX);
            }

            // ================= Read32(ECX) -> EAX: toSPR's tag read =================
            sRead32.Place(x);
            {
                x.SubRspImm32(40);
                x.MovMem32(X64Reg.RSP, 32, RCX);
                sClassify.Call(x);
                x.Mov32(RCX, X64Reg.RSP, 32);
                var ret = new List<int>();
                x.Cmp32Imm(RAX, 4);
                abortJumpsFromCopy.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RAX, 3);
                int zero = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 2);
                int vu = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 1);
                int scratch = x.JeRel32Placeholder();
                x.And32Imm(RCX, 0x1FFFFFFC);
                x.MovReg64Imm64(RAX, ram);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 4); x.Add64RegReg(RCX, RAX); }, write: false);
                x.Mov32BaseIndex(RAX, RAX, RCX);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, scratch);
                x.And32Imm(RCX, 0x3FFC);
                x.MovReg64Imm64(RAX, spr);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 4); x.Add64RegReg(RCX, RAX); }, write: false);
                x.Mov32BaseIndex(RAX, RAX, RCX);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, vu);
                EmitCallThunk(x, (long)(delegate* unmanaged<uint, uint>)&SprVuRead);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, zero);
                x.Xor32RegReg(RAX, RAX);
                Here(x, ret);
                x.AddRspImm32(40);
                x.Ret();
            }

            foreach (int j in abortJumpsFromCopy) x.PatchRel32(j, abort.Entry);
            x.PatchRel32(abortJumps[0], abortFor[0]);
            x.PatchRel32(abortJumps[1], abortFor[1]);
            foreach (Sub s in new[] { sFromCopy, sToCopy, sClassify, sInRing, sWrapRing, sStadr, sDrainWake, sInvalidate, sRead32, abort })
                s.Patch(x);
            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "EE DMA8/9 (SPR)",
                new[] { "fromSPR", "toSPR", "from copy", "to copy" },
                new[] { eHandler[0], eHandler[1], sFromCopy.Entry, sToCopy.Entry });
            HandlerTable[8] = (long)code + eHandler[0];
            HandlerTable[9] = (long)code + eHandler[1];
            abortJumpsFromCopy.Clear();
        }

        private static readonly int[] abortFor = new int[2];
        private static readonly int[] abortJumps = new int[2];
        private static readonly List<int> abortJumpsFromCopy = new();

        // dst = the SPR map's AlignDmaAddress(src): the scratchpad (0x7xxxxxxx) keeps its map.
        private static void EmitSprAlign(X64Emitter x, X64Reg src, X64Reg dst)
        {
            x.MovReg32Reg32(R11, src);
            x.And32Imm(R11, 0x70000000);
            x.Cmp32Imm(R11, 0x70000000);
            if (dst != src)
                x.MovReg32Reg32(dst, src);
            int main = x.JnzRel32Placeholder();
            x.And32Imm(dst, 0x3FF0);
            x.Or32Imm(dst, 0x70000000);
            int done = x.JmpRel32Placeholder();
            Here(x, main);
            x.And32Imm(dst, QwordMask);
            Here(x, done);
        }

        private static void EmitSprIncrementImm(X64Emitter x, X64Reg src, int bytes, X64Reg dst)
        {
            x.MovReg32Reg32(R11, src);
            x.And32Imm(R11, 0x70000000);
            x.Cmp32Imm(R11, 0x70000000);
            x.Lea32(dst, src, bytes);
            int main = x.JnzRel32Placeholder();
            x.And32Imm(dst, 0x3FF0);
            x.Or32Imm(dst, 0x70000000);
            int done = x.JmpRel32Placeholder();
            Here(x, main);
            x.And32Imm(dst, QwordMask);
            Here(x, done);
        }

        // One qword from the scratchpad (EDI) to RAM (R12D), split where the scratchpad wraps;
        // through copyToEe (the ring, invalidating) or copy (invalidated after the run).
        private static void EmitSprQwordToRam(X64Emitter x, long routine, long codeCacheCell, long spr, long ram, bool toEe)
        {
            // first = min(16, 16K - spr)
            x.MovReg32Imm32(RAX, 0x4000);
            x.Sub32RegReg(RAX, RDI);
            x.Cmp32Imm(RAX, 16);
            int k = x.JbeRel32Placeholder();
            x.MovReg32Imm32(RAX, 16);
            Here(x, k);
            for (int part = 0; part < 2; part++)
            {
                if (part == 1)
                {
                    // The rest from the scratchpad's start, after the first part.
                    x.Mov32(RAX, X64Reg.RSP, 60);
                    x.Cmp32Imm(RAX, 16);
                    int whole = x.JeRel32Placeholder();
                    x.Add32RegReg(R12, RAX);
                    x.Neg32(RAX);
                    x.Add32Imm(RAX, 16);
                    x.MovMem64(X64Reg.RSP, 32, RAX);
                    if (toEe)
                    {
                        x.MovReg64Imm64(RCX, codeCacheCell);
                        x.Mov64(RCX, RCX, 0);
                        x.MovMem64(X64Reg.RSP, 40, RCX);
                    }
                    x.MovReg64Imm64(RCX, spr);
                    x.Xor32RegReg(RDX, RDX);
                    x.MovReg64Imm64(R8, ram);
                    x.MovReg32Reg32(R9, R12);
                    x.MovReg64Imm64(RAX, routine);
                    x.CallReg(RAX);
                    Here(x, whole);
                    break;
                }
                x.MovMem64(X64Reg.RSP, 32, RAX);
                x.MovMem32(X64Reg.RSP, 60, RAX);
                if (toEe)
                {
                    x.MovReg64Imm64(RCX, codeCacheCell);
                    x.Mov64(RCX, RCX, 0);
                    x.MovMem64(X64Reg.RSP, 40, RCX);
                }
                x.MovReg64Imm64(RCX, spr);
                x.MovReg32Reg32(RDX, RDI);
                x.MovReg64Imm64(R8, ram);
                x.MovReg32Reg32(R9, R12);
                x.MovReg64Imm64(RAX, routine);
                x.CallReg(RAX);
            }
        }

        // A thunk into the VU side (the frame already aligned with its shadow space).
        private static void EmitCallThunk(X64Emitter x, long thunk)
        {
            x.MovReg64Imm64(RAX, thunk);
            x.CallReg(RAX);
        }
    }
}
