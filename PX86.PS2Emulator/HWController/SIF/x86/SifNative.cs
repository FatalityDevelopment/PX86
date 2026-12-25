using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.HWController.X86;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // A SIF channel's state (SIF0 IOP -> EE, SIF1 EE -> IOP): the 128-word FIFO between the
    // two DMACs and each side's handshake. PacketStart / PacketWords / LastTagIrq are
    // SIF0's EE packet (eePacketStart / eePacketWords) and SIF1's IOP packet
    // (lastIopPacketStart / lastIopPacketWords / lastIopTagIrq), for the RPC observer.
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct SifChannelNative
    {
        public fixed uint Fifo[Sif.FIFO_SIZE];
        public fixed uint Junk[4];
        public int Head, Tail, Count;
        public int EeBusy, EeEnd, EeStalled, EeCycles;
        public int IopBusy, IopEnd, IopCycles;
        public uint IopCounter, IopWriteJunk;
        public uint PacketStart, PacketWords;
        public int LastTagIrq, Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SifNativeState
    {
        public SifChannelNative S0;
        public SifChannelNative S1;
        public int Sif2EeBusy;
        public uint Sif2PendingQwc;
        public int RpcLogger;                       // SifRpc.EnableSifRpcLogger
        public int Pad;
    }

    // ============================================================================
    //  SIF, as native code: SIF0's and SIF1's handshakes (RunHandshake and everything it
    //  reaches -- the IOP and EE tags, the FIFO copies with the EE and IOP code over what
    //  they write invalidated, SIF0's junk words, SIF1's stall control and source chain,
    //  the EE / IOP completions), SIF2's latch, and the DMA channels' device sides: EE 5,
    //  6, 7 (EE DMAC HandlerTable) and IOP 9, 10 (IOP DMAC HandlerTable).
    //
    //  Entries (Win64): Sif0/Sif1 StartEe(madr, qwc, chcr), ResumeEe(), StartIop(madr,
    //  bcr, chcr), ResumeIop(); int SifIopResume(ch) for the IOP DMAC's re-arm test.
    //
    //  Registers inside: R12 the channel's state, R13 the IOP register window, R14 the
    //  EE register window (callee-saved, kept by every routine).
    // ============================================================================
    internal static unsafe class SifNative
    {
        internal static readonly SifNativeState* State = (SifNativeState*)NativeMemory.AllocZeroed((nuint)sizeof(SifNativeState));

        internal static delegate* unmanaged<uint, uint, uint, void> Sif0StartEe, Sif0StartIop, Sif1StartEe, Sif1StartIop;
        internal static delegate* unmanaged<void> Sif0ResumeEe, Sif0ResumeIop, Sif1ResumeEe, Sif1ResumeIop;
        private static bool built;

        private static int CO(string f) => (int)Marshal.OffsetOf<SifChannelNative>(f);
        private static readonly int OFifo = CO(nameof(SifChannelNative.Fifo)), OJunk = CO(nameof(SifChannelNative.Junk)),
            OHead = CO(nameof(SifChannelNative.Head)), OTail = CO(nameof(SifChannelNative.Tail)), OCount = CO(nameof(SifChannelNative.Count)),
            OEeBusy = CO(nameof(SifChannelNative.EeBusy)), OEeEnd = CO(nameof(SifChannelNative.EeEnd)),
            OEeStalled = CO(nameof(SifChannelNative.EeStalled)), OEeCycles = CO(nameof(SifChannelNative.EeCycles)),
            OIopBusy = CO(nameof(SifChannelNative.IopBusy)), OIopEnd = CO(nameof(SifChannelNative.IopEnd)),
            OIopCycles = CO(nameof(SifChannelNative.IopCycles)), OIopCounter = CO(nameof(SifChannelNative.IopCounter)),
            OJunkWords = CO(nameof(SifChannelNative.IopWriteJunk)), OPacketStart = CO(nameof(SifChannelNative.PacketStart)),
            OPacketWords = CO(nameof(SifChannelNative.PacketWords)), OLastIrq = CO(nameof(SifChannelNative.LastTagIrq));
        private const int Fifo = Sif.FIFO_SIZE;
        private const uint STR = Dmac.CHCR_START;                // the EE DMAC's CHCR.STR (bit 8)
        // EE registers.
        private const int F240 = 0xF240, DCTRL = 0xE000, DSTAT = 0xE010, DSTADR = 0xE060;
        private const int S0Chcr = 0xC000, S0Madr = 0xC010, S0Qwc = 0xC020;
        private const int S1Chcr = 0xC400, S1Madr = 0xC410, S1Qwc = 0xC420, S1Tadr = 0xC430, S1Asr0 = 0xC440, S1Asr1 = 0xC450;
        // IOP registers.
        private const int D9Madr = 0x520, D9Tadr = 0x52C, D10Madr = 0x530;

        private sealed class Sub
        {
            public readonly List<int> Sites = new();
            public int Entry = -1;
            public void Call(X64Emitter x) => Sites.Add(x.CallRel32Placeholder());
            public void Jump(X64Emitter x) => Sites.Add(x.JmpRel32Placeholder());
            public void Place(X64Emitter x) => Entry = x.Position;
            public void Patch(X64Emitter x) { foreach (int s in Sites) x.PatchRel32(s, Entry); }
        }
        private static void Here(X64Emitter x, List<int> j) { foreach (int p in j) x.PatchRel32(p, x.Position); j.Clear(); }
        private static void Here(X64Emitter x, params int[] j) { foreach (int p in j) x.PatchRel32(p, x.Position); }

        // ---- the RPC observer's tee, only while it is switched on ----
        [UnmanagedCallersOnly]
        private static void RpcTee(int kind, uint addr, uint bytes)
        {
            SifRpc rpc = Sif.instance?.Rpc;
            if (rpc == null) return;
            switch (kind)
            {
                case 0: rpc.QueueIopToEePacket(addr, bytes); break;
                case 1: rpc.QueueIopToEeData(addr, bytes); break;
                case 2: rpc.QueueEeToIopPacket(addr, bytes); break;
                default: rpc.QueueEeToIopData(addr, bytes); break;
            }
        }

        internal static void Build()
        {
            if (built)
                return;
            built = true;
            var x = new X64Emitter();
            long eeRegs = SprKickX86.HwRegsAddress;
            long iopRegs = (long)Memory.X86.HwRegisterFile.Iop;
            long s0 = (long)&State->S0, s1 = (long)&State->S1;
            long copy = NativeHelpers.CopyRoutine, copyToEe = NativeHelpers.CopyToEeRoutine;
            long codeCacheCell = (long)(SprKickX86.Ctx + 96 / 8);
            long eeRam = (long)NativeHelpers.EeRamPtr, eeSpr = (long)NativeHelpers.EeScratchpadPtr, iopRam = (long)NativeHelpers.IopRamPtr;
            int dsS(string f) => (int)Marshal.OffsetOf<Dmac.DmacState>(f);
            int sActive = dsS(nameof(Dmac.DmacState.ActiveMask)), sBlocks = dsS(nameof(Dmac.DmacState.Blocks)),
                sStallDrain = dsS(nameof(Dmac.DmacState.StallDrain));
            int eeReqSize = sizeof(Dmac.DmaRequestNative);
            int rqArmed = (int)Marshal.OffsetOf<Dmac.DmaRequestNative>(nameof(Dmac.DmaRequestNative.DeviceArmed));
            int rqCompl = (int)Marshal.OffsetOf<Dmac.DmaRequestNative>(nameof(Dmac.DmaRequestNative.CompletionScheduled));
            int nEnable = (int)Marshal.OffsetOf<Dmac.DmacRuntimeState>(nameof(Dmac.DmacRuntimeState.Enable));
            int iopRqArmed = 0x28, iopActive = (int)Marshal.OffsetOf<Dmac_IOP.IopDmacState>(nameof(Dmac_IOP.IopDmacState.Active));
            var entries = new Dictionary<string, int>();

            // Internal frames: rbx, rsi, rdi, rbp + 72 -- aligned; the 5th / 6th call arguments at
            // [rsp+0x20] / [rsp+0x28], locals at [rsp+0x30], [rsp+0x38], [rsp+0x40].
            void Open() { x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(RBP); x.SubRspImm32(72); }
            void Close() { x.AddRspImm32(72); x.Pop(RBP); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX); x.Ret(); }
            void Call(long target) { x.MovReg64Imm64(RAX, target); x.CallReg(RAX); }

            // ---- FIFO helpers (R12 the channel): push a register / pop into one ----
            void PushReg(X64Reg v)
            {
                x.Mov32(R10, R12, OTail);
                x.Lea64(R11, R12, OFifo);
                x.MovMem32BaseIndexScale4(R11, R10, v);
                x.Add32Imm(R10, 1);
                x.And32Imm(R10, Fifo - 1);
                x.MovMem32(R12, OTail, R10);
                x.Mov32(R10, R12, OCount);
                x.Add32Imm(R10, 1);
                x.MovMem32(R12, OCount, R10);
            }
            void PopReg(X64Reg dst)
            {
                x.Mov32(R10, R12, OHead);
                x.Lea64(R11, R12, OFifo);
                x.Mov32BaseIndexScale4(dst, R11, R10);
                x.Add32Imm(R10, 1);
                x.And32Imm(R10, Fifo - 1);
                x.MovMem32(R12, OHead, R10);
                x.Mov32(R10, R12, OCount);
                x.Add32Imm(R10, -1);
                x.MovMem32(R12, OCount, R10);
            }
            // dst = FIFO_SIZE - count
            void Free(X64Reg dst)
            {
                x.MovReg32Imm32(dst, Fifo);
                x.Sub32(dst, R12, OCount);
            }

            var iAbort = new Sub(); var iResolve = new Sub(); var iNotify = new Sub(); var iFireStall = new Sub();

            // ================= AbortBusError(ECX ch): the EE DMAC's =================
            iAbort.Place(x);
            {
                Open();
                x.MovReg32Reg32(RBX, RCX);
                Call(DmacNative.CancelEntry);
                x.MovReg32Imm32(RAX, S1Chcr);
                x.Cmp32Imm(RBX, 6);
                int six = x.JeRel32Placeholder();
                x.MovReg32Imm32(RAX, S0Chcr);
                Here(x, six);
                x.Add64RegReg(RAX, R14);
                x.Mov32(RDX, RAX, 0);
                x.And32Imm(RDX, unchecked((int)~STR));
                x.MovMem32(RAX, 0, RDX);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Or32Imm(RAX, 0x8000);
                x.Or32(RAX, R14, DSTAT);
                x.MovMem32(R14, DSTAT, RAX);
                Call(DmacNative.CheckInterruptEntry);
                Close();
            }

            // ================= Resolve(ECX ch, EDX address) -> EAX ok; R8 base (0: none), R9 offset, R10 available =================
            iResolve.Place(x);
            {
                var spr = new List<int>();
                x.MovReg32Reg32(R9, RDX);
                x.And32Imm(R9, 0x1FFFFFFC);
                x.Test32Imm(RDX, unchecked((int)0x80000000u)); spr.Add(x.JnzRel32Placeholder());
                x.Cmp32Imm(R9, 0x10000000); int notSprWindow = x.JbRel32Placeholder();
                x.Cmp32Imm(R9, 0x10004000); spr.Add(x.JbRel32Placeholder());
                Here(x, notSprWindow);
                x.Cmp32Imm(R9, 0x02000000);
                int notMain = x.JaeRel32Placeholder();
                x.MovReg64Imm64(R8, eeRam);
                x.MovReg32Imm32(R10, 0x02000000);
                x.Sub32RegReg(R10, R9);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                Here(x, notMain);
                x.Cmp32Imm(R9, 0x10000000);
                int bus = x.JaeRel32Placeholder();
                x.Xor32RegReg(R8, R8);                                    // unpopulated: zero reads, writes discarded
                x.MovReg32Imm32(R10, 0x10000000);
                x.Sub32RegReg(R10, R9);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                Here(x, spr);
                x.MovReg64Imm64(R8, eeSpr);
                x.MovReg32Reg32(R9, RDX);
                x.And32Imm(R9, 0x3FFC);
                x.MovReg32Imm32(R10, 0x4000);
                x.Sub32RegReg(R10, R9);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                Here(x, bus);
                x.SubRspImm32(40);
                iAbort.Call(x);
                x.AddRspImm32(40);
                x.Xor32RegReg(R10, R10);
                x.Xor32RegReg(RAX, RAX);
                x.Ret();
            }

            // ================= NotifyStallSourceProgress: the stall drain channel resumes =================
            iNotify.Place(x);
            {
                Open();
                var ret = new List<int>();
                x.MovReg64Imm64(RSI, (long)Dmac.S);
                x.Mov32(RAX, RSI, sStallDrain);
                x.MovReg32Imm32(RBX, 1); x.MovReg32Imm32(RDI, 0x9000);
                x.Cmp32Imm(RAX, 1); int have = x.JeRel32Placeholder();
                x.MovReg32Imm32(RBX, 2); x.MovReg32Imm32(RDI, 0xA000);
                x.Cmp32Imm(RAX, 2); int have2 = x.JeRel32Placeholder();
                x.MovReg32Imm32(RBX, 6); x.MovReg32Imm32(RDI, 0xC400);
                x.Cmp32Imm(RAX, 3); ret.Add(x.JnzRel32Placeholder());
                Here(x, have, have2);
                x.Mov32(RAX, RSI, sActive);
                x.MovReg32Reg32(RCX, RBX);
                x.Shr32Cl(RAX);
                x.Test32Imm(RAX, 1); ret.Add(x.JzRel32Placeholder());
                x.Imul64RegRegImm32(RAX, RBX, eeReqSize);
                x.Add64RegReg(RAX, RSI);
                x.CmpMem32Imm8(RAX, sBlocks + rqCompl, 0); ret.Add(x.JnzRel32Placeholder());
                x.Add64RegReg(RDI, R14);
                x.Mov32(RAX, RDI, 0);
                x.Test32Imm(RAX, unchecked((int)STR)); ret.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(RCX, RBX);
                Call(DmacNative.ResumeEntry);
                Here(x, ret);
                Close();
            }

            // ================= FireStallInterrupt =================
            iFireStall.Place(x);
            {
                x.Mov32(RAX, R14, DSTAT);
                x.Or32Imm(RAX, 1 << 13);
                x.MovMem32(R14, DSTAT, RAX);
                x.SubRspImm32(40);
                Call(DmacNative.CheckInterruptEntry);
                x.AddRspImm32(40);
                x.Ret();
            }

            // Device transfers enabled (Dmac.DeviceTransfersEnabled): D_ENABLE's suspend clear and D_CTRL.DMAE.
            void TransfersEnabled(List<int> disabled)
            {
                x.MovReg64Imm64(RAX, (long)Dmac.Native);
                x.Mov32(RAX, RAX, nEnable);
                x.Test32Imm(RAX, 0x10000); disabled.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R14, DCTRL);
                x.Test32Imm(RAX, 1); disabled.Add(x.JzRel32Placeholder());
            }

            // The RPC observer: kind, address, bytes -> the managed tee, only while switched on.
            void Tee(int kindBase, X64Reg cmdReg, X64Reg addrReg, X64Reg bytesReg)
            {
                x.MovReg64Imm64(RAX, (long)&State->RpcLogger);
                x.CmpMem32Imm8(RAX, 0, 0);
                int off = x.JeRel32Placeholder();
                // a command packet: 0x80000000-0x80000003, 0x80000008-0x8000000A, 0x8000000C
                x.MovReg32Reg32(RAX, cmdReg);
                x.Add32Imm(RAX, unchecked((int)0x80000000u));             // cmd - 0x80000000
                x.MovReg32Imm32(R11, kindBase + 1);                         // data
                x.Cmp32Imm(RAX, 0xC); int data = x.JaRel32Placeholder();
                x.MovReg32Reg32(RCX, RAX);
                x.MovReg32Imm32(RAX, 0x170F);                               // bits 0-3, 8-10, 12
                x.Shr32Cl(RAX);
                x.Test32Imm(RAX, 1);
                int notCmd = x.JzRel32Placeholder();
                x.MovReg32Imm32(R11, kindBase);
                Here(x, data, notCmd);
                x.MovReg32Reg32(RCX, R11);
                x.MovReg32Reg32(RDX, addrReg);
                x.MovReg32Reg32(R8, bytesReg);
                Call((long)(delegate* unmanaged<int, uint, uint, void>)&RpcTee);
                Here(x, off);
            }

            // ================================ SIF0 ================================
            var r0 = new Sub(); var r0Iop = new Sub(); var r0Ee = new Sub();
            // ---- WriteJunk(EBX words) ----
            var r0Junk = new Sub();
            r0Junk.Place(x);
            {
                x.Push(RSI); x.Push(RDI); x.Push(RBP);
                // transferred = 4 - words; prevQwPos = (tail - (4 + transferred)) & 127
                x.Mov32(RAX, R12, OTail);
                x.MovReg32Imm32(RCX, 8);
                x.Sub32RegReg(RCX, RBX);
                x.Sub32RegReg(RAX, RCX);
                x.And32Imm(RAX, Fifo - 1);
                x.Lea64(R11, R12, OFifo);
                for (int i = 0; i < 4; i++)
                {
                    x.Lea32(RCX, RAX, i);
                    x.And32Imm(RCX, Fifo - 1);
                    x.Mov32BaseIndexScale4(RDX, R11, RCX);
                    x.MovMem32(R12, OJunk + 4 * i, RDX);
                }
                // first = min(128 - tail, words): junk[4 - first + i]; then junk[first + i] for the rest
                x.MovReg32Imm32(RSI, Fifo);
                x.Sub32(RSI, R12, OTail);
                x.Cmp32RegReg(RSI, RBX);
                x.Cmova32RegReg(RSI, RBX);                                  // first
                x.Xor32RegReg(RDI, RDI);
                int l1 = x.Position;
                x.Cmp32RegReg(RDI, RSI);
                int d1 = x.JgeRel32Placeholder();
                x.MovReg32Imm32(RAX, 4);
                x.Sub32RegReg(RAX, RSI);
                x.Add32RegReg(RAX, RDI);
                x.Lea64(R11, R12, OJunk);
                x.Mov32BaseIndexScale4(RDX, R11, RAX);
                PushReg(RDX);
                x.Add32Imm(RDI, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), l1);
                Here(x, d1);
                x.Xor32RegReg(RDI, RDI);
                x.MovReg32Reg32(RBP, RBX);
                x.Sub32RegReg(RBP, RSI);                                    // second
                int l2 = x.Position;
                x.Cmp32RegReg(RDI, RBP);
                int d2 = x.JgeRel32Placeholder();
                x.Lea32(RAX, RSI, 0);
                x.Add32RegReg(RAX, RDI);
                x.Lea64(R11, R12, OJunk);
                x.Mov32BaseIndexScale4(RDX, R11, RAX);
                PushReg(RDX);
                x.Add32Imm(RDI, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), l2);
                Here(x, d2);
                x.Pop(RBP); x.Pop(RDI); x.Pop(RSI);
                x.Ret();
            }

            // ---- the handshake ----
            r0.Place(x);
            {
                Open();
                x.MovMem32Imm32(R12, OEeCycles, 0);
                x.MovMem32Imm32(R12, OIopCycles, 0);
                int loop = x.Position;
                x.Xor32RegReg(RBP, RBP);                                    // busy
                // junk words owed once the IOP packet has gone in
                x.CmpMem32Imm8(R12, OIopCounter, 0);
                int noJunk = x.JnzRel32Placeholder();
                x.Mov32(RBX, R12, OJunkWords);
                x.Test32RegReg(RBX, RBX);
                int noJunk2 = x.JzRel32Placeholder();
                Free(RAX);
                x.Cmp32RegReg(RAX, RBX);
                int noJunk3 = x.JlRel32Placeholder();
                r0Junk.Call(x);
                x.MovMem32Imm32(R12, OJunkWords, 0);
                Here(x, noJunk, noJunk2, noJunk3);
                // the IOP side
                x.CmpMem32Imm8(R12, OIopBusy, 0);
                int noIop = x.JeRel32Placeholder();
                Free(RAX);
                x.Test32RegReg(RAX, RAX);
                int iopGo = x.JgRel32Placeholder();
                x.CmpMem32Imm8(R12, OIopEnd, 0);
                int noIop2 = x.JeRel32Placeholder();
                x.CmpMem32Imm8(R12, OIopCounter, 0);
                int noIop3 = x.JnzRel32Placeholder();
                Here(x, iopGo);
                x.Add32Imm(RBP, 1);
                r0Iop.Call(x);
                Here(x, noIop, noIop2, noIop3);
                // the EE side
                var noEe = new List<int>();
                x.CmpMem32Imm8(R12, OEeBusy, 0); noEe.Add(x.JeRel32Placeholder());
                TransfersEnabled(noEe);
                x.CmpMem32Imm8(R12, OCount, 4);
                int eeGo = x.JgeRel32Placeholder();
                x.CmpMem32Imm8(R14, S0Qwc, 0); noEe.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R14, S0Chcr);
                x.Test32Imm(RAX, 0xC);
                int eeGo2 = x.JzRel32Placeholder();                          // NORMAL
                x.CmpMem32Imm8(R12, OEeEnd, 0); noEe.Add(x.JeRel32Placeholder());
                Here(x, eeGo, eeGo2);
                x.Add32Imm(RBP, 1);
                r0Ee.Call(x);
                Here(x, noEe);
                x.Test32RegReg(RBP, RBP);
                x.PatchRel32(x.JnzRel32Placeholder(), loop);
                x.Mov32(RAX, R14, F240);
                x.And32Imm(RAX, ~(0x2000 | 0x20));
                x.MovMem32(R14, F240, RAX);
                Close();
            }

            // ---- HandleIopTransfer ----
            r0Iop.Place(x);
            {
                Open();
                var ret = new List<int>();
                x.CmpMem32Imm8(R12, OIopCounter, 0);
                int moving = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R12, OIopEnd, 0);
                int tag = x.JeRel32Placeholder();
                // EndIop
                x.MovMem32Imm32(R12, OIopEnd, 0);
                x.MovMem32Imm32(R12, OIopBusy, 0);
                x.CmpMem32Imm8(R12, OIopCycles, 0);
                int cyc = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OIopCycles, 1);
                Here(x, cyc);
                x.MovReg32Imm32(RCX, 9);
                x.MovReg32Imm32(RDX, Dmac_IOP.SIF0_COMPLETION_DELAY_TICKS);
                Call(IopDmacNative.ScheduleCompleteEntry);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, tag);
                // ProcessIopTag
                x.Mov32(RSI, R13, D9Tadr);
                x.MovReg64Imm64(RDI, iopRam);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 16); x.MovReg32Reg32(RCX, RSI); x.And32Imm(RCX, 0x001FFFF0); x.Add64RegReg(RCX, RDI); }, write: false);
                void IopWord(X64Reg dst, int disp)
                {
                    x.Lea32(RAX, RSI, disp);
                    x.And32Imm(RAX, 0x001FFFFC);
                    x.Mov32BaseIndex(dst, RDI, RAX);
                }
                IopWord(RBX, 0);                                            // data
                IopWord(RBP, 4);                                            // words
                for (int i = 0; i < 4; i++) { IopWord(RDX, 8 + 4 * i); PushReg(RDX); }
                x.Lea32(RAX, RSI, 16);
                x.MovMem32(R13, D9Tadr, RAX);
                x.MovReg32Reg32(RAX, RBX);
                x.And32Imm(RAX, 0x00FFFFFF);
                x.MovMem32(R13, D9Madr, RAX);
                x.MovReg32Reg32(RAX, RBP);
                x.And32Imm(RAX, 0x000FFFFF);
                x.MovMem32(R12, OIopCounter, RAX);
                x.And32Imm(RAX, 3);
                int even = x.JzRel32Placeholder();
                x.MovReg32Imm32(RCX, 4);
                x.Sub32RegReg(RCX, RAX);
                x.MovReg32Reg32(RAX, RCX);
                Here(x, even);
                x.MovMem32(R12, OJunkWords, RAX);
                x.Test32Imm(RBX, unchecked((int)0xC0000000u));
                ret.Add(x.JzRel32Placeholder());
                x.MovMem32Imm32(R12, OIopEnd, 1);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, moving);
                // WriteIopToFifo: min(counter, free) words from IOP RAM at MADR
                Free(RBX);
                x.Mov32(RAX, R12, OIopCounter);
                x.Cmp32RegReg(RBX, RAX);
                x.Cmova32RegReg(RBX, RAX);
                x.Test32RegReg(RBX, RBX);
                ret.Add(x.JleRel32Placeholder());
                x.Mov32(RBP, R13, D9Madr);                                  // madr (kept unmasked)
                x.MovReg32Reg32(RSI, RBP);
                x.And32Imm(RSI, 0x001FFFFF);                                // source byte
                x.MovReg32Reg32(RDI, RBX);                                  // remaining words
                int copyLoop = x.Position;
                x.Test32RegReg(RDI, RDI);
                int copied = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, Fifo);
                x.Sub32(RAX, R12, OTail);
                x.Cmp32RegReg(RAX, RDI);
                x.Cmova32RegReg(RAX, RDI);                                  // fifo words
                x.MovReg32Imm32(RCX, 0x00200000);
                x.Sub32RegReg(RCX, RSI);
                x.Shr32Imm(RCX, 2);
                x.Cmp32RegReg(RCX, RAX);
                x.Cmova32RegReg(RCX, RAX);                                  // ram words
                x.Test32RegReg(RCX, RCX);
                x.Cmove32RegReg(RCX, RAX);                                  // chunk
                x.MovMem32(X64Reg.RSP, 0x30, RCX);
                x.Shl32Imm(RCX, 2);
                x.MovMem64(X64Reg.RSP, 0x20, RCX);                          // bytes
                x.MovReg64Imm64(RCX, iopRam);
                x.MovReg32Reg32(RDX, RSI);
                x.Lea64(R8, R12, OFifo);
                x.Mov32(R9, R12, OTail);
                x.Shl32Imm(R9, 2);
                Call(copy);
                x.Mov32(RAX, X64Reg.RSP, 0x30);
                x.Mov32(RCX, R12, OTail);
                x.Add32RegReg(RCX, RAX);
                x.And32Imm(RCX, Fifo - 1);
                x.MovMem32(R12, OTail, RCX);
                x.Add32(RAX, R12, OCount);
                x.MovMem32(R12, OCount, RAX);
                x.Mov32(RAX, X64Reg.RSP, 0x30);
                x.Sub32RegReg(RDI, RAX);
                x.Shl32Imm(RAX, 2);
                x.Add32RegReg(RSI, RAX);
                x.And32Imm(RSI, 0x001FFFFF);
                x.PatchRel32(x.JmpRel32Placeholder(), copyLoop);
                Here(x, copied);
                x.MovReg32Reg32(RAX, RBX);
                x.Shl32Imm(RAX, 2);
                x.Add32RegReg(RAX, RBP);
                x.MovMem32(R13, D9Madr, RAX);
                x.Mov32(RAX, R12, OIopCycles);
                x.Add32RegReg(RAX, RBX);
                x.MovMem32(R12, OIopCycles, RAX);
                x.Mov32(RAX, R12, OIopCounter);
                x.Sub32RegReg(RAX, RBX);
                x.MovMem32(R12, OIopCounter, RAX);
                Here(x, ret);
                Close();
            }

            // ---- HandleEeTransfer ----
            r0Ee.Place(x);
            {
                Open();
                var ret = new List<int>();
                x.Mov32(RAX, R14, S0Chcr);
                x.Test32Imm(RAX, unchecked((int)STR));
                int started = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeEnd, 0);
                x.MovMem32Imm32(R12, OEeBusy, 0);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, started);
                x.CmpMem32Imm8(R14, S0Qwc, 0);
                int payload = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0xC);
                int end = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R12, OEeEnd, 0);
                int tag = x.JeRel32Placeholder();
                Here(x, end);
                // EndEe
                x.MovMem32Imm32(R12, OEeEnd, 0);
                x.MovMem32Imm32(R12, OEeBusy, 0);
                x.CmpMem32Imm8(R12, OEeCycles, 0);
                int cyc = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeCycles, 1);
                Here(x, cyc);
                x.MovReg32Imm32(RCX, 5);
                x.MovReg32Imm32(RDX, Dmac.SIF0_COMPLETION_DELAY_TICKS);
                Call(DmacNative.MarkCompleteEntry);
                int afterTag = x.JmpRel32Placeholder();
                Here(x, tag);
                x.CmpMem32Imm8(R12, OCount, 4);
                int noTag = x.JlRel32Placeholder();
                // ProcessEeTag: the tag from the FIFO
                PopReg(RBX);                                                // tag0
                PopReg(RSI);                                                // tag1
                PopReg(RAX); PopReg(RAX);
                x.Mov32(RAX, R14, S0Chcr);
                x.MovReg32Reg32(RDI, RAX);                                  // chcr
                x.And32Imm(RAX, 0xFFFF);
                x.MovReg32Reg32(RCX, RBX);
                x.And32Imm(RCX, unchecked((int)0xFFFF0000u));
                x.Or32RegReg(RAX, RCX);
                x.MovMem32(R14, S0Chcr, RAX);
                x.MovMem32(R14, S0Madr, RSI);
                x.MovReg32Reg32(RAX, RBX);
                x.And32Imm(RAX, 0xFFFF);
                x.MovMem32(R14, S0Qwc, RAX);
                x.MovMem32(R12, OPacketStart, RSI);
                x.Shl32Imm(RAX, 2);
                x.MovMem32(R12, OPacketWords, RAX);
                // TIE with the tag's IRQ ends the chain
                x.Test32Imm(RDI, 0x80);
                int noTie = x.JzRel32Placeholder();
                x.Test32Imm(RBX, unchecked((int)0x80000000u));
                int noTie2 = x.JzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeEnd, 1);
                Here(x, noTie, noTie2);
                x.MovReg32Reg32(RAX, RBX);
                x.Shr32Imm(RAX, 28);
                x.And32Imm(RAX, 7);
                x.Cmp32Imm(RAX, 7);
                int notEnd = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeEnd, 1);
                int tagDone = x.JmpRel32Placeholder();
                Here(x, notEnd);
                x.Test32RegReg(RAX, RAX);                                   // CNTS: the stall address moves
                int notCnts = x.JnzRel32Placeholder();
                x.Mov32(RAX, R14, DCTRL);
                x.Shr32Imm(RAX, 4);
                x.And32Imm(RAX, 3);
                x.Cmp32Imm(RAX, 1);
                int noStall = x.JnzRel32Placeholder();
                x.MovMem32(R14, DSTADR, RSI);
                iNotify.Call(x);
                Here(x, notCnts, noStall, tagDone, noTag, afterTag);
                // the payload, as far as the FIFO holds it
                x.CmpMem32Imm8(R14, S0Qwc, 0);
                ret.Add(x.JeRel32Placeholder());
                Here(x, payload);
                x.CmpMem32Imm8(R12, OCount, 4);
                ret.Add(x.JlRel32Placeholder());
                // WriteFifoToEe
                x.Mov32(RBP, R14, S0Madr);                                  // madr
                x.Mov32(RBX, R14, S0Qwc);
                x.Mov32(RAX, R12, OCount);
                x.Shr32Imm(RAX, 2);
                x.Cmp32RegReg(RBX, RAX);
                x.Cmova32RegReg(RBX, RAX);                                  // read qwc
                x.Test32RegReg(RBX, RBX);
                ret.Add(x.JleRel32Placeholder());
                x.MovReg32Reg32(RDI, RBX);
                x.Shl32Imm(RDI, 2);                                         // remaining words
                x.MovReg32Reg32(RSI, RBP);                                  // destination
                int pop = x.Position;
                x.Test32RegReg(RDI, RDI);
                int popped = x.JzRel32Placeholder();
                x.MovReg32Imm32(RCX, 5);
                x.MovReg32Reg32(RDX, RSI);
                iResolve.Call(x);
                x.Test32RegReg(RAX, RAX);
                int resolved = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeBusy, 0);
                x.MovMem32Imm32(R12, OEeEnd, 0);
                int popStop = x.JmpRel32Placeholder();
                Here(x, resolved);
                x.MovReg32Imm32(RAX, Fifo);
                x.Sub32(RAX, R12, OHead);
                x.Cmp32RegReg(RAX, RDI);
                x.Cmova32RegReg(RAX, RDI);                                  // fifo words
                x.Shr32Imm(R10, 2);
                x.Cmp32RegReg(RAX, R10);
                x.Cmova32RegReg(RAX, R10);                                  // chunk
                x.MovMem32(X64Reg.RSP, 0x30, RAX);
                x.Test64RegReg(R8, R8);
                int discard = x.JzRel32Placeholder();
                x.Shl32Imm(RAX, 2);
                x.MovMem64(X64Reg.RSP, 0x20, RAX);                          // bytes
                x.Lea64(RCX, R12, OFifo);
                x.Mov32(RDX, R12, OHead);
                x.Shl32Imm(RDX, 2);
                x.MovReg64Imm64(RAX, eeRam);
                x.Cmp64RegReg(R8, RAX);
                int toSpr = x.JnzRel32Placeholder();
                x.MovReg64Imm64(RAX, codeCacheCell);
                x.Mov64(RAX, RAX, 0);
                x.MovMem64(X64Reg.RSP, 0x28, RAX);
                Call(copyToEe);
                int copiedEe = x.JmpRel32Placeholder();
                Here(x, toSpr);
                Call(copy);
                Here(x, copiedEe, discard);
                x.Mov32(RAX, X64Reg.RSP, 0x30);
                x.Mov32(RCX, R12, OHead);
                x.Add32RegReg(RCX, RAX);
                x.And32Imm(RCX, Fifo - 1);
                x.MovMem32(R12, OHead, RCX);
                x.Mov32(RCX, R12, OCount);
                x.Sub32RegReg(RCX, RAX);
                x.MovMem32(R12, OCount, RCX);
                x.Sub32RegReg(RDI, RAX);
                x.Shl32Imm(RAX, 2);
                x.Add32RegReg(RSI, RAX);
                x.PatchRel32(x.JmpRel32Placeholder(), pop);
                Here(x, popStop, popped);
                // read qwc = words popped / 4
                x.MovReg32Reg32(RAX, RBX);
                x.Shl32Imm(RAX, 2);
                x.Sub32RegReg(RAX, RDI);
                x.Shr32Imm(RAX, 2);
                x.MovReg32Reg32(RBX, RAX);
                x.Shl32Imm(RAX, 4);
                x.Add32RegReg(RAX, RBP);
                x.MovMem32(R14, S0Madr, RAX);
                x.Mov32(RAX, R14, S0Qwc);
                x.Sub32RegReg(RAX, RBX);
                x.MovMem32(R14, S0Qwc, RAX);
                x.Mov32(RAX, R12, OEeCycles);
                x.Add32RegReg(RAX, RBX);
                x.MovMem32(R12, OEeCycles, RAX);
                x.Mov32(RAX, R14, S0Chcr);
                x.Test32Imm(RAX, unchecked((int)STR));
                ret.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R14, S0Qwc, 0);
                ret.Add(x.JnzRel32Placeholder());
                // the stall address follows a finished NORMAL / CNTS payload
                x.Mov32(RCX, R14, DCTRL);
                x.Shr32Imm(RCX, 4);
                x.And32Imm(RCX, 3);
                x.Cmp32Imm(RCX, 1);
                int noStadr = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0xC);
                int stadr = x.JzRel32Placeholder();
                x.Test32Imm(RAX, 0x70000000);
                int noStadr2 = x.JnzRel32Placeholder();
                Here(x, stadr);
                x.Mov32(RAX, R14, S0Madr);
                x.MovMem32(R14, DSTADR, RAX);
                iNotify.Call(x);
                Here(x, noStadr, noStadr2);
                // the whole EE packet landed: the observer's tee, the packet bookkeeping cleared
                x.Mov32(RBX, R12, OPacketWords);
                x.Test32RegReg(RBX, RBX);
                ret.Add(x.JzRel32Placeholder());
                x.Mov32(RSI, R12, OPacketStart);
                x.Test32Imm(RSI, unchecked((int)0x80000000u));
                ret.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(RAX, RSI);
                x.And32Imm(RAX, 0x1FFFFFFF);
                x.MovReg32Reg32(RCX, RBX);
                x.Shl64Imm(RCX, 2);
                x.Add64RegReg(RAX, RCX);
                x.Cmp64Imm(RAX, 0x02000000);
                ret.Add(x.JaRel32Placeholder());
                x.Lea32(RAX, RSI, 8);
                x.And32Imm(RAX, 0x01FFFFFC);
                x.MovReg64Imm64(RCX, eeRam);
                x.Mov32BaseIndex(RDI, RCX, RAX);                            // the command word
                x.Shl32Imm(RBX, 2);                                         // bytes
                Tee(0, RDI, RSI, RBX);
                x.MovMem32Imm32(R12, OPacketStart, 0);
                x.MovMem32Imm32(R12, OPacketWords, 0);
                Here(x, ret);
                Close();
            }

            // ================================ SIF1 ================================
            var r1 = new Sub(); var r1Ee = new Sub(); var r1Iop = new Sub(); var r1Stall = new Sub();
            // ---- ShouldStallEeWrite -> EAX ----
            r1Stall.Place(x);
            {
                var no = new List<int>();
                x.MovReg64Imm64(RAX, (long)Dmac.S);
                x.CmpMem32Imm8(RAX, sStallDrain, 3); no.Add(x.JnzRel32Placeholder());   // STD_SIF1
                x.Mov32(RCX, R14, S1Qwc);
                x.Test32RegReg(RCX, RCX); no.Add(x.JzRel32Placeholder());
                Free(RDX);
                x.Shr32Imm(RDX, 2);                                          // free qwords
                x.Test32RegReg(RDX, RDX); no.Add(x.JleRel32Placeholder());
                x.Mov32(RAX, R14, S1Chcr);
                x.Test32Imm(RAX, 0xC);
                int normal = x.JzRel32Placeholder();
                x.Shr32Imm(RAX, 28);
                x.And32Imm(RAX, 7);
                x.Cmp32Imm(RAX, 4); no.Add(x.JnzRel32Placeholder());          // REFS
                Here(x, normal);
                x.Cmp32RegReg(RCX, RDX);
                x.Cmova32RegReg(RCX, RDX);                                   // write qwc
                x.Shl64Imm(RCX, 4);
                x.Mov32(RAX, R14, S1Madr);
                x.Add64RegReg(RAX, RCX);                                     // end (64-bit)
                x.Mov32(RCX, R14, DSTADR);
                x.Cmp64RegReg(RAX, RCX);
                no.Add(x.JbeRel32Placeholder());
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                Here(x, no);
                x.Xor32RegReg(RAX, RAX);
                x.Ret();
            }

            // ---- the handshake ----
            r1.Place(x);
            {
                Open();
                var ret = new List<int>();
                x.CmpMem32Imm8(R12, OEeStalled, 0);
                int notStalled = x.JeRel32Placeholder();
                r1Stall.Call(x);
                x.Test32RegReg(RAX, RAX);
                ret.Add(x.JnzRel32Placeholder());                            // still behind the stall address
                Here(x, notStalled);
                x.MovMem32Imm32(R12, OEeStalled, 0);
                x.MovMem32Imm32(R12, OEeCycles, 0);
                x.MovMem32Imm32(R12, OIopCycles, 0);
                int loop = x.Position;
                x.Xor32RegReg(RBP, RBP);
                // the EE side: CanEeProgress
                var noEe = new List<int>();
                x.CmpMem32Imm8(R12, OEeBusy, 0); noEe.Add(x.JeRel32Placeholder());
                x.CmpMem32Imm8(R12, OEeStalled, 0); noEe.Add(x.JnzRel32Placeholder());
                TransfersEnabled(noEe);
                Free(RCX);
                x.CmpMem32Imm8(R14, S1Qwc, 0);
                int noPayload = x.JeRel32Placeholder();
                x.Test32RegReg(RCX, RCX); noEe.Add(x.JleRel32Placeholder());
                int eeGo = x.JmpRel32Placeholder();
                Here(x, noPayload);
                x.Mov32(RAX, R14, S1Chcr);
                x.Test32Imm(RAX, 0xC);
                int eeGo2 = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R12, OEeEnd, 0);
                int eeGo3 = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0x40);                                      // TTE: two words of room
                int eeGo4 = x.JzRel32Placeholder();
                x.Cmp32Imm(RCX, 2); noEe.Add(x.JlRel32Placeholder());
                Here(x, eeGo, eeGo2, eeGo3, eeGo4);
                x.Add32Imm(RBP, 1);
                r1Ee.Call(x);
                Here(x, noEe);
                // the IOP side
                x.CmpMem32Imm8(R12, OIopBusy, 0);
                int noIop = x.JeRel32Placeholder();
                x.CmpMem32Imm8(R12, OCount, 4);
                int iopGo = x.JgeRel32Placeholder();
                x.CmpMem32Imm8(R12, OIopEnd, 0);
                int noIop2 = x.JeRel32Placeholder();
                x.CmpMem32Imm8(R12, OIopCounter, 0);
                int noIop3 = x.JnzRel32Placeholder();
                Here(x, iopGo);
                x.Add32Imm(RBP, 1);
                r1Iop.Call(x);
                Here(x, noIop, noIop2, noIop3);
                x.Test32RegReg(RBP, RBP);
                x.PatchRel32(x.JnzRel32Placeholder(), loop);
                x.Mov32(RAX, R14, F240);
                x.And32Imm(RAX, ~(0x4000 | 0x40));
                x.MovMem32(R14, F240, RAX);
                Here(x, ret);
                Close();
            }

            // ---- HandleEeTransfer ----
            r1Ee.Place(x);
            {
                Open();
                var ret = new List<int>();
                x.Mov32(RAX, R14, S1Chcr);
                x.Test32Imm(RAX, unchecked((int)STR));
                int started = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeEnd, 0);
                x.MovMem32Imm32(R12, OEeBusy, 0);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, started);
                x.CmpMem32Imm8(R14, S1Qwc, 0);
                int payload = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0xC);
                int end = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R12, OEeEnd, 0);
                int tag = x.JeRel32Placeholder();
                Here(x, end);
                // EndEe
                x.MovMem32Imm32(R12, OEeEnd, 0);
                x.MovMem32Imm32(R12, OEeBusy, 0);
                x.CmpMem32Imm8(R12, OEeCycles, 0);
                int cyc = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeCycles, 1);
                Here(x, cyc);
                x.MovReg32Imm32(RCX, 6);
                x.MovReg32Imm32(RDX, Dmac.SIF1_COMPLETION_DELAY_TICKS);
                Call(DmacNative.MarkCompleteEntry);
                ret.Add(x.JmpRel32Placeholder());

                // ---- ProcessEeTag: the source chain's next tag from EE memory ----
                Here(x, tag);
                x.Mov32(RSI, R14, S1Tadr);                                   // tadr
                x.MovReg32Imm32(RCX, 6);
                x.MovReg32Reg32(RDX, RSI);
                x.And32Imm(RDX, ~0xF);
                iResolve.Call(x);
                x.Test32RegReg(RAX, RAX);
                int tagOk = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeBusy, 0);
                x.MovMem32Imm32(R12, OEeEnd, 0);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, tagOk);
                // tag words (0 from unpopulated memory): tag0 EBX, tag1 EDI; the TTE words on the stack
                x.Xor32RegReg(RBX, RBX);
                x.Xor32RegReg(RDI, RDI);
                x.MovMem64(X64Reg.RSP, 0x30, RBX);
                x.Test64RegReg(R8, R8);
                int noMem = x.JzRel32Placeholder();
                x.Add64RegReg(R8, R9);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 16); x.MovReg64Reg64(RCX, R8); }, write: false);
                x.Mov32(RBX, R8, 0);
                x.Mov32(RDI, R8, 4);
                x.Mov64(RAX, R8, 8);
                x.MovMem64(X64Reg.RSP, 0x30, RAX);
                Here(x, noMem);
                x.Mov32(RAX, R14, S1Chcr);
                x.MovMem32(X64Reg.RSP, 0x38, RAX);                           // chcr before the latch
                x.And32Imm(RAX, 0xFFFF);
                x.MovReg32Reg32(RCX, RBX);
                x.And32Imm(RCX, unchecked((int)0xFFFF0000u));
                x.Or32RegReg(RAX, RCX);
                x.MovMem32(R14, S1Chcr, RAX);
                // next tag, the payload's end
                x.Lea32(RBP, RSI, 16);                                       // nextTag
                x.MovReg32Reg32(RDX, RBX);
                x.And32Imm(RDX, 0xFFFF);                                     // qwc
                x.MovReg32Reg32(RCX, RDX);
                x.Shl32Imm(RCX, 4);
                x.Add32RegReg(RCX, RBP);                                     // nextAfterPayload
                x.MovReg32Reg32(RAX, RBX);
                x.Shr32Imm(RAX, 28);
                x.And32Imm(RAX, 7);                                          // id
                var tagDone = new List<int>();
                void Set(int reg, X64Reg v) => x.MovMem32(R14, reg, v);
                // REFE 0
                x.Test32RegReg(RAX, RAX);
                int notRefe = x.JnzRel32Placeholder();
                Set(S1Madr, RDI); Set(S1Tadr, RBP);
                x.MovMem32Imm32(R12, OEeEnd, 1);
                tagDone.Add(x.JmpRel32Placeholder());
                Here(x, notRefe);
                x.Cmp32Imm(RAX, 1); int notCnt = x.JnzRel32Placeholder();
                Set(S1Madr, RBP); Set(S1Tadr, RBP);
                tagDone.Add(x.JmpRel32Placeholder());
                Here(x, notCnt);
                x.Cmp32Imm(RAX, 2); int notNext = x.JnzRel32Placeholder();
                Set(S1Madr, RBP); Set(S1Tadr, RDI);
                tagDone.Add(x.JmpRel32Placeholder());
                Here(x, notNext);
                x.Cmp32Imm(RAX, 3); int refs = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 4); int notRef = x.JnzRel32Placeholder();
                Here(x, refs);
                Set(S1Madr, RDI); Set(S1Tadr, RBP);
                tagDone.Add(x.JmpRel32Placeholder());
                Here(x, notRef);
                x.Cmp32Imm(RAX, 5); int notCall = x.JnzRel32Placeholder();
                // CALL: ASR0 (ASP 0 -> 1) or ASR1 (-> 2)
                x.Mov32(R8, R14, S1Chcr);
                x.Test32Imm(R8, 0x30);
                int asr1 = x.JnzRel32Placeholder();
                Set(S1Asr0, RCX);
                x.And32Imm(R8, ~0x30); x.Or32Imm(R8, 0x10);
                int pushed = x.JmpRel32Placeholder();
                Here(x, asr1);
                Set(S1Asr1, RCX);
                x.And32Imm(R8, ~0x30); x.Or32Imm(R8, 0x20);
                Here(x, pushed);
                Set(S1Chcr, R8);
                Set(S1Madr, RBP); Set(S1Tadr, RDI);
                tagDone.Add(x.JmpRel32Placeholder());
                Here(x, notCall);
                x.Cmp32Imm(RAX, 6); int notRet = x.JnzRel32Placeholder();
                // RET: the ASR the ASP names, or the payload's end with none
                Set(S1Madr, RBP);
                x.Mov32(R8, R14, S1Chcr);
                x.MovReg32Reg32(R9, R8);
                x.Shr32Imm(R9, 4);
                x.And32Imm(R9, 3);
                x.Test32RegReg(R9, R9);
                int popNone = x.JzRel32Placeholder();
                x.And32Imm(R8, ~0x30);
                x.Cmp32Imm(R9, 1);
                int fromAsr1 = x.JnzRel32Placeholder();
                x.Mov32(RCX, R14, S1Asr0);
                int popped = x.JmpRel32Placeholder();
                Here(x, fromAsr1);
                x.Or32Imm(R8, 0x10);
                x.Mov32(RCX, R14, S1Asr1);
                Here(x, popped);
                Set(S1Chcr, R8);
                Here(x, popNone);
                Set(S1Tadr, RCX);
                tagDone.Add(x.JmpRel32Placeholder());
                Here(x, notRet);
                x.Cmp32Imm(RAX, 7); int other = x.JnzRel32Placeholder();
                Set(S1Madr, RBP);
                x.MovMem32Imm32(R12, OEeEnd, 1);
                tagDone.Add(x.JmpRel32Placeholder());
                Here(x, other);
                Set(S1Madr, RBP); Set(S1Tadr, RBP);
                Here(x, tagDone);
                Set(S1Qwc, RDX);
                // TIE with the tag's IRQ ends the chain; TTE: the tag's upper words into the FIFO
                x.Mov32(RAX, X64Reg.RSP, 0x38);
                x.Test32Imm(RAX, 0x80);
                int noTie = x.JzRel32Placeholder();
                x.Test32Imm(RBX, unchecked((int)0x80000000u));
                int noTie2 = x.JzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeEnd, 1);
                Here(x, noTie, noTie2);
                x.Test32Imm(RAX, 0x40);
                ret.Add(x.JzRel32Placeholder());
                x.Mov32(RDX, X64Reg.RSP, 0x30);
                PushReg(RDX);
                x.Mov32(RDX, X64Reg.RSP, 0x34);
                PushReg(RDX);
                ret.Add(x.JmpRel32Placeholder());

                // ---- the payload: stalled behind the stall address, or into the FIFO ----
                Here(x, payload);
                Free(RAX);
                x.Test32RegReg(RAX, RAX);
                ret.Add(x.JleRel32Placeholder());
                r1Stall.Call(x);
                x.Test32RegReg(RAX, RAX);
                int write = x.JzRel32Placeholder();
                iFireStall.Call(x);
                x.MovMem32Imm32(R12, OEeStalled, 1);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, write);
                // WriteEeToFifo: min(qwc, free / 4) qwords from MADR
                x.Mov32(RBX, R14, S1Qwc);
                Free(RAX);
                x.Shr32Imm(RAX, 2);
                x.Cmp32RegReg(RBX, RAX);
                x.Cmova32RegReg(RBX, RAX);                                   // write qwc
                x.Test32RegReg(RBX, RBX);
                ret.Add(x.JleRel32Placeholder());
                x.Mov32(RBP, R14, S1Madr);
                x.MovReg32Reg32(RSI, RBP);                                   // source
                x.MovReg32Reg32(RDI, RBX);
                x.Shl32Imm(RDI, 2);                                          // remaining words
                int push = x.Position;
                x.Test32RegReg(RDI, RDI);
                int pushedAll = x.JzRel32Placeholder();
                x.MovReg32Imm32(RCX, 6);
                x.MovReg32Reg32(RDX, RSI);
                iResolve.Call(x);
                x.Test32RegReg(RAX, RAX);
                int ok = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OEeBusy, 0);
                x.MovMem32Imm32(R12, OEeEnd, 0);
                int pushStop = x.JmpRel32Placeholder();
                Here(x, ok);
                x.MovReg32Imm32(RAX, Fifo);
                x.Sub32(RAX, R12, OTail);
                x.Cmp32RegReg(RAX, RDI);
                x.Cmova32RegReg(RAX, RDI);
                x.Shr32Imm(R10, 2);
                x.Cmp32RegReg(RAX, R10);
                x.Cmova32RegReg(RAX, R10);                                   // chunk
                x.MovMem32(X64Reg.RSP, 0x30, RAX);
                x.Test64RegReg(R8, R8);
                int fill = x.JnzRel32Placeholder();
                // unpopulated memory: zeros into the FIFO
                x.Mov32(RCX, R12, OTail);
                x.Lea64(R11, R12, OFifo);
                x.MovReg32Reg32(RDX, RAX);
                int z = x.Position;
                x.Test32RegReg(RDX, RDX);
                int zd = x.JzRel32Placeholder();
                x.MovMem32BaseIndexScale4Imm32(R11, RCX, 0);
                x.Add32Imm(RCX, 1);
                x.Add32Imm(RDX, -1);
                x.PatchRel32(x.JmpRel32Placeholder(), z);
                Here(x, zd);
                int filled = x.JmpRel32Placeholder();
                Here(x, fill);
                x.Shl32Imm(RAX, 2);
                x.MovMem64(X64Reg.RSP, 0x20, RAX);
                x.MovReg64Reg64(RCX, R8);
                x.MovReg32Reg32(RDX, R9);
                x.Lea64(R8, R12, OFifo);
                x.Mov32(R9, R12, OTail);
                x.Shl32Imm(R9, 2);
                Call(copy);
                Here(x, filled);
                x.Mov32(RAX, X64Reg.RSP, 0x30);
                x.Mov32(RCX, R12, OTail);
                x.Add32RegReg(RCX, RAX);
                x.And32Imm(RCX, Fifo - 1);
                x.MovMem32(R12, OTail, RCX);
                x.Add32(RAX, R12, OCount);
                x.MovMem32(R12, OCount, RAX);
                x.Mov32(RAX, X64Reg.RSP, 0x30);
                x.Sub32RegReg(RDI, RAX);
                x.Shl32Imm(RAX, 2);
                x.Add32RegReg(RSI, RAX);
                x.PatchRel32(x.JmpRel32Placeholder(), push);
                Here(x, pushStop, pushedAll);
                x.MovReg32Reg32(RAX, RBX);
                x.Shl32Imm(RAX, 2);
                x.Sub32RegReg(RAX, RDI);
                x.Shr32Imm(RAX, 2);                                          // qwords written
                x.MovReg32Reg32(RBX, RAX);
                x.Shl32Imm(RAX, 4);
                x.Add32RegReg(RAX, RBP);                                     // new MADR
                x.MovMem32(R14, S1Madr, RAX);
                x.Mov32(RCX, R14, S1Qwc);
                x.Sub32RegReg(RCX, RBX);
                x.MovMem32(R14, S1Qwc, RCX);
                x.Mov32(RCX, R14, S1Chcr);
                x.Shr32Imm(RCX, 28);
                x.And32Imm(RCX, 7);
                x.Cmp32Imm(RCX, 1);                                          // CNT: TADR follows the payload
                int notCntPayload = x.JnzRel32Placeholder();
                x.MovMem32(R14, S1Tadr, RAX);
                Here(x, notCntPayload);
                x.Mov32(RAX, R12, OEeCycles);
                x.Add32RegReg(RAX, RBX);
                x.MovMem32(R12, OEeCycles, RAX);
                Here(x, ret);
                Close();
            }

            // ---- HandleIopTransfer ----
            r1Iop.Place(x);
            {
                Open();
                var ret = new List<int>();
                x.CmpMem32Imm8(R12, OIopCounter, 0);
                int noData = x.JeRel32Placeholder();
                x.CmpMem32Imm8(R12, OCount, 0);
                int noData2 = x.JeRel32Placeholder();
                // WriteFifoToIop: min(counter, count) words to IOP RAM at MADR
                x.Mov32(RBP, R13, D10Madr);                                  // madr
                x.Mov32(RBX, R12, OIopCounter);
                x.Mov32(RAX, R12, OCount);
                x.Cmp32RegReg(RBX, RAX);
                x.Cmova32RegReg(RBX, RAX);                                   // words
                x.MovReg32Reg32(RSI, RBP);
                x.And32Imm(RSI, 0x001FFFFF);                                 // destination byte
                x.MovReg32Reg32(RDI, RBX);
                int pop = x.Position;
                x.Test32RegReg(RDI, RDI);
                int poppedAll = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, Fifo);
                x.Sub32(RAX, R12, OHead);
                x.Cmp32RegReg(RAX, RDI);
                x.Cmova32RegReg(RAX, RDI);                                   // fifo words
                x.MovReg32Imm32(RCX, 0x00200000);
                x.Sub32RegReg(RCX, RSI);
                x.Shr32Imm(RCX, 2);
                x.Cmp32RegReg(RCX, RAX);
                x.Cmova32RegReg(RCX, RAX);
                x.Test32RegReg(RCX, RCX);
                x.Cmove32RegReg(RCX, RAX);                                   // chunk
                x.MovMem32(X64Reg.RSP, 0x30, RCX);
                x.Shl32Imm(RCX, 2);
                x.MovMem64(X64Reg.RSP, 0x20, RCX);
                x.Lea64(RCX, R12, OFifo);
                x.Mov32(RDX, R12, OHead);
                x.Shl32Imm(RDX, 2);
                x.MovReg64Imm64(R8, iopRam);
                x.MovReg32Reg32(R9, RSI);
                Call(copy);
                x.Mov32(RAX, X64Reg.RSP, 0x30);
                x.Mov32(RCX, R12, OHead);
                x.Add32RegReg(RCX, RAX);
                x.And32Imm(RCX, Fifo - 1);
                x.MovMem32(R12, OHead, RCX);
                x.Mov32(RCX, R12, OCount);
                x.Sub32RegReg(RCX, RAX);
                x.MovMem32(R12, OCount, RCX);
                x.Sub32RegReg(RDI, RAX);
                x.Shl32Imm(RAX, 2);
                x.Add32RegReg(RSI, RAX);
                x.And32Imm(RSI, 0x001FFFFF);
                x.PatchRel32(x.JmpRel32Placeholder(), pop);
                Here(x, poppedAll);
                x.MovReg32Reg32(RCX, RBP);
                x.MovReg32Reg32(RDX, RBX);
                x.Shl32Imm(RDX, 2);
                Call(IopInvalidateNative.Entry);
                x.MovReg32Reg32(RAX, RBX);
                x.Shl32Imm(RAX, 2);
                x.Add32RegReg(RAX, RBP);
                x.And32Imm(RAX, 0x001FFFFF);
                x.MovMem32(R13, D10Madr, RAX);
                x.MovReg32Reg32(RAX, RBX);
                x.Shr32Imm(RAX, 2);
                x.Add32(RAX, R12, OIopCycles);
                x.MovMem32(R12, OIopCycles, RAX);
                x.Mov32(RAX, R12, OIopCounter);
                x.Sub32RegReg(RAX, RBX);
                x.MovMem32(R12, OIopCounter, RAX);
                x.Test32RegReg(RAX, RAX);
                int notLanded = x.JnzRel32Placeholder();
                // the IOP packet landed: the observer's tee
                x.Mov32(RSI, R12, OPacketStart);
                x.Lea32(RAX, RSI, 8);
                x.And32Imm(RAX, 0x001FFFFC);
                x.MovReg64Imm64(RCX, iopRam);
                x.Mov32BaseIndex(RDI, RCX, RAX);
                x.Mov32(RBX, R12, OPacketWords);
                x.Shl32Imm(RBX, 2);
                Tee(2, RDI, RSI, RBX);
                x.MovMem32Imm32(R12, OLastIrq, 0);
                Here(x, notLanded);
                Here(x, noData, noData2);
                // the counter spent: the end, or the next tag
                x.CmpMem32Imm8(R12, OIopCounter, 0);
                ret.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R12, OIopEnd, 0);
                int readTag = x.JeRel32Placeholder();
                x.MovMem32Imm32(R12, OIopEnd, 0);
                x.MovMem32Imm32(R12, OIopBusy, 0);
                x.CmpMem32Imm8(R12, OIopCycles, 0);
                int cyc = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R12, OIopCycles, 1);
                Here(x, cyc);
                x.MovReg32Imm32(RCX, 10);
                x.MovReg32Imm32(RDX, Dmac_IOP.SIF1_COMPLETION_DELAY_TICKS);
                Call(IopDmacNative.ScheduleCompleteEntry);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, readTag);
                x.CmpMem32Imm8(R12, OCount, 4);
                ret.Add(x.JlRel32Placeholder());
                // SifIopReadTag
                PopReg(RBX); PopReg(RSI); PopReg(RAX); PopReg(RAX);
                x.MovReg32Reg32(RAX, RBX);
                x.And32Imm(RAX, 0x00FFFFFF);
                x.MovMem32(R12, OPacketStart, RAX);
                x.MovMem32(R13, D10Madr, RAX);
                x.And32Imm(RSI, 0x000FFFFC);
                x.MovMem32(R12, OPacketWords, RSI);
                x.MovMem32(R12, OIopCounter, RSI);
                x.MovReg32Reg32(RAX, RBX);
                x.Shr32Imm(RAX, 31);
                x.MovMem32(R12, OLastIrq, RAX);
                x.Test32Imm(RBX, unchecked((int)0xC0000000u));
                ret.Add(x.JzRel32Placeholder());
                x.MovMem32Imm32(R12, OIopEnd, 1);
                Here(x, ret);
                Close();
            }

            // ================= public entries =================
            void Entry(string name, long block, Action body)
            {
                entries[name] = x.Position;
                x.Vzeroupper();
                x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(32);                                           // 8 + 56 + 32: aligned
                x.MovReg64Imm64(R12, block);
                x.MovReg64Imm64(R13, iopRegs);
                x.MovReg64Imm64(R14, eeRegs);
                body();
                x.AddRspImm32(32);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }
            void Busy(int bit) { x.Mov32(RAX, R14, F240); x.Or32Imm(RAX, bit); x.MovMem32(R14, F240, RAX); }
            Entry("Sif0StartEe", s0, () => { Busy(0x2000); x.MovMem32Imm32(R12, OEeBusy, 1); x.MovMem32Imm32(R12, OEeEnd, 0); r0.Call(x); });
            Entry("Sif0ResumeEe", s0, () => { Busy(0x2000); r0.Call(x); });
            Entry("Sif0StartIop", s0, () => { Busy(0x20); x.MovMem32Imm32(R12, OIopBusy, 1); x.MovMem32Imm32(R12, OIopEnd, 0); r0.Call(x); });
            Entry("Sif0ResumeIop", s0, () => { Busy(0x20); r0.Call(x); });
            Entry("Sif1StartEe", s1, () =>
            {
                // StartEe(madr ECX, qwc EDX, chcr R8D): a chain started on a payload whose CHCR tag ends it
                Busy(0x4000);
                x.MovMem32Imm32(R12, OEeBusy, 1);
                x.MovMem32Imm32(R12, OEeEnd, 0);
                var no = new List<int>();
                x.MovReg32Reg32(RAX, R8);
                x.Shr32Imm(RAX, 2);
                x.And32Imm(RAX, 3);
                x.Cmp32Imm(RAX, 1); no.Add(x.JnzRel32Placeholder());
                x.Test32RegReg(RDX, RDX); no.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(RAX, R8);
                x.Shr32Imm(RAX, 28);
                x.And32Imm(RAX, 7);
                x.Test32RegReg(RAX, RAX); int ends = x.JzRel32Placeholder();
                x.Cmp32Imm(RAX, 7); int ends2 = x.JeRel32Placeholder();
                x.Test32Imm(R8, unchecked((int)0x80000000u)); no.Add(x.JzRel32Placeholder());
                x.Test32Imm(R8, 0x80); no.Add(x.JzRel32Placeholder());
                Here(x, ends, ends2);
                x.MovMem32Imm32(R12, OEeEnd, 1);
                Here(x, no);
                r1.Call(x);
            });
            Entry("Sif1ResumeEe", s1, () => { Busy(0x4000); r1.Call(x); });
            Entry("Sif1StartIop", s1, () => { Busy(0x40); x.MovMem32Imm32(R12, OIopBusy, 1); x.MovMem32Imm32(R12, OIopEnd, 0); r1.Call(x); });
            Entry("Sif1ResumeIop", s1, () => { Busy(0x40); r1.Call(x); });

            // ---- the IOP DMAC's SIF re-arm: the endpoint still owns it -> resumed (1) ----
            int resumeIop = x.Position;
            {
                x.SubRspImm32(40);
                x.Cmp32Imm(RCX, 9);
                int ten = x.JnzRel32Placeholder();
                x.MovReg64Imm64(RAX, s0);
                x.CmpMem32Imm8(RAX, OIopBusy, 0);
                int idle = x.JeRel32Placeholder();
                x.MovReg64Imm64(RAX, 0x1111111111111111); int p0 = x.Position - 8;
                x.CallReg(RAX);
                x.MovReg32Imm32(RAX, 1);
                int done = x.JmpRel32Placeholder();
                Here(x, ten);
                x.MovReg64Imm64(RAX, s1);
                x.CmpMem32Imm8(RAX, OIopBusy, 0);
                int idle2 = x.JeRel32Placeholder();
                x.MovReg64Imm64(RAX, 0x1111111111111111); int p1 = x.Position - 8;
                x.CallReg(RAX);
                x.MovReg32Imm32(RAX, 1);
                int done2 = x.JmpRel32Placeholder();
                Here(x, idle, idle2);
                x.Xor32RegReg(RAX, RAX);
                Here(x, done, done2);
                x.AddRspImm32(40);
                x.Ret();
                resumePatches = (p0, p1);
            }

            // ---- EE DMA 5 (SIF0) / 6 (SIF1): ECX ch, EDX resume; the device owns completion (EAX 0) ----
            int EeHandler(string start, string resume, int chcrReg)
            {
                int at = x.Position;
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, (long)Dmac.S + sBlocks);
                x.Imul64RegRegImm32(RDX, RCX, eeReqSize);
                x.Add64RegReg(RAX, RDX);
                x.CmpMem32Imm8(RAX, rqArmed, 0);
                int arm = x.JeRel32Placeholder();
                x.MovReg64Imm64(RAX, 0x1111111111111111); resumeSites.Add((x.Position - 8, resume));
                x.CallReg(RAX);
                int out1 = x.JmpRel32Placeholder();
                Here(x, arm);
                x.MovMem32Imm32(RAX, rqArmed, 1);
                x.MovReg64Imm64(RAX, eeRegs);
                x.Mov32(RCX, RAX, chcrReg + 0x10);
                x.Mov32(RDX, RAX, chcrReg + 0x20);
                x.Mov32(R8, RAX, chcrReg);
                x.MovReg64Imm64(RAX, 0x1111111111111111); resumeSites.Add((x.Position - 8, start));
                x.CallReg(RAX);
                Here(x, out1);
                x.Xor32RegReg(RAX, RAX);
                x.AddRspImm32(40);
                x.Ret();
                return at;
            }
            int ee5 = EeHandler("Sif0StartEe", "Sif0ResumeEe", S0Chcr);
            int ee6 = EeHandler("Sif1StartEe", "Sif1ResumeEe", S1Chcr);
            // ---- EE DMA 7 (SIF2): armed once (a zero QWC still a quadword), then complete ----
            int ee7 = x.Position;
            {
                x.MovReg64Imm64(RAX, (long)Dmac.S + sBlocks);
                x.Imul64RegRegImm32(RDX, RCX, eeReqSize);
                x.Add64RegReg(RAX, RDX);
                x.CmpMem32Imm8(RAX, rqArmed, 0);
                int armed = x.JnzRel32Placeholder();
                x.MovMem32Imm32(RAX, rqArmed, 1);
                // StartEe then PumpEe with the unbounded atomic budget: the whole transfer at once
                x.MovReg64Imm64(RAX, (long)&State->Sif2EeBusy);
                x.MovMem32Imm32(RAX, 0, 0);
                x.MovReg64Imm64(RAX, (long)&State->Sif2PendingQwc);
                x.MovMem32Imm32(RAX, 0, 0);
                Here(x, armed);
                x.MovReg64Imm64(RAX, (long)&State->Sif2EeBusy);
                x.MovMem32Imm32(RAX, 0, 0);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
            }
            // ---- IOP DMA 9 (SIF0) / 10 (SIF1): ECX ch, RDX budget*; DeviceArmed, then StartIop ----
            int IopHandler(string start, int baseReg)
            {
                int at = x.Position;
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, (long)Dmac_IOP.S + iopActive);
                x.Imul64RegRegImm32(RDX, RCX, Dmac_IOP.RequestSize);
                x.Add64RegReg(RAX, RDX);
                x.MovMem32Imm32(RAX, iopRqArmed, 1);
                x.MovReg64Imm64(RAX, iopRegs);
                x.Mov32(RCX, RAX, baseReg);
                x.Mov32(RDX, RAX, baseReg + 4);
                x.Mov32(R8, RAX, baseReg + 8);
                x.MovReg64Imm64(RAX, 0x1111111111111111); resumeSites.Add((x.Position - 8, start));
                x.CallReg(RAX);
                x.AddRspImm32(40);
                x.Ret();
                return at;
            }
            int iop9 = IopHandler("Sif0StartIop", 0x520);
            int iop10 = IopHandler("Sif1StartIop", 0x530);

            foreach (Sub s in new[] { iAbort, iResolve, iNotify, iFireStall, r0, r0Iop, r0Ee, r0Junk, r1, r1Ee, r1Iop, r1Stall })
                s.Patch(x);

            byte[] bytes = x.Code.ToArray();
            IntPtr code = JITx86ExecutableMemory.AllocateRaw(bytes);
            long b = (long)code;
            void Imm(int at, long value) => *(long*)(b + at) = value;
            Imm(resumePatches.Item1, b + entries["Sif0ResumeIop"]);
            Imm(resumePatches.Item2, b + entries["Sif1ResumeIop"]);
            foreach (var (at, name) in resumeSites)
                Imm(at, b + entries[name]);
            var labels = new List<string>(entries.Keys);
            var offsets = new List<int>(entries.Values);
            JITx86ExecutableMemory.NameRegionLabels(code, "SIF", labels.ToArray(), offsets.ToArray());
            Sif0StartEe = (delegate* unmanaged<uint, uint, uint, void>)(b + entries["Sif0StartEe"]);
            Sif0ResumeEe = (delegate* unmanaged<void>)(b + entries["Sif0ResumeEe"]);
            Sif0StartIop = (delegate* unmanaged<uint, uint, uint, void>)(b + entries["Sif0StartIop"]);
            Sif0ResumeIop = (delegate* unmanaged<void>)(b + entries["Sif0ResumeIop"]);
            Sif1StartEe = (delegate* unmanaged<uint, uint, uint, void>)(b + entries["Sif1StartEe"]);
            Sif1ResumeEe = (delegate* unmanaged<void>)(b + entries["Sif1ResumeEe"]);
            Sif1StartIop = (delegate* unmanaged<uint, uint, uint, void>)(b + entries["Sif1StartIop"]);
            Sif1ResumeIop = (delegate* unmanaged<void>)(b + entries["Sif1ResumeIop"]);
            DmacNative.HandlerTable[5] = b + ee5;
            DmacNative.HandlerTable[6] = b + ee6;
            DmacNative.HandlerTable[7] = b + ee7;
            IopDmacNative.HandlerTable[9] = b + iop9;
            IopDmacNative.HandlerTable[10] = b + iop10;
            *IopDmacNative.SifResumeCell = b + resumeIop;
        }

        private static (int, int) resumePatches;
        private static readonly List<(int, string)> resumeSites = new();
    }
}
