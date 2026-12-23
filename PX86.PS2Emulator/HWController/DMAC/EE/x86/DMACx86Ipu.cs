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
    //  DMA channels 3 (fromIPU) and 4 (toIPU), emitted, with the IPU's emitted backend:
    //  each run feeds (or drains) the IPU through its own native DmaTo/DmaFrom as far as
    //  its FIFOs allow -- main RAM, the scratchpad, unpopulated RAM (zeros in, discarded
    //  out), a bus error past it -- toIPU in normal and source-chain mode (REFE/CNT/NEXT/
    //  REF/REFS/CALL/RET/END, TIE, the tag latched, the terminal remembered, tags fetched
    //  only while the IPU asks for input), fromIPU with D_STADR following it as stall
    //  source and the code the drain overwrote invalidated. The IPU's raised events (its
    //  interrupt, the wakes of either channel) are acted on after each run.
    //
    //  A run that moved something lets the pump run the channel again now; one that moved
    //  nothing parks on the fallback re-poll (a native event, saved under the managed
    //  callback's name). With the IPU on its managed backend the managed handler runs.
    //
    //  The handlers: ECX the channel, EDX resume; EAX 1 when the DMAC completes the transfer.
    //  Entries: KickIpuFrom(), KickIpuTo(), Pump(), ScheduleIpuFrom/ToResume(ECX delay).
    // ============================================================================
    internal static unsafe partial class DmacNative
    {
        // [0] the IPU's IPUState*, [1] its emitted DmaTo, [2] its emitted DmaFrom (0: no
        // native backend built yet). Filled by the IPU's builder.
        internal static readonly long* IpuCells = (long*)NativeMemory.AllocZeroed(4, 8);
        internal const int IpuFromEventKind = 4, IpuToEventKind = 5;
        internal static long KickIpuFromEntry, KickIpuToEntry, PumpIpuEntry, ScheduleIpuFromEntry, ScheduleIpuToEntry;
        internal static long IpuFromEventEntry, IpuToEventEntry;

        private static readonly int SIpu3Sched = S(nameof(Dmac.DmacState.Ipu3ResumeScheduled));
        private static readonly int SIpu4Sched = S(nameof(Dmac.DmacState.Ipu4ResumeScheduled));
        private static readonly int SIpuPumpActive = S(nameof(Dmac.DmacState.IpuPumpActive));
        private static readonly int SIpuWant3 = S(nameof(Dmac.DmacState.IpuPumpWant3));
        private static readonly int SIpuWant4 = S(nameof(Dmac.DmacState.IpuPumpWant4));
        private const int RDeviceArmed = 0x2C, RChainTerminal = 0x30;
        private static int Ip(string f) => (int)Marshal.OffsetOf<IPUState>(f);
        // Zeros for a feed from unpopulated RAM; a sink for a drain into it (8 qwords: the FIFO).
        private static readonly byte* IpuZeroQwords = (byte*)NativeMemory.AlignedAlloc(128, 64);
        private static readonly byte* IpuDiscardQwords = (byte*)NativeMemory.AlignedAlloc(128, 64);

        // Frame locals.
        private const int IMadr = 32, IQwc = 36, ITadr = 40, ISeq = 48, IAddr = 56, IRemain = 60, IStep = 64,
            IFault = 68, IRamStart = 72, IRamEnd = 76, IChcr = 80, IFrame = 0x58;

        internal static void BuildIpuChannels()
        {
            new Span<byte>(IpuZeroQwords, 128).Clear();
            var x = new X64Emitter();
            long hwRegs = SprKickX86.HwRegsAddress;
            long ram = (long)X86.NativeHelpers.EeRamPtr;
            long spr = (long)X86.NativeHelpers.EeScratchpadPtr;
            long invalidate = X86.NativeHelpers.InvalidateEeRangeRoutine;
            long codeCacheCell = (long)(SprKickX86.Ctx + 96 / 8);
            const int D3 = 0xB000, D4 = 0xB400;
            int ipuEvents = Ip(nameof(IPUState.EventFlags)), ipuX86 = Ip(nameof(IPUState.RunX86Mode));
            int ipuOut = Ip(nameof(IPUState.OutputCount)), ipuFromReady = Ip(nameof(IPUState.FromIpuReady));
            int ipuInputReq = Ip(nameof(IPUState.InputDataRequested));

            var sPump = new Sub();
            var sFeed = new Sub();       // DmaToIpu(ECX madr, EDX qwc) -> EAX complete
            var sDrain = new Sub();      // DmaFromIpu(ECX madr, EDX qwc) -> EAX complete
            var sEvents = new Sub();     // the IPU's raised events
            var sResolve = new Sub();    // (ECX address, EDX channel) -> RAX pointer (0 unpopulated), EDX bytes; CF bus error
            var sRead32 = new Sub();     // ReadDma32(ECX) -> EAX (a bus error: R8D 1)
            var sAbort = new Sub();      // AbortBusError(ECX channel)
            var sStadr = new Sub();      // UpdateStadrIfFromIpuStall
            var sNotify = new Sub();     // NotifyStallSourceProgress

            // ================= the handlers =================
            int[] eHandler = new int[2];
            for (int h = 0; h < 2; h++)
            {
                int ch = h == 0 ? 3 : 4;
                int dBase = ch == 3 ? D3 : D4;
                int sWant = ch == 3 ? SIpuWant3 : SIpuWant4;
                eHandler[h] = x.Position;
                // The IPU on its managed backend (or none yet): the managed handler.
                x.MovReg64Imm64(RAX, (long)IpuCells);
                x.Mov64(RAX, RAX, 0);
                x.Test64RegReg(RAX, RAX);
                int noIpu = x.JzRel32Placeholder();
                x.CmpMem8Imm8(RAX, ipuX86, 0);
                int managedIpu = x.JeRel32Placeholder();
                x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
                x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(IFrame);
                x.MovReg64Imm64(R15, (long)Dmac.S);
                x.MovReg64Imm64(R14, hwRegs);
                x.MovReg64Imm64(R13, (long)Dmac.Native);
                x.MovReg64Reg64(R12, RAX);                                   // IPUState*
                x.Lea64(RBX, R15, SBlocks + ch * RSize);                     // the request
                x.MovMem32Imm32(RBX, RHandlerExecuting, 1);
                x.Mov64(RAX, RBX, RSequence);
                x.MovMem64(X64Reg.RSP, ISeq, RAX);
                x.Mov32(RAX, R14, dBase + MADR); x.MovMem32(X64Reg.RSP, IMadr, RAX);
                x.Mov32(RAX, R14, dBase + QWC); x.MovMem32(X64Reg.RSP, IQwc, RAX);
                x.Mov32(RAX, R14, dBase + TADR); x.MovMem32(X64Reg.RSP, ITadr, RAX);
                var result = new List<int>();                                // EAX the result
                if (ch == 3)
                {
                    // ---- RunAtomicIpuFrom ----
                    sStadr.Call(x);
                    x.MovReg32Imm32(RAX, 1);
                    x.CmpMem32Imm8(R14, D3 + QWC, 0); result.Add(x.JeRel32Placeholder());
                    x.Mov32(RCX, R14, D3 + MADR);
                    x.Mov32(RDX, R14, D3 + QWC);
                    sDrain.Call(x);
                    x.MovReg32Reg32(RSI, RAX);
                    x.Mov32(RCX, R14, D3 + MADR);
                    x.Cmp32(RCX, X64Reg.RSP, IMadr);
                    int same = x.JeRel32Placeholder();
                    sStadr.Call(x);
                    Here(x, same);
                    x.MovReg32Reg32(RAX, RSI);
                }
                else
                {
                    // ---- RunAtomicIpuTo: by the CHCR's mode ----
                    x.Mov32(RSI, R14, D4 + CHCR);
                    x.MovMem32(X64Reg.RSP, IChcr, RSI);
                    x.MovReg32Reg32(RAX, RSI);
                    x.Shr32Imm(RAX, 2);
                    x.And32Imm(RAX, 3);
                    x.Cmp32Imm(RAX, 1);
                    int chain = x.JeRel32Placeholder();
                    x.Test32RegReg(RAX, RAX);
                    int normal = x.JzRel32Placeholder();
                    x.Xor32RegReg(RAX, RAX);                                 // another mode: nothing
                    result.Add(x.JmpRel32Placeholder());

                    // -- normal --
                    Here(x, normal);
                    x.MovReg32Imm32(RAX, 1);
                    x.CmpMem32Imm8(R14, D4 + QWC, 0); result.Add(x.JeRel32Placeholder());
                    x.Mov32(RCX, R14, D4 + MADR);
                    x.Mov32(RDX, R14, D4 + QWC);
                    sFeed.Call(x);
                    x.MovReg32Reg32(RDI, RAX);                               // the request sync uses RAX
                    EmitIpuRequestSync(x, D4);
                    x.MovReg32Reg32(RAX, RDI);
                    result.Add(x.JmpRel32Placeholder());

                    // -- source chain --
                    Here(x, chain);
                    x.CmpMem32Imm8(RBX, RDeviceArmed, 0);
                    int armed = x.JnzRel32Placeholder();
                    x.MovMem32Imm32(RBX, RDeviceArmed, 1);
                    x.CmpMem32Imm8(R14, D4 + QWC, 0);
                    int armed2 = x.JeRel32Placeholder();
                    // InitialSourceChainPayloadEndsDma: the CHCR's tag as the last one read.
                    x.MovReg32Reg32(RCX, RSI);
                    x.MovReg32Reg32(RDX, RSI);
                    EmitTagEndsDma(x);
                    x.Test32RegReg(RAX, RAX);
                    int armed3 = x.JzRel32Placeholder();
                    x.MovMem32Imm32(RBX, RChainTerminal, 1);
                    Here(x, armed, armed2, armed3);
                    int walk = x.Position;
                    {
                        x.CmpMem32Imm8(R14, D4 + QWC, 0);
                        int noPayload = x.JeRel32Placeholder();
                        x.Mov32(RBP, R14, D4 + MADR);                         // before
                        x.MovReg32Reg32(RCX, RBP);
                        x.Mov32(RDX, R14, D4 + QWC);
                        sFeed.Call(x);
                        x.MovReg32Reg32(RDI, RAX);                            // the payload done
                        // A CNT tag's payload: TADR follows MADR.
                        x.Mov32(RAX, R14, D4 + CHCR);
                        x.Shr32Imm(RAX, 28);
                        x.And32Imm(RAX, 7);
                        x.Cmp32Imm(RAX, 1);
                        int notCnt = x.JnzRel32Placeholder();
                        x.Mov32(RAX, R14, D4 + MADR);
                        x.Cmp32RegReg(RAX, RBP);
                        int notCnt2 = x.JeRel32Placeholder();
                        x.MovMem32(R14, D4 + TADR, RAX);
                        Here(x, notCnt, notCnt2);
                        EmitIpuRequestSync(x, D4);
                        x.Xor32RegReg(RAX, RAX);
                        x.Test32RegReg(RDI, RDI); result.Add(x.JzRel32Placeholder());   // FIFO backpressure
                        x.CmpMem32Imm8(RBX, RChainTerminal, 0);
                        int notTerminal = x.JeRel32Placeholder();
                        EmitRememberIpu4(x, D4);
                        x.MovReg32Imm32(RAX, 1);
                        result.Add(x.JmpRel32Placeholder());
                        Here(x, noPayload, notTerminal);
                        // Tag fetches obey the input request too.
                        x.Xor32RegReg(RAX, RAX);
                        x.CmpMem8Imm8(R12, ipuInputReq, 0); result.Add(x.JeRel32Placeholder());
                        // The tag at TADR.
                        x.Mov32(RCX, R14, D4 + TADR);
                        EmitAlign(x, RCX, RBP);                               // tagAddr
                        x.MovReg32Reg32(RCX, RBP);
                        sRead32.Call(x);
                        x.Test32RegReg(R8, R8);
                        var busError = new List<int> { x.JnzRel32Placeholder() };
                        x.MovReg32Reg32(RDI, RAX);                            // tag low
                        x.Lea32(RCX, RBP, 4);
                        sRead32.Call(x);
                        x.Test32RegReg(R8, R8);
                        busError.Add(x.JnzRel32Placeholder());
                        x.MovMem32(X64Reg.RSP, IAddr, RAX);                   // ADDR (raw)
                        x.Lea32(RCX, RBP, 8);
                        sRead32.Call(x);                                      // tag high: read, unused
                        x.Test32RegReg(R8, R8);
                        busError.Add(x.JnzRel32Placeholder());
                        x.Lea32(RCX, RBP, 12);
                        sRead32.Call(x);
                        x.Test32RegReg(R8, R8);
                        busError.Add(x.JnzRel32Placeholder());
                        // TADR the tag; the tag latched into CHCR[31:16] (and the request's copy).
                        x.MovMem32(R14, D4 + TADR, RBP);
                        x.MovReg32Reg32(RCX, RDI);
                        x.And32Imm(RCX, unchecked((int)0xFFFF0000));
                        x.Mov32(RDX, R14, D4 + CHCR);
                        x.And32Imm(RDX, 0xFFFF);
                        x.Or32RegReg(RDX, RCX);
                        x.MovMem32(R14, D4 + CHCR, RDX);
                        x.Mov32(RDX, R15, SActiveMask);
                        x.Or32(RDX, R15, SPendingMask);
                        x.Test32Imm(RDX, 1 << 4);
                        int noBlock = x.JzRel32Placeholder();
                        x.Mov32(RDX, RBX, RChcr);
                        x.And32Imm(RDX, 0xFFFF);
                        x.Or32RegReg(RDX, RCX);
                        x.MovMem32(RBX, RChcr, RDX);
                        Here(x, noBlock);
                        // nextTag, ADDR aligned; by ID: the data (RSI) and the next TADR (RDX).
                        EmitIncrementImm(x, RBP, 16, R9);                     // nextTag
                        x.Mov32(RCX, X64Reg.RSP, IAddr);
                        EmitAlign(x, RCX, R10);                               // addr
                        x.Xor32RegReg(R11, R11);                              // terminal
                        x.MovReg32Reg32(RAX, RDI);
                        x.Shr32Imm(RAX, 28);
                        x.And32Imm(RAX, 7);
                        var ids = new int[8];
                        for (int id = 0; id < 8; id++)
                        {
                            x.Cmp32Imm(RAX, id);
                            ids[id] = x.JeRel32Placeholder();
                        }
                        var byId = new List<int>();
                        Here(x, ids[0]);                                      // REFE
                        x.MovReg32Reg32(RSI, R10); x.MovReg32Reg32(RDX, R9); x.MovReg32Imm32(R11, 1);
                        byId.Add(x.JmpRel32Placeholder());
                        Here(x, ids[1]);                                      // CNT
                        x.MovReg32Reg32(RSI, R9); x.MovReg32Reg32(RDX, R9);
                        byId.Add(x.JmpRel32Placeholder());
                        Here(x, ids[2]);                                      // NEXT
                        x.MovReg32Reg32(RSI, R9); x.MovReg32Reg32(RDX, R10);
                        byId.Add(x.JmpRel32Placeholder());
                        Here(x, ids[3], ids[4]);                              // REF, REFS
                        x.MovReg32Reg32(RSI, R10); x.MovReg32Reg32(RDX, R9);
                        byId.Add(x.JmpRel32Placeholder());
                        Here(x, ids[5], ids[6]);                              // CALL, RET (none on IPU1)
                        x.MovReg32Reg32(RSI, R10); x.MovReg32Reg32(RDX, RBP); x.MovReg32Imm32(R11, 1);
                        byId.Add(x.JmpRel32Placeholder());
                        Here(x, ids[7]);                                      // END
                        x.MovReg32Reg32(RSI, R9); x.MovReg32Reg32(RDX, RBP); x.MovReg32Imm32(R11, 1);
                        Here(x, byId);
                        // SourceChainTagEndsDma(tag, the run's CHCR).
                        x.MovMem32(X64Reg.RSP, IAddr, RDX);
                        x.MovReg32Reg32(RCX, RDI);
                        x.Mov32(RDX, X64Reg.RSP, IChcr);
                        x.MovMem32(X64Reg.RSP, IRemain, R11);
                        x.MovMem32(X64Reg.RSP, IStep, RSI);
                        EmitTagEndsDma(x);
                        x.Mov32(RSI, X64Reg.RSP, IStep);
                        x.Mov32(R11, X64Reg.RSP, IRemain);
                        x.Or32RegReg(R11, RAX);
                        x.Mov32(RDX, X64Reg.RSP, IAddr);
                        // MADR, TADR, QWC; the request's copy; the terminal flag.
                        EmitAlign(x, RSI, RAX);
                        x.MovMem32(R14, D4 + MADR, RAX);
                        EmitAlign(x, RDX, RAX);
                        x.MovMem32(R14, D4 + TADR, RAX);
                        x.MovReg32Reg32(RAX, RDI);
                        x.And32Imm(RAX, 0xFFFF);
                        x.MovMem32(R14, D4 + QWC, RAX);
                        EmitIpuRequestSync(x, D4);
                        x.MovMem32(RBX, RChainTerminal, R11);
                        // A terminal tag with no payload ends the DMA now.
                        x.Test32RegReg(R11, R11);
                        x.PatchRel32(x.JzRel32Placeholder(), walk);
                        x.CmpMem32Imm8(R14, D4 + QWC, 0);
                        x.PatchRel32(x.JnzRel32Placeholder(), walk);
                        EmitRememberIpu4(x, D4);
                        x.MovReg32Imm32(RAX, 1);
                        result.Add(x.JmpRel32Placeholder());
                        // A tag read past the bus: the channel aborted, nothing complete.
                        Here(x, busError);
                        x.MovReg32Imm32(RCX, 4);
                        sAbort.Call(x);
                        x.Xor32RegReg(RAX, RAX);
                        result.Add(x.JmpRel32Placeholder());
                    }
                }
                // ---- the handler's tail ----
                Here(x, result);
                x.MovMem32Imm32(RBX, RHandlerExecuting, 0);
                x.Test32RegReg(RAX, RAX);
                var epilogue = new List<int> { x.JnzRel32Placeholder() };
                // Still this channel's request: moved something, the pump runs it again now;
                // moved nothing, it parks on the fallback re-poll.
                x.Mov32(RCX, R15, SActiveMask);
                x.Test32Imm(RCX, 1 << ch); epilogue.Add(x.JzRel32Placeholder());
                x.Mov64(RCX, RBX, RSequence);
                x.Cmp64(RCX, X64Reg.RSP, ISeq); epilogue.Add(x.JnzRel32Placeholder());
                x.Mov32(RCX, R14, dBase + MADR);
                x.Cmp32(RCX, X64Reg.RSP, IMadr);
                var moved = new List<int> { x.JnzRel32Placeholder() };
                x.Mov32(RCX, R14, dBase + QWC);
                x.Cmp32(RCX, X64Reg.RSP, IQwc);
                moved.Add(x.JnzRel32Placeholder());
                if (ch == 4)
                {
                    x.Mov32(RCX, R14, dBase + TADR);
                    x.Cmp32(RCX, X64Reg.RSP, ITadr);
                    moved.Add(x.JnzRel32Placeholder());
                }
                x.MovReg32Imm32(RCX, (int)Dmac.IPU_FROM_RETRY_DELAY_TICKS);  // IpuFromDrainDelay
                x.MovReg64Imm64(RAX, 0);                                     // patched below
                int schedImm = x.Position - 8;
                x.CallReg(RAX);
                int parked = x.JmpRel32Placeholder();
                Here(x, moved);
                x.MovMem8Imm8(R15, sWant, 1);
                sPump.Call(x);
                Here(x, parked);
                x.Xor32RegReg(RAX, RAX);
                Here(x, epilogue);
                x.AddRspImm32(IFrame);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
                x.Ret();
                Here(x, noIpu, managedIpu);
                x.MovReg64Imm64(RAX, ManagedHandlerStub);
                x.JmpReg(RAX);
                // The schedule entry's address, once known.
                pendingSchedPatches.Add((schedImm, ch));
            }

            // ================= Pump(): the IPU channels while either wants to run =================
            int ePump = x.Position;
            sPump.Place(x);
            {
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg64Imm64(RBX, (long)Dmac.S);
                x.CmpMem8Imm8(RBX, SIpuPumpActive, 0);
                int busy = x.JnzRel32Placeholder();
                x.MovMem8Imm8(RBX, SIpuPumpActive, 1);
                int loop = x.Position;
                x.CmpMem8Imm8(RBX, SIpuWant3, 0);
                int no3 = x.JeRel32Placeholder();
                x.MovMem8Imm8(RBX, SIpuWant3, 0);
                x.MovReg32Imm32(RCX, 3);
                x.MovReg64Imm64(RAX, ResumeEntry);
                x.CallReg(RAX);
                Here(x, no3);
                x.CmpMem8Imm8(RBX, SIpuWant4, 0);
                int no4 = x.JeRel32Placeholder();
                x.MovMem8Imm8(RBX, SIpuWant4, 0);
                x.MovReg32Imm32(RCX, 4);
                x.MovReg64Imm64(RAX, ResumeEntry);
                x.CallReg(RAX);
                Here(x, no4);
                x.Movzx32FromMem8(RAX, RBX, SIpuWant3);
                x.Movzx32FromMem8(RCX, RBX, SIpuWant4);
                x.Or32RegReg(RAX, RCX);
                x.PatchRel32(x.JnzRel32Placeholder(), loop);
                x.MovMem8Imm8(RBX, SIpuPumpActive, 0);
                Here(x, busy);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= KickIpuFrom() / KickIpuTo(): an edge wake =================
            int eKickFrom = x.Position;
            x.MovReg64Imm64(RAX, (long)Dmac.S);
            x.MovMem8Imm8(RAX, SIpuWant3, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), ePump);
            int eKickTo = x.Position;
            x.MovReg64Imm64(RAX, (long)Dmac.S);
            x.MovMem8Imm8(RAX, SIpuWant4, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), ePump);

            // ================= the fallback re-poll events (RCX the state, unused) =================
            int eFromEvent = x.Position;
            x.MovReg64Imm64(RAX, (long)Dmac.S);
            x.MovMem8Imm8(RAX, SIpu3Sched, 0);
            x.MovMem8Imm8(RAX, SIpuWant3, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), ePump);
            int eToEvent = x.Position;
            x.MovReg64Imm64(RAX, (long)Dmac.S);
            x.MovMem8Imm8(RAX, SIpu4Sched, 0);
            x.MovMem8Imm8(RAX, SIpuWant4, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), ePump);

            // ================= ScheduleIpuFrom/ToResume(ECX delay) =================
            int[] eSched = new int[2];
            for (int h = 0; h < 2; h++)
            {
                eSched[h] = x.Position;
                int flag = h == 0 ? SIpu3Sched : SIpu4Sched;
                uint retry = h == 0 ? Dmac.IPU_FROM_RETRY_DELAY_TICKS : Dmac.IPU_TO_RETRY_DELAY_TICKS;
                x.MovReg32Reg32(RCX, RCX);                                   // the int delay, zero-extended
                x.MovReg64Imm64(RAX, (long)Dmac.S);
                x.CmpMem8Imm8(RAX, flag, 0);
                int already = x.JnzRel32Placeholder();
                x.MovMem8Imm8(RAX, flag, 1);
                x.Cmp32Imm(RCX, (int)retry);
                int longer = x.JgRel32Placeholder();
                x.MovReg32Imm32(RCX, (int)retry);
                Here(x, longer);
                x.Test32RegReg(RCX, RCX);
                int some = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RCX, 1);
                Here(x, some);
                x.MovReg32Imm32(RDX, h == 0 ? IpuFromEventKind : IpuToEventKind);
                x.Xor32RegReg(R8, R8);
                x.MovReg64Imm64(RAX, EventQueueNative.PushEntry);
                x.JmpReg(RAX);                                               // tail call
                Here(x, already);
                x.Ret();
            }

            // ================= DmaToIpu(ECX madr, EDX qwc) -> EAX complete (R12 the IPU) =================
            // DmaFromIpu(ECX madr, EDX qwc) -> EAX complete. The same walk: resolved spans,
            // the IPU's own feed/drain per span, MADR/QWC written back, the events after.
            for (int dir = 0; dir < 2; dir++)
            {
                bool from = dir == 1;
                int dBase = from ? D3 : D4;
                int ch = from ? 3 : 4;
                (from ? sDrain : sFeed).Place(x);
                x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(RBP);
                x.SubRspImm32(56);                                           // 8 + 32 + 56: aligned
                var done = new List<int>();
                if (from)
                {
                    // A zero-QWC start (0x10000) with nothing buffered underflows, done.
                    x.Cmp32Imm(RDX, 0x10000);
                    int notZero = x.JnzRel32Placeholder();
                    x.CmpMem32Imm8(R12, ipuOut, 0);
                    int notZero2 = x.JnzRel32Placeholder();
                    x.MovMem32Imm32(R14, D3 + QWC, 0);
                    x.MovMem8Imm8(R12, ipuFromReady, 0);
                    x.MovReg32Imm32(RAX, 1);
                    done.Add(x.JmpRel32Placeholder());
                    Here(x, notZero, notZero2);
                }
                EmitIncrementImm(x, RCX, 0, RBX);                            // the address
                x.MovReg32Reg32(RSI, RDX);                                   // remaining
                x.MovReg32Reg32(RDI, RDX);                                   // this step's budget
                x.Xor32RegReg(RBP, RBP);                                     // bit 0 faulted
                x.MovMem32Imm32(X64Reg.RSP, 40, -1);                         // RAM span start
                x.MovMem32Imm32(X64Reg.RSP, 44, 0);                          // RAM span end
                int span = x.Position;
                x.Test32RegReg(RDI, RDI);
                int walked = x.JzRel32Placeholder();
                x.Test32RegReg(RSI, RSI);
                int walked2 = x.JzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RDX, ch);
                sResolve.Call(x);                                            // RAX ptr, EDX bytes, R8D kind
                x.Cmp32Imm(R8, 3);
                int noBus = x.JnzRel32Placeholder();
                x.Or32Imm(RBP, 1);                                           // bus error (aborted)
                int walked3 = x.JmpRel32Placeholder();
                Here(x, noBus);
                x.Shr32Imm(RDX, 4);                                          // contiguous qwords
                int contiguous = x.JnzRel32Placeholder();
                x.Or32Imm(RBP, 1);
                int walked4 = x.JmpRel32Placeholder();
                Here(x, contiguous);
                x.MovReg32Reg32(R9, RSI);
                x.Cmp32RegReg(R9, RDI); x.Cmova32RegReg(R9, RDI);
                x.Cmp32RegReg(R9, RDX); x.Cmova32RegReg(R9, RDX);             // chunk
                x.Cmp32Imm(R8, 2);
                int populated = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RAX, 8);
                x.Cmp32RegReg(R9, RAX); x.Cmova32RegReg(R9, RAX);             // the FIFO's depth
                x.MovReg64Imm64(RAX, (long)(from ? IpuDiscardQwords : IpuZeroQwords));
                Here(x, populated);
                x.MovMem32(X64Reg.RSP, 32, R8);                              // the span's kind
                x.MovMem64(X64Reg.RSP, 48, RAX);                             // its pointer
                x.MovReg64Reg64(RDX, RAX);
                x.MovReg64Reg64(RCX, R12);
                x.MovReg32Reg32(R8, R9);
                x.MovReg32Reg32(R9, RDI);
                // RDX its pointer, R8D the qwords it may take.
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDownloadCheck(x, () => { x.MovReg64Reg64(RCX, RDX); x.MovReg32Reg32(RDX, R8); x.Shl32Imm(RDX, 4); });
                x.MovReg64Imm64(RAX, (long)(IpuCells + (from ? 2 : 1)));
                x.Mov64(RAX, RAX, 0);
                x.CallReg(RAX);                                              // moved
                x.Test32RegReg(RAX, RAX);
                int walked5 = x.JzRel32Placeholder();
                // EAX qwords moved at the span's pointer ([RSP+48]; 32 more under the check's saves).
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Reg32(RDX, RAX); x.Shl32Imm(RDX, 4); x.Mov64(RCX, X64Reg.RSP, 48 + 32); }, write: from);
                if (from)
                {
                    // The drain wrote main RAM: the span it covered, for the code cache.
                    x.CmpMem32Imm8(X64Reg.RSP, 32, 1);
                    int notRam = x.JnzRel32Placeholder();
                    x.Mov64(RCX, X64Reg.RSP, 48);
                    x.MovReg64Imm64(RDX, ram);
                    x.Sub64RegReg(RCX, RDX);                                  // the offset
                    x.Cmp32(RCX, X64Reg.RSP, 40);
                    int notLower = x.JaeRel32Placeholder();
                    x.MovMem32(X64Reg.RSP, 40, RCX);
                    Here(x, notLower);
                    x.MovReg32Reg32(RDX, RAX);
                    x.Shl32Imm(RDX, 4);
                    x.Add32RegReg(RDX, RCX);
                    x.Cmp32(RDX, X64Reg.RSP, 44);
                    int notHigher = x.JbeRel32Placeholder();
                    x.MovMem32(X64Reg.RSP, 44, RDX);
                    Here(x, notHigher, notRam);
                }
                x.Sub32RegReg(RSI, RAX);
                x.Sub32RegReg(RDI, RAX);
                x.Shl32Imm(RAX, 4);
                EmitIncrementReg(x, RBX, RAX, RCX);
                x.MovReg32Reg32(RBX, RCX);
                x.PatchRel32(x.JmpRel32Placeholder(), span);
                Here(x, walked, walked2, walked3, walked4, walked5);
                if (from)
                {
                    x.Mov32(RDX, X64Reg.RSP, 40);
                    x.Cmp32(RDX, X64Reg.RSP, 44);
                    int noInvalidate = x.JaeRel32Placeholder();
                    x.Mov32(R8, X64Reg.RSP, 44);
                    x.Sub32RegReg(R8, RDX);
                    x.Add32Imm(R8, 3);
                    x.Shr32Imm(R8, 2);                                        // words
                    x.Shr32Imm(RDX, 2);                                       // the first word
                    x.MovReg32Imm32(RAX, 0x02000000 / 4);
                    x.Sub32RegReg(RAX, RDX);
                    x.Cmp32RegReg(R8, RAX); x.Cmova32RegReg(R8, RAX);
                    x.MovReg64Imm64(RCX, codeCacheCell);
                    x.Mov64(RCX, RCX, 0);
                    x.MovReg64Imm64(RAX, invalidate);
                    x.CallReg(RAX);
                    Here(x, noInvalidate);
                }
                x.MovMem32(R14, dBase + MADR, RBX);
                x.MovMem32(R14, dBase + QWC, RSI);
                if (from)
                {
                    x.Test32Imm(RBP, 1);
                    int clear = x.JnzRel32Placeholder();
                    x.Test32RegReg(RSI, RSI);
                    int keep = x.JnzRel32Placeholder();
                    Here(x, clear);
                    x.MovMem8Imm8(R12, ipuFromReady, 0);
                    Here(x, keep);
                }
                sEvents.Call(x);
                x.Xor32RegReg(RAX, RAX);
                x.Test32Imm(RBP, 1);
                done.Add(x.JnzRel32Placeholder());
                x.Test32RegReg(RSI, RSI);
                done.Add(x.JnzRel32Placeholder());
                x.MovReg32Imm32(RAX, 1);
                Here(x, done);
                x.AddRspImm32(56);
                x.Pop(RBP); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= the IPU's raised events: its interrupt, the channel wakes =================
            sEvents.Place(x);
            {
                x.Push(RBX);
                x.SubRspImm32(32);
                x.Mov32(RBX, R12, ipuEvents);
                x.Test32RegReg(RBX, RBX);
                int none = x.JzRel32Placeholder();
                x.MovMem32Imm32(R12, ipuEvents, 0);
                x.Test32Imm(RBX, (int)IPUx86Constants.EventIrq);
                int noIrq = x.JzRel32Placeholder();
                x.MovReg32Imm32(RCX, 1 << 8);                                // INTC.IPU
                x.MovReg64Imm64(RAX, IntcNative.RaiseEntry);
                x.CallReg(RAX);
                Here(x, noIrq);
                x.Test32Imm(RBX, (int)IPUx86Constants.EventDmaTo);
                int noTo = x.JzRel32Placeholder();
                x.MovReg64Imm64(RAX, (long)Dmac.S);
                x.MovMem8Imm8(RAX, SIpuWant4, 1);
                sPump.Call(x);
                Here(x, noTo);
                x.Test32Imm(RBX, (int)IPUx86Constants.EventDmaFrom);
                int noFrom = x.JzRel32Placeholder();
                x.MovReg64Imm64(RAX, (long)Dmac.S);
                x.MovMem8Imm8(RAX, SIpuWant3, 1);
                sPump.Call(x);
                Here(x, noFrom, none);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= Resolve(ECX address, EDX channel) =================
            // -> RAX the pointer, EDX the bytes to the region's end, R8D the kind: 0 the
            // scratchpad, 1 main RAM, 2 unpopulated (zeros / discarded), 3 a bus error (the
            // channel aborted). TryResolveDeviceMemory.
            sResolve.Place(x);
            {
                var ret = new List<int>();
                x.MovReg32Reg32(RAX, RCX);
                x.And32Imm(RAX, 0x1FFFFFFC);                                  // offset
                x.Test32Imm(RCX, unchecked((int)Spr));
                int scratch = x.JnzRel32Placeholder();
                x.MovReg32Reg32(R8, RAX);
                x.Sub32Imm(R8, 0x10000000);
                x.Cmp32Imm(R8, 0x4000);
                int scratch2 = x.JbRel32Placeholder();
                x.Cmp32Imm(RAX, MainSize);
                int notMain = x.JaeRel32Placeholder();
                x.MovReg32Imm32(R8, MainSize);
                x.Sub32RegReg(R8, RAX);
                x.MovReg32Reg32(RCX, RAX);
                x.MovReg32Reg32(RDX, R8);
                x.MovReg64Imm64(RAX, ram);
                x.Add64RegReg(RAX, RCX);
                x.MovReg32Imm32(R8, 1);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, notMain);
                x.Cmp32Imm(RAX, 0x10000000);
                int bus = x.JaeRel32Placeholder();
                x.MovReg32Imm32(RDX, 0x10000000);
                x.Sub32RegReg(RDX, RAX);
                x.Xor32RegReg(RAX, RAX);
                x.MovReg32Imm32(R8, 2);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, scratch, scratch2);
                x.MovReg32Reg32(RAX, RCX);
                x.And32Imm(RAX, 0x3FFC);
                x.MovReg32Imm32(RDX, 0x4000);
                x.Sub32RegReg(RDX, RAX);
                x.MovReg64Imm64(RCX, spr);
                x.Add64RegReg(RAX, RCX);
                x.Xor32RegReg(R8, R8);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, bus);
                x.SubRspImm32(40);
                x.MovReg32Reg32(RCX, RDX);
                sAbort.Call(x);
                x.AddRspImm32(40);
                x.Xor32RegReg(RAX, RAX);
                x.Xor32RegReg(RDX, RDX);
                x.MovReg32Imm32(R8, 3);
                Here(x, ret);
                x.Ret();
            }

            // ================= ReadDma32(ECX) -> EAX; R8D 1: a bus error =================
            sRead32.Place(x);
            {
                var ret = new List<int>();
                x.Xor32RegReg(R8, R8);
                x.Test32Imm(RCX, unchecked((int)Spr));
                int scratch = x.JnzRel32Placeholder();
                x.And32Imm(RCX, 0x1FFFFFFF);
                x.Cmp32Imm(RCX, MainSize);
                int notMain = x.JaeRel32Placeholder();
                x.And32Imm(RCX, ~3);
                x.MovReg64Imm64(RAX, ram);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 4); x.Add64RegReg(RCX, RAX); }, write: false);
                x.Mov32BaseIndexDisp(RAX, RAX, RCX, 0);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, notMain);
                x.Xor32RegReg(RAX, RAX);
                x.Cmp32Imm(RCX, 0x10000000); ret.Add(x.JbRel32Placeholder());    // unpopulated: 0
                x.Cmp32Imm(RCX, 0x10004000);
                int bus = x.JaeRel32Placeholder();
                Here(x, scratch);
                x.And32Imm(RCX, 0x3FFC);
                x.MovReg64Imm64(RAX, spr);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 4); x.Add64RegReg(RCX, RAX); }, write: false);
                x.Mov32BaseIndexDisp(RAX, RAX, RCX, 0);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, bus);
                x.MovReg32Imm32(R8, 1);
                Here(x, ret);
                x.Ret();
            }

            // ================= AbortBusError(ECX channel) =================
            sAbort.Place(x);
            {
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg32Reg32(RBX, RCX);
                x.MovReg64Imm64(RAX, CancelEntry);
                x.CallReg(RAX);
                x.MovReg64Imm64(RDX, hwRegs);
                // CHCR.STR cleared: the channel's block (0x8000 + channel's base).
                x.Cmp32Imm(RBX, 3);
                int ch4 = x.JnzRel32Placeholder();
                x.Mov32(RAX, RDX, D3 + CHCR); x.And32Imm(RAX, ~0x100); x.MovMem32(RDX, D3 + CHCR, RAX);
                int chDone = x.JmpRel32Placeholder();
                Here(x, ch4);
                x.Mov32(RAX, RDX, D4 + CHCR); x.And32Imm(RAX, ~0x100); x.MovMem32(RDX, D4 + CHCR, RAX);
                Here(x, chDone);
                x.MovReg32Imm32(RAX, 1);
                x.MovReg32Reg32(RCX, RBX);
                x.Shl32Cl(RAX);
                x.Or32Imm(RAX, 0x8000);
                x.Or32MemReg(RDX, DStat, RAX);
                x.MovReg64Imm64(RAX, CheckInterruptEntry);
                x.CallReg(RAX);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= UpdateStadrIfFromIpuStall =================
            // fromIPU as the stall source: D_STADR follows its MADR, and the stalled drain
            // channel is resumed (NotifyStallSourceProgress).
            sStadr.Place(x);
            {
                var ret = new List<int>();
                x.CmpMem32Imm8(R15, SStallControl, 3); ret.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R14, D3 + MADR);
                x.MovMem32(R14, 0xE060, RAX);
                x.SubRspImm32(40);
                sNotify.Call(x);
                x.AddRspImm32(40);
                Here(x, ret);
                x.Ret();
            }

            // ================= NotifyStallSourceProgress =================
            // The stall drain channel (VIF1, GIF, SIF1) resumed when it holds an active,
            // started request whose completion is not already scheduled.
            sNotify.Place(x);
            {
                var ret = new List<int>();
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg64Imm64(RBX, (long)Dmac.S);
                x.Mov32(RAX, RBX, SStallDrain);
                (int std, int ch, int chcr)[] drains = { (1, 1, 0x9000), (2, 2, 0xA000), (3, 6, 0xC400) };
                var resume = new List<int>();
                foreach (var (std, ch, chcr) in drains)
                {
                    x.Cmp32Imm(RAX, std);
                    int other = x.JnzRel32Placeholder();
                    x.Mov32(RCX, RBX, SActiveMask);
                    x.Test32Imm(RCX, 1 << ch); ret.Add(x.JzRel32Placeholder());
                    x.CmpMem32Imm8(RBX, SBlocks + ch * RSize + RCompletionScheduled, 0); ret.Add(x.JnzRel32Placeholder());
                    x.MovReg64Imm64(RCX, hwRegs);
                    x.Mov32(RCX, RCX, chcr + CHCR);
                    x.Test32Imm(RCX, 0x100); ret.Add(x.JzRel32Placeholder());
                    x.MovReg32Imm32(RCX, ch);
                    resume.Add(x.JmpRel32Placeholder());
                    Here(x, other);
                }
                ret.Add(x.JmpRel32Placeholder());
                Here(x, resume);
                x.MovReg64Imm64(RAX, ResumeEntry);
                x.CallReg(RAX);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            foreach (Sub sub in new[] { sPump, sFeed, sDrain, sEvents, sResolve, sRead32, sAbort, sStadr, sNotify })
                sub.Patch(x);
            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            long b = (long)code;
            JITx86ExecutableMemory.NameRegionLabels(code, "EE DMA IPU",
                new[] { "fromIPU", "toIPU", "pump" }, new[] { eHandler[0], eHandler[1], ePump });
            KickIpuFromEntry = b + eKickFrom;
            KickIpuToEntry = b + eKickTo;
            PumpIpuEntry = b + ePump;
            ScheduleIpuFromEntry = b + eSched[0];
            ScheduleIpuToEntry = b + eSched[1];
            IpuFromEventEntry = b + eFromEvent;
            IpuToEventEntry = b + eToEvent;
            // The handlers' re-poll calls, now that the entries exist.
            foreach (var (site, channel) in pendingSchedPatches)
                *(long*)(b + site) = channel == 3 ? ScheduleIpuFromEntry : ScheduleIpuToEntry;
            pendingSchedPatches.Clear();
            HandlerTable[3] = b + eHandler[0];
            HandlerTable[4] = b + eHandler[1];
            EventQueueNative.RegisterKind(IpuFromEventKind, IpuFromEventEntry);
            EventQueueNative.RegisterKind(IpuToEventKind, IpuToEventEntry);
        }

        private static readonly List<(int Site, int Channel)> pendingSchedPatches = new();

        // The active request's copy of MADR/QWC/TADR/CHCR (RBX the request, R14 the registers).
        private static void EmitIpuRequestSync(X64Emitter x, int dBase)
        {
            x.Mov32(RAX, R14, dBase + MADR); x.MovMem32(RBX, RMadr, RAX);
            x.Mov32(RAX, R14, dBase + QWC); x.MovMem32(RBX, RQwc, RAX);
            x.Mov32(RAX, R14, dBase + TADR); x.MovMem32(RBX, RTadr, RAX);
            x.Mov32(RAX, R14, dBase + CHCR); x.MovMem32(RBX, RChcr, RAX);
        }

        // RememberSourceChainEnd(4, CHCR, TADR) (R15 the state, R14 the registers).
        private static void EmitRememberIpu4(X64Emitter x, int dBase)
        {
            x.MovMem8Imm8(R15, STerminalResumeRetired + 4, 1);
            x.Mov32(RAX, R14, dBase + CHCR);
            x.MovMem32(R15, STerminalResumeChcrIpu + 4 * 4, RAX);
            x.Mov32(RAX, R14, dBase + TADR);
            x.MovMem32(R15, STerminalResumeTadrIpu + 4 * 4, RAX);
        }
        private static readonly int STerminalResumeChcrIpu = S(nameof(Dmac.DmacState.TerminalResumeChcr));
        private static readonly int STerminalResumeTadrIpu = S(nameof(Dmac.DmacState.TerminalResumeTadr));

        // SourceChainTagEndsDma(ECX tag low, EDX CHCR) -> EAX: REFE/END, or the tag's IRQ with TIE.
        private static void EmitTagEndsDma(X64Emitter x)
        {
            x.MovReg32Reg32(RAX, RCX);
            x.Shr32Imm(RAX, 28);
            x.And32Imm(RAX, 7);
            x.Test32RegReg(RAX, RAX);
            int terminal = x.JzRel32Placeholder();
            x.Cmp32Imm(RAX, 7);
            int terminal2 = x.JeRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            x.Test32Imm(RCX, unchecked((int)0x80000000u));
            int no = x.JzRel32Placeholder();
            x.Test32Imm(RDX, 0x80);
            int no2 = x.JzRel32Placeholder();
            Here(x, terminal, terminal2);
            x.MovReg32Imm32(RAX, 1);
            Here(x, no, no2);
        }
    }

    // The IPU backend's event bits, as the DMAC reads them.
    internal static class IPUx86Constants
    {
        internal const uint EventIrq = 1u << 0, EventDmaTo = 1u << 1, EventDmaFrom = 1u << 2;
    }
}
