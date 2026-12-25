using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  The IOP DMAC, as native code: CHCR / DPCR / DPCR2 / DICR / DICR2 / DMACEN /
    //  DMACINTEN writes, the request queue (QueueDMA: SIF endpoints, SPU2 supersede, SIO2
    //  arms, duplicates), StartRequest, the atomic run and its one-tick retry,
    //  MarkRequestComplete and its delayed completion (a native event), CompleteActiveRequest
    //  (CHCR.STR, DICR / DICR2 flags, the DMA interrupt), the pending-start sweep and the
    //  pump. Its state is Dmac_IOP.IopDmacState and the register window; the managed
    //  Dmac_IOP reads the same memory.
    //
    //  Each channel's device side is HandlerTable[ch]: ECX the channel, RDX a ulong* byte
    //  budget. MDEC (0, 1), GPU (2), PIO (5) and OTC (6) are emitted here; the others are
    //  their device's code (SIF until it is native, CDVD, SPU2, DEV9, SIO2), reached
    //  through the managed handler stub.
    //
    //  Registers inside: R15 the state, R14 the register window (callee-saved, kept by
    //  every routine). Internal routines take the channel in ECX.
    // ============================================================================
    internal static unsafe class IopDmacNative
    {
        internal const int CompleteEventKind = 6, AtomicResumeEventKind = 7;
        private const uint STR = 0x01000000u;
        private const long TickBandwidth = 33554432L;

        internal static readonly long* HandlerTable = (long*)NativeMemory.AllocZeroed(16, 8);
        // For the IOP store path (built on its own schedule): [0] WriteChcr, [1] WriteDpcr,
        // [2] WriteDpcr2, [3] WriteDmacEnable, [4] WriteDmacInten.
        internal static readonly long* StoreCells = (long*)NativeMemory.AllocZeroed(8, 8);
        // int SifIopResume(ch): SIF's (SifNative), the managed endpoint test until it is built.
        internal static readonly long* SifResumeCell = InitSifResumeCell();
        private static long* InitSifResumeCell()
        {
            long* cell = (long*)NativeMemory.AllocZeroed(8);
            *cell = (long)(delegate* unmanaged<int, int>)&SifIopResume;
            return cell;
        }
        private static readonly uint* BaseTable = InitBases();
        private static uint* InitBases()
        {
            uint* t = (uint*)NativeMemory.AllocZeroed(16, 4);
            uint[] b = { 0x080, 0x090, 0x0A0, 0x0B0, 0x0C0, 0x0D0, 0x0E0, 0x500, 0x510, 0x520, 0x530, 0x540, 0x550 };
            for (int i = 0; i < b.Length; i++) t[i] = b[i];
            return t;
        }

        internal static delegate* unmanaged<int, uint, void> WriteChcr;
        internal static delegate* unmanaged<int, int, void> Queue;
        internal static delegate* unmanaged<int, int, void> MarkComplete;
        internal static delegate* unmanaged<int, int, void> ScheduleComplete;
        internal static delegate* unmanaged<uint, void> WriteDpcr, WriteDpcr2, WriteDmacEnable, WriteDmacInten;
        internal static delegate* unmanaged<uint, uint, void> WriteDicr, WriteDicr2;
        internal static delegate* unmanaged<void> Advance;
        internal static delegate* unmanaged<int, void> SignalSifTag;
        internal static delegate* unmanaged<void> CheckIrq;
        internal static long QueueEntry, MarkCompleteEntry, ScheduleCompleteEntry, SignalSifTagEntry,
            CompleteEventEntry, AtomicEventEntry;
        private static bool built;

        private static int SO(string f) => (int)Marshal.OffsetOf<Dmac_IOP.IopDmacState>(f);
        private static readonly int OActive = SO(nameof(Dmac_IOP.IopDmacState.Active));
        private static readonly int OPending = SO(nameof(Dmac_IOP.IopDmacState.Pending));
        private static readonly int OPendHead = SO(nameof(Dmac_IOP.IopDmacState.PendingHead));
        private static readonly int OPendCount = SO(nameof(Dmac_IOP.IopDmacState.PendingCount));
        private static readonly int OActiveMask = SO(nameof(Dmac_IOP.IopDmacState.ActiveMask));
        private static readonly int OPumpMask = SO(nameof(Dmac_IOP.IopDmacState.ActivePumpMask));
        private static readonly int OStartMask = SO(nameof(Dmac_IOP.IopDmacState.PendingStartMask));
        private static readonly int OEnable = SO(nameof(Dmac_IOP.IopDmacState.DmacEnable));
        private static readonly int OInten = SO(nameof(Dmac_IOP.IopDmacState.DmacInten));
        private static readonly int OCdvdActive = SO(nameof(Dmac_IOP.IopDmacState.CdvdDmaActive));
        private static readonly int OCdvdMadr = SO(nameof(Dmac_IOP.IopDmacState.CdvdDmaMadr));
        private static readonly int OSeq = SO(nameof(Dmac_IOP.IopDmacState.NextSequence));
        private static readonly int OCredit = SO(nameof(Dmac_IOP.IopDmacState.ByteCredit));
        private static readonly int ODelay = SO(nameof(Dmac_IOP.IopDmacState.CompleteDelay));
        private static readonly int OGen = SO(nameof(Dmac_IOP.IopDmacState.DmaGeneration));
        private static readonly int OInstant = SO(nameof(Dmac_IOP.IopDmacState.CompleteInstant));
        private static readonly int ODmaActive = SO(nameof(Dmac_IOP.IopDmacState.DmaActive));
        private static readonly int OAtomic = SO(nameof(Dmac_IOP.IopDmacState.AtomicResumeScheduled));
        // IopDmaRequestNative.
        private const int RSeq = 0x00, RChannel = 0x08, RMadr = 0x0C, RBcr = 0x10, RChcr = 0x14, RTadr = 0x18,
            RStarted = 0x1C, RForce = 0x20, RCompl = 0x24, RArmed = 0x28, RRemain = 0x30, RSize = Dmac_IOP.RequestSize;
        // Registers.
        private const int MADR = 0x0, BCR = 0x4, CHCR = 0x8, TADR = 0xC;
        private const int DPCR = 0x0F0, DICR = 0x0F4, DPCR2 = 0x570, DICR2 = 0x574, DMACEN = 0x578, DMACINTEN = 0x57C,
            ISTAT = 0x070;

        private sealed class Sub
        {
            public readonly List<int> Sites = new();
            public int Entry = -1;
            public void Call(X64Emitter x) => Sites.Add(x.CallRel32Placeholder());
            public void Jump(X64Emitter x) => Sites.Add(x.JmpRel32Placeholder());
            public void Place(X64Emitter x) => Entry = x.Position;
            public void Patch(X64Emitter x) { foreach (int s in Sites) x.PatchRel32(s, Entry); }
        }

        private static void Here(X64Emitter x, List<int> jumps) { foreach (int j in jumps) x.PatchRel32(j, x.Position); jumps.Clear(); }
        private static void Here(X64Emitter x, params int[] jumps) { foreach (int j in jumps) x.PatchRel32(j, x.Position); }

        // bt r32, r32 (CF = the bit).
        private static void Bt32(X64Emitter x, X64Reg rm, X64Reg bit)
        {
            int r = (int)bit, b = (int)rm;
            if (r >= 8 || b >= 8) x.U8((byte)(0x40 | (r >= 8 ? 4 : 0) | (b >= 8 ? 1 : 0)));
            x.U8(0x0F); x.U8(0xA3);
            x.U8((byte)(0xC0 | ((r & 7) << 3) | (b & 7)));
        }
        // bsf r32, r32.
        private static void Bsf32(X64Emitter x, X64Reg dst, X64Reg src)
        {
            int r = (int)dst, b = (int)src;
            if (r >= 8 || b >= 8) x.U8((byte)(0x40 | (r >= 8 ? 4 : 0) | (b >= 8 ? 1 : 0)));
            x.U8(0x0F); x.U8(0xBC);
            x.U8((byte)(0xC0 | ((r & 7) << 3) | (b & 7)));
        }
        // popcnt r32, r32.
        private static void Popcnt32(X64Emitter x, X64Reg dst, X64Reg src)
        {
            int r = (int)dst, b = (int)src;
            x.U8(0xF3);
            if (r >= 8 || b >= 8) x.U8((byte)(0x40 | (r >= 8 ? 4 : 0) | (b >= 8 ? 1 : 0)));
            x.U8(0x0F); x.U8(0xB8);
            x.U8((byte)(0xC0 | ((r & 7) << 3) | (b & 7)));
        }

        // dst = the channel's active block. ch is not changed.
        private static void Block(X64Emitter x, X64Reg ch, X64Reg dst)
        {
            x.Imul64RegRegImm32(dst, ch, RSize);
            x.Add64RegReg(dst, R15);
            x.Add64Imm(dst, OActive);
        }
        // dst = the channel's registers in the window.
        private static void Regs(X64Emitter x, X64Reg ch, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)BaseTable);
            x.Mov32BaseIndexScale4(dst, dst, ch);
            x.Add64RegReg(dst, R14);
        }
        // CF = the channel has an active request. Clobbers EAX.
        private static void TestActive(X64Emitter x, X64Reg ch)
        {
            x.Mov32(RAX, R15, OActiveMask);
            Bt32(x, RAX, ch);
        }
        // dst = 1 << ch (ch in ECX).
        private static void BitOf(X64Emitter x, X64Reg dst)
        {
            x.MovReg32Imm32(dst, 1);
            if (dst == RCX) throw new InvalidOperationException();
            x.Shl32Cl(dst);
        }
        // A byte flag of the channel: [R15 + offset + ch] = value.
        private static void SetFlag(X64Emitter x, int offset, X64Reg ch, int value)
        {
            x.Lea64(RAX, R15, offset);
            x.MovMem8Imm8BaseIndex(RAX, ch, (byte)value);
        }

        // ---- managed device sides (until each device is native) ----
        [UnmanagedCallersOnly]
        private static void ManagedHandler(int channel, ulong* budget) => Dmac_IOP.instance?.RunDeviceHandlerFromNative(channel, budget);
        [UnmanagedCallersOnly]
        private static void Spu2Interrupt(int core) => Dmac_IOP.instance?.Spu2InterruptFromNative(core);
        [UnmanagedCallersOnly]
        private static void CdvdDma3Complete() => Cdvd.NotifyDma3ReadCompleteStatic();
        [UnmanagedCallersOnly]
        private static int CdvdHasData() => Cdvd.HasNDataOutStatic() ? 1 : 0;
        [UnmanagedCallersOnly]
        private static void QueueOverflow(int channel) => throw new InvalidOperationException($"IOP DMA{channel} request queue overflow");
        // SIF's IOP endpoint still owns the transfer: resumed (1), or not (0).
        [UnmanagedCallersOnly]
        private static int SifIopResume(int channel) => Dmac_IOP.SifIopResumeFromNative(channel) ? 1 : 0;

        // A call out of the DMAC: aligned stack, volatile registers lost.
        private static void CallOut(X64Emitter x, delegate* unmanaged<int, void> fn) { x.MovReg64Imm64(RAX, (long)fn); x.CallReg(RAX); }

        internal static void Build(PX86.PS2Emulator.IOP.IOP iop)
        {
            if (built)
                return;
            built = true;
            EventQueueNative.EnsureBuilt();
            IopInvalidateNative.Build(iop);

            var x = new X64Emitter();
            long hwRegs = (long)Memory.X86.HwRegisterFile.Iop;
            var entries = new Dictionary<string, int>();

            var iCheck = new Sub(); var iDicrFlag = new Sub(); var iCompleteActive = new Sub();
            var iCompleteScheduled = new Sub(); var iStartNext = new Sub(); var iMark = new Sub();
            var iSchedule = new Sub(); var iClearStopped = new Sub(); var iSupersede = new Sub();
            var iWriteChcr = new Sub(); var iQueue = new Sub(); var iEnqueue = new Sub();
            var iTryStart = new Sub(); var iStart = new Sub(); var iRunAtomic = new Sub();
            var iAtomic = new Sub(); var iAtomicEvent = new Sub(); var iCompleteEvent = new Sub();
            var iAdvance = new Sub(); var iPump = new Sub(); var iDpcr = new Sub(); var iDpcr2 = new Sub();
            var iDicr = new Sub(); var iDicr2 = new Sub(); var iEnable = new Sub(); var iInten = new Sub();
            var iSifTag = new Sub(); var iClearActive = new Sub(); var iCheckPlain = new Sub();

            // ---- public entries: the base registers, then the internal routine ----
            void Entry(string name, Sub target, Action<X64Emitter> args = null)
            {
                entries[name] = x.Position;
                x.Vzeroupper();
                x.Push(R14); x.Push(R15);
                x.SubRspImm32(40);                                    // 8 + 16 + 40: aligned
                x.MovReg64Imm64(R15, (long)Dmac_IOP.S);
                x.MovReg64Imm64(R14, hwRegs);
                args?.Invoke(x);
                target.Call(x);
                x.AddRspImm32(40);
                x.Pop(R15); x.Pop(R14);
                x.Ret();
            }
            Entry("WriteChcr", iWriteChcr);
            Entry("Queue", iQueue);
            Entry("MarkComplete", iMark);
            Entry("ScheduleComplete", iSchedule);
            Entry("CompleteEvent", iCompleteEvent);
            Entry("AtomicEvent", iAtomicEvent);
            Entry("WriteDpcr", iDpcr);
            Entry("WriteDpcr2", iDpcr2);
            Entry("WriteDicr", iDicr);
            Entry("WriteDicr2", iDicr2);
            Entry("WriteDmacEnable", iEnable);
            Entry("WriteDmacInten", iInten);
            Entry("Advance", iAdvance);
            Entry("SignalSifTag", iSifTag);
            Entry("CheckIrq", iCheckPlain);

            // Internal frames: push rbx, push rsi + 40 keeps calls aligned.
            void Open() { x.Push(RBX); x.Push(RSI); x.SubRspImm32(40); }
            void Close() { x.AddRspImm32(40); x.Pop(RSI); x.Pop(RBX); x.Ret(); }

            // ================= CheckDmaIrq(EDX force) =================
            iCheckPlain.Place(x);
            x.Xor32RegReg(RDX, RDX);
            iCheck.Place(x);
            {
                x.Mov32(RAX, R14, DICR);
                x.Mov32(RCX, R14, DICR2);
                x.Mov32(R8, R15, OInten);
                x.MovReg32Reg32(R11, RDX);                                // force
                x.MovReg32Reg32(RDX, RAX);
                x.Shr32Imm(RDX, 8);
                x.And32RegReg(RDX, RAX);
                x.Shr32Imm(RDX, 16);
                x.And32Imm(RDX, 0x7F);                                    // DICR pending
                x.MovReg32Reg32(R9, RCX);
                x.Shr32Imm(R9, 8);
                x.And32RegReg(R9, RCX);
                x.Shr32Imm(R9, 16);
                x.And32Imm(R9, 0x3F);
                x.MovReg32Reg32(R10, RCX);
                x.Shr32Imm(R10, 24);
                x.And32Imm(R10, 0x0C);
                x.Or32RegReg(R9, R10);                                    // DICR2 pending (SIF always)
                x.And32Imm(RAX, 0x7FFFFFFF);
                x.And32Imm(RCX, 0x7FFFFFFF);
                var noMaster = new List<int>();
                x.Test32Imm(R8, 1);
                noMaster.Add(x.JzRel32Placeholder());
                x.Test32Imm(RAX, 0x8000);
                int setD = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0x800000);
                int noD = x.JzRel32Placeholder();
                x.Test32RegReg(RDX, RDX);
                int noD2 = x.JzRel32Placeholder();
                Here(x, setD);
                x.Or32Imm(RAX, unchecked((int)0x80000000u));
                Here(x, noD, noD2);
                x.Test32Imm(RCX, 0x8000);
                int setE = x.JnzRel32Placeholder();
                x.Test32Imm(RCX, 0x800000);
                int noE = x.JzRel32Placeholder();
                x.Test32RegReg(R9, R9);
                int noE2 = x.JzRel32Placeholder();
                Here(x, setE);
                x.Or32Imm(RCX, unchecked((int)0x80000000u));
                Here(x, noE, noE2);
                Here(x, noMaster);
                x.MovMem32(R14, DICR, RAX);
                x.MovMem32(R14, DICR2, RCX);
                // fire = force || (anything pending && controller enabled && master not masked)
                x.Test32RegReg(R11, R11);
                int fire = x.JnzRel32Placeholder();
                var noFire = new List<int>();
                x.Test32Imm(R8, 1); noFire.Add(x.JzRel32Placeholder());
                x.Test32Imm(R8, 2); noFire.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(R10, RAX);
                x.Or32RegReg(R10, RCX);
                x.And32Imm(R10, 0x8000);
                x.Or32RegReg(R10, RDX);
                x.Or32RegReg(R10, R9);
                noFire.Add(x.JzRel32Placeholder());
                Here(x, fire);
                x.OrMem32Imm32(R14, ISTAT, 8);                            // I_STAT |= DMA
                Here(x, noFire);
                x.Ret();
            }

            // ================= SetDicrFlag(ECX ch) -> EAX =================
            iDicrFlag.Place(x);
            {
                var no = new List<int>();
                x.Cmp32Imm(RCX, 6);
                int second = x.JaRel32Placeholder();
                x.Mov32(RAX, R14, DICR);
                x.Shr32Imm(RAX, 16);
                x.And32Imm(RAX, 0x7F);
                Bt32(x, RAX, RCX);
                no.Add(x.JaeRel32Placeholder());
                x.MovReg32Imm32(RAX, 0x01000000);
                x.Shl32Cl(RAX);
                x.Or32(RAX, R14, DICR);
                x.MovMem32(R14, DICR, RAX);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                Here(x, second);
                x.Lea32(RDX, RCX, -7);                                    // the DMA2 channel
                x.Cmp32Imm(RDX, 5);
                no.Add(x.JaRel32Placeholder());
                x.Cmp32Imm(RDX, 2); int sif = x.JeRel32Placeholder();
                x.Cmp32Imm(RDX, 3); int sif2 = x.JeRel32Placeholder();
                x.Mov32(RAX, R14, DICR2);
                x.Shr32Imm(RAX, 16);
                x.And32Imm(RAX, 0x3F);
                Bt32(x, RAX, RDX);
                no.Add(x.JaeRel32Placeholder());
                Here(x, sif, sif2);
                x.Push(RCX);
                x.MovReg32Reg32(RCX, RDX);
                x.MovReg32Imm32(RAX, 0x01000000);
                x.Shl32Cl(RAX);
                x.Pop(RCX);
                x.Or32(RAX, R14, DICR2);
                x.MovMem32(R14, DICR2, RAX);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                Here(x, no);
                x.Xor32RegReg(RAX, RAX);
                x.Ret();
            }

            // ================= ClearActive(ECX ch) =================
            iClearActive.Place(x);
            {
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Not32(RAX);
                x.And32(RAX, R15, OActiveMask);
                x.MovMem32(R15, OActiveMask, RAX);
                Block(x, RCX, RDX);
                x.Xor32RegReg(RAX, RAX);
                for (int o = 0; o < RSize; o += 8) x.MovMem64(RDX, o, RAX);
                x.Ret();
            }

            // ================= StartNextRequestAfterCompletion(ECX ch) =================
            iStartNext.Place(x);
            {
                x.Lea64(RAX, R15, OPendCount);
                x.Mov32BaseIndexScale4(RAX, RAX, RCX);
                x.Test32RegReg(RAX, RAX);
                int none = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Or32(RAX, R15, OStartMask);
                x.MovMem32(R15, OStartMask, RAX);
                Here(x, none);
                x.Ret();
            }

            // ================= CompleteActiveRequest(ECX ch) =================
            iCompleteActive.Place(x);
            {
                Open();
                x.MovReg32Reg32(RBX, RCX);
                Regs(x, RBX, RSI);
                SetFlag(x, ODmaActive, RBX, 0);
                x.Mov32(RAX, RSI, CHCR);
                x.Test32Imm(RAX, unchecked((int)STR));
                int noStr = x.JzRel32Placeholder();
                x.And32Imm(RAX, unchecked((int)~STR));
                x.MovMem32(RSI, CHCR, RAX);
                Here(x, noStr);
                // SPU2's DMA interrupt for its cores' channels.
                x.Cmp32Imm(RBX, 4); int not4 = x.JnzRel32Placeholder();
                x.Xor32RegReg(RCX, RCX);
                CallOut(x, (delegate* unmanaged<int, void>)&Spu2Interrupt);
                int spuDone = x.JmpRel32Placeholder();
                Here(x, not4);
                x.Cmp32Imm(RBX, 7); int not7 = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RCX, 1);
                CallOut(x, (delegate* unmanaged<int, void>)&Spu2Interrupt);
                Here(x, not7, spuDone);
                x.MovReg32Reg32(RCX, RBX);
                iDicrFlag.Call(x);
                x.MovReg32Reg32(RDX, RAX);
                iCheck.Call(x);
                // CDVD's command IRQ after DMA3's completion edge.
                x.Cmp32Imm(RBX, 3); int not3 = x.JnzRel32Placeholder();
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<void>)&CdvdDma3Complete);
                x.CallReg(RAX);
                Here(x, not3);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Not32(RAX);
                x.MovReg32Reg32(RDX, RAX);
                x.And32(RDX, R15, OPumpMask);
                x.MovMem32(R15, OPumpMask, RDX);
                SetFlag(x, OAtomic, RBX, 0);
                x.MovReg32Reg32(RCX, RBX);
                iClearActive.Call(x);
                x.Lea64(RAX, R15, OCredit);
                x.Xor32RegReg(RDX, RDX);
                x.MovMem64BaseIndexScale8Disp32(RAX, RBX, 0, RDX);
                Close();
            }

            // ================= CompleteScheduledChannel(ECX ch, RDX seq) =================
            iCompleteScheduled.Place(x);
            {
                Open();
                x.MovReg32Reg32(RBX, RCX);
                TestActive(x, RBX);
                int none = x.JaeRel32Placeholder();
                Block(x, RBX, RAX);
                x.Cmp64(RDX, RAX, RSeq);
                int stale = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                iCompleteActive.Call(x);
                x.MovReg32Reg32(RCX, RBX);
                iStartNext.Call(x);
                Here(x, none, stale);
                Close();
            }

            // ================= MarkRequestComplete(ECX ch, EDX delay) =================
            iMark.Place(x);
            {
                var ret = new List<int>();
                TestActive(x, RCX);
                ret.Add(x.JaeRel32Placeholder());
                Block(x, RCX, R10);
                x.CmpMem32Imm8(R10, RCompl, 0); ret.Add(x.JnzRel32Placeholder());
                x.Lea64(RAX, R15, OInstant);
                x.Movzx32FromMem8BaseIndex(RAX, RAX, RCX);
                x.Test32RegReg(RAX, RAX);
                int notInstant = x.JzRel32Placeholder();
                x.Xor32RegReg(RDX, RDX);
                int haveDelay = x.JmpRel32Placeholder();
                Here(x, notInstant);
                x.Test32RegReg(RDX, RDX);
                int nonNegative = x.JnsRel32Placeholder();
                x.Lea64(RAX, R15, ODelay);
                x.Mov32BaseIndexScale4(RDX, RAX, RCX);
                Here(x, nonNegative, haveDelay);
                x.MovMem32Imm32(R10, RCompl, 1);
                x.Cmp32Imm(RDX, 0);
                int later = x.JgRel32Placeholder();
                x.Mov64(RDX, R10, RSeq);
                iCompleteScheduled.Jump(x);
                Here(x, later);
                x.Mov64(R8, R10, RSeq);
                x.Shl64Imm(R8, 4);
                x.Or64RegReg(R8, RCX);
                x.MovReg32Reg32(RCX, RDX);
                x.MovReg32Imm32(RDX, CompleteEventKind);
                x.MovReg64Imm64(RAX, EventQueueNative.PushEntry);
                x.JmpReg(RAX);
                Here(x, ret);
                x.Ret();
            }

            // ================= ScheduleComplete(ECX ch, EDX delay): started requests only =================
            iSchedule.Place(x);
            {
                TestActive(x, RCX);
                int none = x.JaeRel32Placeholder();
                Block(x, RCX, R10);
                x.CmpMem32Imm8(R10, RStarted, 0);
                int notStarted = x.JeRel32Placeholder();
                iMark.Jump(x);
                Here(x, none, notStarted);
                x.Ret();
            }

            // ================= ClearStoppedChannel(ECX ch) / SupersedeChannel(ECX ch) =================
            void EmitClear(Sub sub, bool stopped)
            {
                sub.Place(x);
                Open();
                x.MovReg32Reg32(RBX, RCX);
                iClearActive.Call(x);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Not32(RAX);
                x.MovReg32Reg32(RDX, RAX);
                x.And32(RDX, R15, OStartMask);
                x.MovMem32(R15, OStartMask, RDX);
                x.MovReg32Reg32(RDX, RAX);
                x.And32(RDX, R15, OPumpMask);
                x.MovMem32(R15, OPumpMask, RDX);
                SetFlag(x, OAtomic, RBX, 0);
                x.Lea64(RAX, R15, OCredit);
                x.Xor32RegReg(RDX, RDX);
                x.MovMem64BaseIndexScale8Disp32(RAX, RBX, 0, RDX);
                x.Lea64(RAX, R15, OPendHead);
                x.MovMem32BaseIndexScale4Imm32(RAX, RBX, 0);
                x.Lea64(RAX, R15, OPendCount);
                x.MovMem32BaseIndexScale4Imm32(RAX, RBX, 0);
                if (stopped)
                    SetFlag(x, ODmaActive, RBX, 0);
                x.Lea64(RAX, R15, OGen);
                x.Mov32BaseIndexScale4(RDX, RAX, RBX);
                x.Add32Imm(RDX, 1);
                x.MovMem32BaseIndexScale4(RAX, RBX, RDX);
                if (stopped)
                {
                    x.Cmp32Imm(RBX, 3);
                    int not3 = x.JnzRel32Placeholder();
                    x.MovMem32Imm32(R15, OCdvdActive, 0);
                    x.MovMem32Imm32(R15, OCdvdMadr, 0);
                    Here(x, not3);
                }
                Close();
            }
            EmitClear(iClearStopped, true);
            EmitClear(iSupersede, false);

            // ================= WriteChcr(ECX ch, EDX value) =================
            iWriteChcr.Place(x);
            {
                Open();
                x.MovReg32Reg32(RBX, RCX);
                Regs(x, RBX, RSI);
                x.Mov32(RAX, RSI, CHCR);
                x.MovMem32(RSI, CHCR, RDX);
                x.Test32Imm(RDX, unchecked((int)STR));
                int start = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                iClearStopped.Call(x);
                var ret = new List<int>();
                ret.Add(x.JmpRel32Placeholder());
                Here(x, start);
                x.Test32Imm(RAX, unchecked((int)STR));
                int rising = x.JzRel32Placeholder();
                // Re-armed while STR stays set: SPU2 core0, and the DMA2 channels 7, 9-12.
                x.Cmp32Imm(RBX, 4);
                int not4 = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(RDX, RDX);
                iQueue.Call(x);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, not4);
                x.Cmp32Imm(RBX, 7); int re7 = x.JeRel32Placeholder();
                x.Cmp32Imm(RBX, 9); ret.Add(x.JbRel32Placeholder());     // 8: no re-arm
                Here(x, re7);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RDX, 1);
                iQueue.Call(x);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, rising);
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(RDX, RDX);
                x.Cmp32Imm(RBX, 6);
                int first = x.JbeRel32Placeholder();
                x.MovReg32Imm32(RDX, 1);
                Here(x, first);
                iQueue.Call(x);
                Here(x, ret);
                Close();
            }

            // ================= Enqueue(ECX ch, RDX request) =================
            iEnqueue.Place(x);
            {
                x.Lea64(R8, R15, OPendCount);
                x.Mov32BaseIndexScale4(R9, R8, RCX);
                x.Cmp32Imm(R9, Dmac_IOP.PendingCapacity);
                int room = x.JbRel32Placeholder();
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int, void>)&QueueOverflow);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                Here(x, room);
                // the slot: (head + count) & 7, of the channel's ring
                x.Lea64(RAX, R15, OPendHead);
                x.Mov32BaseIndexScale4(R10, RAX, RCX);
                x.Add32RegReg(R10, R9);
                x.And32Imm(R10, Dmac_IOP.PendingCapacity - 1);
                x.MovReg32Reg32(R11, RCX);
                x.Imul64RegRegImm32(R11, R11, Dmac_IOP.PendingCapacity);
                x.Add32RegReg(R10, R11);
                x.Imul64RegRegImm32(R10, R10, RSize);
                x.Add64RegReg(R10, R15);
                x.Add64Imm(R10, OPending);
                for (int o = 0; o < RSize; o += 8) { x.Mov64(RAX, RDX, o); x.MovMem64(R10, o, RAX); }
                x.Add32Imm(R9, 1);
                x.MovMem32BaseIndexScale4(R8, RCX, R9);
                x.Ret();
            }

            // ================= TryStartNextRequest(ECX ch) =================
            iTryStart.Place(x);
            {
                var ret = new List<int>();
                TestActive(x, RCX);
                ret.Add(x.JbRel32Placeholder());
                x.Lea64(R8, R15, OPendCount);
                x.Mov32BaseIndexScale4(R9, R8, RCX);
                x.Test32RegReg(R9, R9);
                ret.Add(x.JzRel32Placeholder());
                // the oldest queued request becomes the active one
                x.Lea64(RAX, R15, OPendHead);
                x.Mov32BaseIndexScale4(R10, RAX, RCX);
                x.Lea32(R11, R10, 1);
                x.And32Imm(R11, Dmac_IOP.PendingCapacity - 1);
                x.MovMem32BaseIndexScale4(RAX, RCX, R11);
                x.Sub32Imm(R9, 1);
                x.MovMem32BaseIndexScale4(R8, RCX, R9);
                x.MovReg32Reg32(R11, RCX);
                x.Imul64RegRegImm32(R11, R11, Dmac_IOP.PendingCapacity);
                x.Add32RegReg(R10, R11);
                x.Imul64RegRegImm32(R10, R10, RSize);
                x.Add64RegReg(R10, R15);
                x.Add64Imm(R10, OPending);
                Block(x, RCX, R11);
                for (int o = 0; o < RSize; o += 8) { x.Mov64(RAX, R10, o); x.MovMem64(R11, o, RAX); }
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Or32(RAX, R15, OActiveMask);
                x.MovMem32(R15, OActiveMask, RAX);
                iStart.Jump(x);
                Here(x, ret);
                x.Ret();
            }

            // ================= StartRequest(ECX ch): the active request =================
            iStart.Place(x);
            {
                Open();
                x.MovReg32Reg32(RBX, RCX);
                Block(x, RBX, RSI);
                x.Mov32(RAX, RSI, RChcr);
                x.Test32Imm(RAX, unchecked((int)STR));
                int started = x.JnzRel32Placeholder();
                SetFlag(x, ODmaActive, RBX, 0);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Not32(RAX);
                x.And32(RAX, R15, OPumpMask);
                x.MovMem32(R15, OPumpMask, RAX);
                x.MovReg32Reg32(RCX, RBX);
                iClearActive.Call(x);
                x.Lea64(RAX, R15, OCredit);
                x.Xor32RegReg(RDX, RDX);
                x.MovMem64BaseIndexScale8Disp32(RAX, RBX, 0, RDX);
                x.MovReg32Reg32(RCX, RBX);
                iStartNext.Call(x);
                var ret = new List<int>();
                ret.Add(x.JmpRel32Placeholder());
                Here(x, started);
                Regs(x, RBX, RDX);
                foreach ((int reg, int field) in new[] { (MADR, RMadr), (BCR, RBcr), (CHCR, RChcr), (TADR, RTadr) })
                {
                    x.Mov32(RAX, RSI, field);
                    x.MovMem32(RDX, reg, RAX);
                }
                x.MovMem32Imm32(RSI, RStarted, 1);
                SetFlag(x, ODmaActive, RBX, 1);
                x.Lea64(RAX, R15, OGen);
                x.Mov32BaseIndexScale4(RDX, RAX, RBX);
                x.Add32Imm(RDX, 1);
                x.MovMem32BaseIndexScale4(RAX, RBX, RDX);
                // Pump progress held outside BCR: OTC / SIO2 words * 4, DEV9 its byte count.
                x.Mov32(RAX, RSI, RBcr);
                x.MovReg32Reg32(RDX, RAX);
                x.Shr32Imm(RDX, 16);                                      // blocks
                x.And32Imm(RAX, 0xFFFF);                                  // words per block
                x.Cmp32Imm(RBX, 8);
                int notDev9 = x.JnzRel32Placeholder();
                x.Imul32RegReg(RAX, RDX);
                x.Shl32Imm(RAX, 2);                                       // uint: wraps as DecodeDma8Bytes does
                x.MovMem64(RSI, RRemain, RAX);
                int sized = x.JmpRel32Placeholder();
                Here(x, notDev9);
                x.Cmp32Imm(RBX, 6); int otc = x.JeRel32Placeholder();
                x.Cmp32Imm(RBX, 11); int unsized = x.JbRel32Placeholder();
                Here(x, otc);
                x.Imul32RegReg(RAX, RDX);
                x.Shl64Imm(RAX, 2);
                x.MovMem64(RSI, RRemain, RAX);
                Here(x, sized, unsized);
                x.CmpMem32Imm8(RSI, RForce, 0);
                int run = x.JeRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(RDX, RDX);
                iSchedule.Call(x);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, run);
                x.MovReg32Reg32(RCX, RBX);
                iRunAtomic.Call(x);
                Here(x, ret);
                Close();
            }

            // ================= RunChannelAtomic(ECX ch) =================
            iRunAtomic.Place(x);
            {
                // frame: rbx, rsi, 56 -- the budget at [rsp+0x20], the sequence at [rsp+0x28],
                // past the callee's shadow space
                x.Push(RBX); x.Push(RSI); x.SubRspImm32(56);
                x.MovReg32Reg32(RBX, RCX);
                Block(x, RBX, RSI);
                x.Mov64(RAX, RSI, RSeq);
                x.MovMem64(X64Reg.RSP, 0x28, RAX);
                x.MovReg64Imm64(RAX, -1);
                x.MovMem64(X64Reg.RSP, 0x20, RAX);
                x.MovReg32Reg32(RCX, RBX);
                x.Lea64(RDX, X64Reg.RSP, 0x20);
                x.MovReg64Imm64(RAX, (long)HandlerTable);
                x.Mov64BaseIndexScale8(RAX, RAX, RBX);
                x.CallReg(RAX);
                var ret = new List<int>();
                // Still this request, not completing, and not a channel its device wakes: retry.
                x.Cmp32Imm(RBX, 4); ret.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RBX, 7); ret.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RBX, 9); ret.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RBX, 10); ret.Add(x.JeRel32Placeholder());
                TestActive(x, RBX);
                ret.Add(x.JaeRel32Placeholder());
                x.Mov64(RAX, X64Reg.RSP, 0x28);
                x.Cmp64(RAX, RSI, RSeq);
                ret.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RSI, RCompl, 0);
                ret.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(RCX, RBX);
                iAtomic.Call(x);
                Here(x, ret);
                x.AddRspImm32(56); x.Pop(RSI); x.Pop(RBX); x.Ret();
            }

            // ================= ScheduleAtomicResume(ECX ch) =================
            iAtomic.Place(x);
            {
                x.Lea64(RAX, R15, OAtomic);
                x.Movzx32FromMem8BaseIndex(RDX, RAX, RCX);
                x.Test32RegReg(RDX, RDX);
                int already = x.JnzRel32Placeholder();
                x.MovMem8Imm8BaseIndex(RAX, RCX, 1);
                Block(x, RCX, R10);
                x.Mov64(R8, R10, RSeq);
                x.Shl64Imm(R8, 4);
                x.Or64RegReg(R8, RCX);
                x.MovReg32Imm32(RCX, 1);
                x.MovReg32Imm32(RDX, AtomicResumeEventKind);
                x.MovReg64Imm64(RAX, EventQueueNative.PushEntry);
                x.JmpReg(RAX);
                Here(x, already);
                x.Ret();
            }

            // ================= AtomicResumeEvent(RCX state) =================
            iAtomicEvent.Place(x);
            {
                var ret = new List<int>();
                x.MovReg64Reg64(RDX, RCX);
                x.Shr64Imm(RDX, 4);
                x.And32Imm(RCX, 0xF);
                TestActive(x, RCX);
                ret.Add(x.JaeRel32Placeholder());
                Block(x, RCX, R10);
                x.Cmp64(RDX, R10, RSeq);
                ret.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R10, RCompl, 0);
                ret.Add(x.JnzRel32Placeholder());
                SetFlag(x, OAtomic, RCX, 0);
                iRunAtomic.Jump(x);
                Here(x, ret);
                x.Ret();
            }

            // ================= CompleteScheduledEvent(RCX state) =================
            iCompleteEvent.Place(x);
            x.MovReg64Reg64(RDX, RCX);
            x.Shr64Imm(RDX, 4);
            x.And32Imm(RCX, 0xF);
            iCompleteScheduled.Jump(x);

            // ================= QueueDMA(ECX ch, EDX secondBlock) =================
            iQueue.Place(x);
            {
                // frame: rbx, rsi, the request (RSize) + 8, aligned
                int frame = (RSize + 8 + 15) & ~15;
                if ((frame + 16 + 8) % 16 != 0) frame += 8;
                x.Push(RBX); x.Push(RSI); x.SubRspImm32(frame + 32);
                int req = 32;
                var ret = new List<int>();
                x.MovReg32Reg32(RBX, RCX);
                x.Mov32(RAX, R15, OEnable);
                x.Test32Imm(RAX, 1);
                ret.Add(x.JzRel32Placeholder());
                x.Test32RegReg(RDX, RDX);
                int second = x.JnzRel32Placeholder();
                x.Lea32(RCX, RBX, 0);
                x.Shl32Imm(RCX, 2);
                x.MovReg32Imm32(RAX, 8);
                x.Shl32Cl(RAX);
                x.Mov32(RDX, R14, DPCR);
                x.Test32RegReg(RDX, RAX);
                ret.Add(x.JzRel32Placeholder());
                int enabled = x.JmpRel32Placeholder();
                Here(x, second);
                x.Lea32(RCX, RBX, -7);
                x.Shl32Imm(RCX, 2);
                x.MovReg32Imm32(RAX, 8);
                x.Shl32Cl(RAX);
                x.Mov32(RDX, R14, DPCR2);
                x.Test32RegReg(RDX, RAX);
                ret.Add(x.JzRel32Placeholder());
                Here(x, enabled);
                Regs(x, RBX, RSI);
                x.Mov32(RAX, RSI, CHCR);
                x.Test32Imm(RAX, unchecked((int)STR));
                int armed = x.JnzRel32Placeholder();
                SetFlag(x, ODmaActive, RBX, 0);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, armed);
                // the request, on the stack
                x.Xor32RegReg(RDX, RDX);
                for (int o = 0; o < RSize; o += 8) x.MovMem64(X64Reg.RSP, req + o, RDX);
                x.Mov64(RDX, R15, OSeq);
                x.Add64Imm(RDX, 1);
                x.MovMem64(R15, OSeq, RDX);
                x.MovMem64(X64Reg.RSP, req + RSeq, RDX);
                x.MovMem32(X64Reg.RSP, req + RChannel, RBX);
                x.MovMem32(X64Reg.RSP, req + RChcr, RAX);
                foreach ((int reg, int field) in new[] { (MADR, RMadr), (BCR, RBcr), (TADR, RTadr) })
                {
                    x.Mov32(RAX, RSI, reg);
                    x.MovMem32(X64Reg.RSP, req + field, RAX);
                }
                var enqueue = new List<int>();
                var enqueueOnly = new List<int>();
                // SIF (9, 10) behind an active request.
                x.Cmp32Imm(RBX, 9); int notSif = x.JbRel32Placeholder();
                x.Cmp32Imm(RBX, 10); int notSif2 = x.JaRel32Placeholder();
                TestActive(x, RBX);
                int sifIdle = x.JaeRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg64Imm64(RAX, (long)SifResumeCell);
                x.Mov64(RAX, RAX, 0);
                x.CallReg(RAX);
                x.Test32RegReg(RAX, RAX);
                ret.Add(x.JnzRel32Placeholder());                          // the endpoint resumed it
                Block(x, RBX, RAX);
                x.CmpMem32Imm8(RAX, RCompl, 0);
                ret.Add(x.JeRel32Placeholder());                           // not evidence of completion
                enqueueOnly.Add(x.JmpRel32Placeholder());
                Here(x, notSif, notSif2, sifIdle);
                // SPU2 (4, 7): a new arm supersedes whatever the channel holds.
                x.Cmp32Imm(RBX, 4); int spu = x.JeRel32Placeholder();
                x.Cmp32Imm(RBX, 7); int notSpu = x.JnzRel32Placeholder();
                Here(x, spu);
                TestActive(x, RBX);
                int supersede = x.JbRel32Placeholder();
                x.Lea64(RAX, R15, OPendCount);
                x.Mov32BaseIndexScale4(RAX, RAX, RBX);
                x.Test32RegReg(RAX, RAX);
                int nothing = x.JzRel32Placeholder();
                Here(x, supersede);
                x.MovReg32Reg32(RCX, RBX);
                iSupersede.Call(x);
                Here(x, nothing);
                enqueue.Add(x.JmpRel32Placeholder());
                Here(x, notSpu);
                // SIO2 (11, 12) behind an active request: queued only at its completion edge.
                x.Cmp32Imm(RBX, 11); int notSio = x.JbRel32Placeholder();
                TestActive(x, RBX);
                int sioIdle = x.JaeRel32Placeholder();
                Block(x, RBX, RAX);
                x.CmpMem32Imm8(RAX, RCompl, 0);
                ret.Add(x.JeRel32Placeholder());
                enqueueOnly.Add(x.JmpRel32Placeholder());
                Here(x, notSio, sioIdle);
                // A duplicate of the active request or a queued one.
                x.Mov32(R8, X64Reg.RSP, req + RMadr);
                x.Mov32(R9, X64Reg.RSP, req + RBcr);
                x.Mov32(R10, X64Reg.RSP, req + RChcr);
                x.Mov32(R11, X64Reg.RSP, req + RTadr);
                void SameAs(X64Reg block, List<int> dup)
                {
                    var differ = new List<int>();
                    x.Cmp32(R8, block, RMadr); differ.Add(x.JnzRel32Placeholder());
                    x.Cmp32(R9, block, RBcr); differ.Add(x.JnzRel32Placeholder());
                    x.Cmp32(R10, block, RChcr); differ.Add(x.JnzRel32Placeholder());
                    x.Cmp32(R11, block, RTadr); differ.Add(x.JnzRel32Placeholder());
                    dup.Add(x.JmpRel32Placeholder());
                    Here(x, differ);
                }
                TestActive(x, RBX);
                int noActive = x.JaeRel32Placeholder();
                Block(x, RBX, RDX);
                SameAs(RDX, ret);
                Here(x, noActive);
                x.Lea64(RAX, R15, OPendCount);
                x.Mov32BaseIndexScale4(RSI, RAX, RBX);                     // queued count
                x.Xor32RegReg(RCX, RCX);                                   // index
                int dupLoop = x.Position;
                x.Cmp32RegReg(RCX, RSI);
                int dupDone = x.JgeRel32Placeholder();
                x.Lea64(RAX, R15, OPendHead);
                x.Mov32BaseIndexScale4(RDX, RAX, RBX);
                x.Add32RegReg(RDX, RCX);
                x.And32Imm(RDX, Dmac_IOP.PendingCapacity - 1);
                x.MovReg32Reg32(RAX, RBX);
                x.Imul64RegRegImm32(RAX, RAX, Dmac_IOP.PendingCapacity);
                x.Add32RegReg(RDX, RAX);
                x.Imul64RegRegImm32(RDX, RDX, RSize);
                x.Add64RegReg(RDX, R15);
                x.Add64Imm(RDX, OPending);
                SameAs(RDX, ret);
                x.Add32Imm(RCX, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), dupLoop);
                Here(x, dupDone);
                Here(x, enqueue);
                x.MovReg32Reg32(RCX, RBX);
                x.Lea64(RDX, X64Reg.RSP, req);
                iEnqueue.Call(x);
                x.MovReg32Reg32(RCX, RBX);
                iTryStart.Call(x);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, enqueueOnly);
                x.MovReg32Reg32(RCX, RBX);
                x.Lea64(RDX, X64Reg.RSP, req);
                iEnqueue.Call(x);
                Here(x, ret);
                x.AddRspImm32(frame + 32);
                x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= Advance: the pending-start sweep, then the pump =================
            iAdvance.Place(x);
            {
                x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13);
                x.SubRspImm32(64);                                        // 8 + 40 + 64: aligned; budget [rsp+0x20], before 0x28, sequence 0x30
                var ret = new List<int>();
                x.Mov32(RSI, R15, OStartMask);
                x.Test32RegReg(RSI, RSI);
                int noStarts = x.JzRel32Placeholder();
                x.MovMem32Imm32(R15, OStartMask, 0);
                int sweep = x.Position;
                Bsf32(x, RBX, RSI);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.Not32(RAX);
                x.And32RegReg(RSI, RAX);
                x.MovReg32Reg32(RCX, RBX);
                iTryStart.Call(x);
                x.Test32RegReg(RSI, RSI);
                x.PatchRel32(x.JnzRel32Placeholder(), sweep);
                Here(x, noStarts);
                // ---- the pump: the tick's IOP DMA budget shared by the live channels ----
                x.Mov32(RSI, R15, OPumpMask);                              // runnable
                x.Test32RegReg(RSI, RSI);
                ret.Add(x.JzRel32Placeholder());
                x.Test32Imm(RSI, 1 << 3);
                int noCdvd = x.JzRel32Placeholder();
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int>)&CdvdHasData);
                x.CallReg(RAX);
                x.Test32RegReg(RAX, RAX);
                int cdvdReady = x.JnzRel32Placeholder();
                x.And32Imm(RSI, ~(1 << 3));
                Here(x, cdvdReady, noCdvd);
                x.Test32RegReg(RSI, RSI);
                ret.Add(x.JzRel32Placeholder());
                x.MovReg64Imm64(RDI, TickBandwidth);                       // remaining budget
                Popcnt32(x, R12, RSI);                                     // remaining channels
                int pump = x.Position;
                x.Test32RegReg(RSI, RSI);
                ret.Add(x.JzRel32Placeholder());
                Bsf32(x, RBX, RSI);
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(R13, 1);
                x.Shl32Cl(R13);                                            // the channel's bit
                x.MovReg32Reg32(RAX, R13);
                x.Not32(RAX);
                x.And32RegReg(RSI, RAX);
                TestActive(x, RBX);
                int live = x.JbRel32Placeholder();
                int drop = x.Position;
                x.MovReg32Reg32(RAX, R13);
                x.Not32(RAX);
                x.And32(RAX, R15, OPumpMask);
                x.MovMem32(R15, OPumpMask, RAX);
                x.Sub32Imm(R12, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), pump);
                Here(x, live);
                Block(x, RBX, RAX);
                x.CmpMem32Imm8(RAX, RCompl, 0);
                x.PatchRel32(x.JnzRel32Placeholder(), drop);
                x.Test32RegReg(R12, R12);
                ret.Add(x.JleRel32Placeholder());
                // local = ceil(remaining / channels), rounded up to the 4-byte bus.
                x.Xor32RegReg(RAX, RAX);
                x.Test64RegReg(RDI, RDI);
                int zero = x.JzRel32Placeholder();
                x.MovReg64Reg64(RAX, RDI);
                x.MovReg32Reg32(RCX, R12);
                x.Add64RegReg(RAX, RCX);
                x.Add64Imm(RAX, -1);
                x.Xor32RegReg(RDX, RDX);
                x.Idiv64Reg(RCX);                                          // both positive
                x.Add64Imm(RAX, 3);
                x.And64Imm(RAX, ~3);
                Here(x, zero);
                x.MovMem64(X64Reg.RSP, 0x20, RAX);
                x.MovMem64(X64Reg.RSP, 0x28, RAX);                         // before
                Block(x, RBX, RCX);
                x.Mov64(RCX, RCX, RSeq);
                x.MovMem64(X64Reg.RSP, 0x30, RCX);                         // the request's sequence
                x.MovReg32Reg32(RCX, RBX);
                x.Lea64(RDX, X64Reg.RSP, 0x20);
                iPump.Call(x);
                x.Mov64(RAX, X64Reg.RSP, 0x28);
                x.Sub64(RAX, X64Reg.RSP, 0x20);                            // consumed
                x.Lea64(RCX, R15, OCredit);
                x.Xor32RegReg(RDX, RDX);
                x.MovMem64BaseIndexScale8Disp32(RCX, RBX, 0, RDX);
                x.Cmp64RegReg(RAX, RDI);
                int over = x.JaRel32Placeholder();
                x.Sub64RegReg(RDI, RAX);
                int budgeted = x.JmpRel32Placeholder();
                Here(x, over);
                x.Xor32RegReg(RDI, RDI);
                Here(x, budgeted);
                // the request done or replaced: off the pump
                var gone = new List<int>();
                TestActive(x, RBX);
                gone.Add(x.JaeRel32Placeholder());
                Block(x, RBX, RAX);
                x.Mov64(RCX, X64Reg.RSP, 0x30);
                x.Cmp64(RCX, RAX, RSeq);
                gone.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RAX, RCompl, 0);
                int stays = x.JeRel32Placeholder();
                Here(x, gone);
                x.MovReg32Reg32(RAX, R13);
                x.Not32(RAX);
                x.And32(RAX, R15, OPumpMask);
                x.MovMem32(R15, OPumpMask, RAX);
                Here(x, stays);
                x.Sub32Imm(R12, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), pump);
                Here(x, ret);
                x.AddRspImm32(64);
                x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= PumpActiveRequest(ECX ch, RDX budget*) =================
            iPump.Place(x);
            {
                var ret = new List<int>();
                x.CmpMem64Imm8(RDX, 0, 0);
                ret.Add(x.JeRel32Placeholder());
                Regs(x, RCX, RAX);
                x.Mov32(RAX, RAX, CHCR);
                x.Test32Imm(RAX, unchecked((int)STR));
                int mark = x.JzRel32Placeholder();
                Block(x, RCX, RAX);
                x.CmpMem32Imm8(RAX, RForce, 0);
                int run = x.JeRel32Placeholder();
                Here(x, mark);
                x.Xor32RegReg(RDX, RDX);
                iMark.Jump(x);
                Here(x, run);
                x.MovReg64Imm64(RAX, (long)HandlerTable);
                x.Mov64BaseIndexScale8(RAX, RAX, RCX);
                x.JmpReg(RAX);
                Here(x, ret);
                x.Ret();
            }

            // ================= DPCR / DPCR2 =================
            void EmitDpcr(Sub sub, int reg, int first, int last)
            {
                sub.Place(x);
                Open();
                x.MovMem32(R14, reg, RCX);
                x.MovReg32Reg32(RSI, RCX);
                x.MovReg32Imm32(RBX, first);
                int loop = x.Position;
                x.MovReg32Reg32(RCX, RBX);
                x.Sub32Imm(RCX, first);
                x.Shl32Imm(RCX, 2);
                x.MovReg32Imm32(RAX, 8);
                x.Shl32Cl(RAX);
                x.Test32RegReg(RSI, RAX);
                int skip = x.JzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.MovReg32Imm32(RDX, first >= 7 ? 1 : 0);
                iQueue.Call(x);
                Here(x, skip);
                x.Add32Imm(RBX, 1);
                x.Cmp32Imm(RBX, last);
                x.PatchRel32(x.JleRel32Placeholder(), loop);
                Close();
            }
            EmitDpcr(iDpcr, DPCR, 0, 6);
            EmitDpcr(iDpcr2, DPCR2, 7, 12);

            // ================= DICR / DICR2 (ECX value, EDX write mask) =================
            void EmitDicr(Sub sub, int reg, int flags)
            {
                sub.Place(x);
                x.Mov32(RAX, R14, reg);
                x.MovReg32Reg32(R8, RDX);
                x.And32Imm(R8, 0x00FFFFFF);                                // the control bits written
                x.MovReg32Reg32(R9, R8);
                x.Not32(R9);
                x.And32RegReg(RAX, R9);
                x.And32RegReg(R8, RCX);
                x.Or32RegReg(RAX, R8);
                x.And32RegReg(RCX, RDX);
                x.And32Imm(RCX, flags);
                x.Not32(RCX);
                x.And32RegReg(RAX, RCX);                                   // set flag bits written acknowledge
                x.MovMem32(R14, reg, RAX);
                iCheckPlain.Jump(x);
            }
            EmitDicr(iDicr, DICR, 0x7F000000);
            EmitDicr(iDicr2, DICR2, 0x3F000000);

            // ================= DMACEN / DMACINTEN =================
            iEnable.Place(x);
            {
                Open();
                x.Mov32(RSI, R15, OEnable);                                // was enabled
                x.MovMem32(R15, OEnable, RCX);
                x.MovMem32(R14, DMACEN, RCX);
                var ret = new List<int>();
                x.Test32Imm(RSI, 1); ret.Add(x.JnzRel32Placeholder());
                x.Test32Imm(RCX, 1); ret.Add(x.JzRel32Placeholder());
                x.Xor32RegReg(RBX, RBX);
                int loop = x.Position;
                TestActive(x, RBX);
                int skip = x.JbRel32Placeholder();
                x.Lea64(RAX, R15, OPendCount);
                x.Mov32BaseIndexScale4(RAX, RAX, RBX);
                x.Test32RegReg(RAX, RAX);
                int skip2 = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(RDX, RDX);
                x.Cmp32Imm(RBX, 7);
                int first = x.JbRel32Placeholder();
                x.MovReg32Imm32(RDX, 1);
                Here(x, first);
                iQueue.Call(x);
                Here(x, skip, skip2);
                x.Add32Imm(RBX, 1);
                x.Cmp32Imm(RBX, Dmac_IOP.Channels);
                x.PatchRel32(x.JbRel32Placeholder(), loop);
                Here(x, ret);
                Close();
            }
            iInten.Place(x);
            x.MovMem32(R15, OInten, RCX);
            x.MovMem32(R14, DMACINTEN, RCX);
            iCheckPlain.Jump(x);

            // ================= SignalSifTagInterrupt(ECX ch) =================
            iSifTag.Place(x);
            {
                x.Lea32(RCX, RCX, -7);
                x.Cmp32Imm(RCX, 2); int ok = x.JeRel32Placeholder();
                x.Cmp32Imm(RCX, 3); int ok2 = x.JeRel32Placeholder();
                x.Ret();
                Here(x, ok, ok2);
                x.MovReg32Imm32(RAX, 0x01000000);
                x.Shl32Cl(RAX);
                x.Or32(RAX, R14, DICR2);
                x.MovMem32(R14, DICR2, RAX);
                x.MovReg32Imm32(RDX, 1);
                iCheck.Jump(x);
            }

            // ================= the emitted channel handlers (ECX ch, RDX budget*) =================
            var handlerEntries = new Dictionary<int, int>();
            // MDEC_IN (0), GPU (2): not device-emulated -- ScheduleComplete(ch, -1).
            int hComplete = x.Position;
            {
                x.Push(R14); x.Push(R15); x.SubRspImm32(40);
                x.MovReg64Imm64(R15, (long)Dmac_IOP.S);
                x.MovReg64Imm64(R14, hwRegs);
                x.MovReg32Imm32(RDX, -1);
                iSchedule.Call(x);
                x.AddRspImm32(40); x.Pop(R15); x.Pop(R14);
                x.Ret();
            }
            handlerEntries[0] = hComplete;
            handlerEntries[2] = hComplete;
            // PIO (5): four bytes of budget, MarkRequestComplete(ch, 0).
            int hPio = x.Position;
            {
                x.Mov64(RAX, RDX, 0);
                x.Cmp64Imm(RAX, 4);
                int big = x.JaRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                int set = x.JmpRel32Placeholder();
                Here(x, big);
                x.Add64Imm(RAX, -4);
                Here(x, set);
                x.MovMem64(RDX, 0, RAX);
                x.Push(R14); x.Push(R15); x.SubRspImm32(40);
                x.MovReg64Imm64(R15, (long)Dmac_IOP.S);
                x.MovReg64Imm64(R14, hwRegs);
                x.Xor32RegReg(RDX, RDX);
                iMark.Call(x);
                x.AddRspImm32(40); x.Pop(R15); x.Pop(R14);
                x.Ret();
            }
            handlerEntries[5] = hPio;
            // MDEC_OUT (1): the destination zero-filled (wrapped in IOP RAM), its code
            // invalidated, MADR / BCR moved on; ScheduleComplete(1, -1).
            int hZero = x.Position;
            {
                x.Push(R14); x.Push(R15); x.Push(RBX); x.Push(RSI); x.Push(RDI); x.SubRspImm32(32);
                x.MovReg64Imm64(R15, (long)Dmac_IOP.S);
                x.MovReg64Imm64(R14, hwRegs);
                x.Mov32(RAX, R14, 0x090 + BCR);
                x.MovReg32Reg32(RDX, RAX);
                x.Shr32Imm(RDX, 16);
                x.And32Imm(RAX, 0xFFFF);
                x.Imul32RegReg(RAX, RDX);                                  // words
                x.Test32RegReg(RAX, RAX);
                int noWords = x.JzRel32Placeholder();
                x.MovReg32Reg32(RBX, RAX);
                x.Shl32Imm(RBX, 2);                                        // bytes
                x.Mov32(RSI, R14, 0x090 + MADR);
                x.And32Imm(RSI, 0x001FFFFF);                               // write base
                x.MovReg64Imm64(R8, (long)NativeHelpers.IopRamPtr);
                x.MovReg32Reg32(RCX, RSI);
                x.MovReg32Reg32(RDX, RBX);
                int zl = x.Position;
                x.Test32RegReg(RDX, RDX);
                int zDone = x.JzRel32Placeholder();
                x.MovReg32Reg32(RAX, RCX);
                x.Add64RegReg(RAX, R8);
                x.MovMem32Imm32(RAX, 0, 0);
                x.Add32Imm(RCX, 4);
                x.And32Imm(RCX, 0x001FFFFF);
                x.Sub32Imm(RDX, 4);
                x.PatchRel32(x.JmpRel32Placeholder(), zl);
                Here(x, zDone);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Reg32(RDX, RBX); x.MovReg32Reg32(RCX, RSI); x.Add64RegReg(RCX, R8); }, write: true);
                x.MovReg32Reg32(RCX, RSI);
                x.MovReg32Reg32(RDX, RBX);
                x.MovReg64Imm64(RAX, IopInvalidateNative.Entry);
                x.CallReg(RAX);
                x.Mov32(RAX, R14, 0x090 + MADR);
                x.Add32RegReg(RAX, RBX);
                x.And32Imm(RAX, 0x001FFFFF);
                x.MovMem32(R14, 0x090 + MADR, RAX);
                // RetireBcrWords(words)
                x.Shr32Imm(RBX, 2);
                x.Mov32(RAX, R14, 0x090 + BCR);
                x.MovReg32Reg32(RCX, RAX);
                x.And32Imm(RCX, 0xFFFF);                                   // block words
                x.Shr32Imm(RAX, 16);                                       // blocks
                var zeroBcr = new List<int>();
                x.Test32RegReg(RCX, RCX); zeroBcr.Add(x.JzRel32Placeholder());
                x.Test32RegReg(RAX, RAX); zeroBcr.Add(x.JzRel32Placeholder());
                x.Imul64RegReg(RAX, RCX);                                  // total (64-bit)
                x.Cmp64RegReg(RAX, RBX);
                zeroBcr.Add(x.JbeRel32Placeholder());
                x.Sub64RegReg(RAX, RBX);
                x.Add64RegReg(RAX, RCX);
                x.Add64Imm(RAX, -1);
                x.Xor32RegReg(RDX, RDX);
                x.Idiv64Reg(RCX);                                          // new blocks (both positive)
                x.Shl32Imm(RAX, 16);
                x.Or32RegReg(RAX, RCX);
                x.MovMem32(R14, 0x090 + BCR, RAX);
                int bcrDone = x.JmpRel32Placeholder();
                Here(x, zeroBcr);
                x.MovMem32Imm32(R14, 0x090 + BCR, 0);
                Here(x, bcrDone, noWords);
                x.MovReg32Imm32(RCX, 1);
                x.MovReg32Imm32(RDX, -1);
                iSchedule.Call(x);
                x.AddRspImm32(32); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX); x.Pop(R15); x.Pop(R14);
                x.Ret();
            }
            handlerEntries[1] = hZero;
            // OTC (6): the ordering table cleared downward from MADR, as far as the budget goes;
            // complete at the end (or when CHCR is not the OTC form).
            int hOtc = x.Position;
            {
                x.Push(R14); x.Push(R15); x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.SubRspImm32(40);
                x.MovReg64Imm64(R15, (long)Dmac_IOP.S);
                x.MovReg64Imm64(R14, hwRegs);
                x.MovReg64Reg64(R12, RDX);                                 // budget*
                var complete = new List<int>();
                var ret = new List<int>();
                x.CmpMem32Imm32(R14, 0x0E0 + CHCR, 0x11000002);
                complete.Add(x.JnzRel32Placeholder());
                x.MovReg32Imm32(RCX, 6);
                Block(x, RCX, RDI);                                        // the request
                x.Mov64(RBX, RDI, RRemain);
                x.Shr64Imm(RBX, 2);                                        // remaining words
                x.Mov64(RAX, R12, 0);
                x.Shr64Imm(RAX, 2);
                x.Cmp64RegReg(RAX, RBX);
                x.Cmovb64RegReg(RBX, RAX);                                 // chunk words (budget, remaining)
                x.MovReg32Imm32(RAX, -1);
                x.Cmp64RegReg(RBX, RAX);
                x.Cmova32RegReg(RBX, RAX);
                x.Test64RegReg(RBX, RBX);
                int some = x.JnzRel32Placeholder();
                x.CmpMem64Imm8(RDI, RRemain, 3);                           // remainingWords == 0 -> done
                complete.Add(x.JbeRel32Placeholder());
                ret.Add(x.JmpRel32Placeholder());
                Here(x, some);
                x.Mov64(R10, RDI, RRemain);
                x.Shr64Imm(R10, 2);                                        // remaining words
                x.Mov32(RSI, R14, 0x0E0 + MADR);                           // madr
                x.MovReg64Imm64(R8, (long)NativeHelpers.IopRamPtr);
                x.Xor32RegReg(RCX, RCX);                                   // i
                int loop = x.Position;
                x.Cmp32RegReg(RCX, RBX);
                int filled = x.JaeRel32Placeholder();
                x.MovReg64Reg64(RAX, R10);
                x.Sub64RegReg(RAX, RCX);
                x.Cmp64Imm(RAX, 1);
                int link = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RDX, 0x00FFFFFF);
                int have = x.JmpRel32Placeholder();
                Here(x, link);
                x.Lea32(RDX, RSI, -4);
                x.And32Imm(RDX, 0x001FFFFF);
                Here(x, have);
                x.MovReg32Reg32(RAX, RSI);
                x.And32Imm(RAX, 0x001FFFFC);
                x.Add64RegReg(RAX, R8);
                x.MovMem32(RAX, 0, RDX);
                x.Lea32(RSI, RSI, -4);
                x.And32Imm(RSI, 0x001FFFFF);
                x.Add32Imm(RCX, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), loop);
                Here(x, filled);
                PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Reg32(RDX, RBX); x.Shl32Imm(RDX, 2); x.Lea32(RCX, RSI, 4); x.And32Imm(RCX, 0x001FFFFF); x.Add64RegReg(RCX, R8); }, write: true);
                // InvalidateIopRange(lowest = madr + 4, bytes)
                x.Lea32(RCX, RSI, 4);
                x.And32Imm(RCX, 0x001FFFFF);
                x.MovReg32Reg32(RDX, RBX);
                x.Shl32Imm(RDX, 2);
                x.MovReg64Imm64(RAX, IopInvalidateNative.Entry);
                x.CallReg(RAX);
                x.MovMem32(R14, 0x0E0 + MADR, RSI);
                x.Shl64Imm(RBX, 2);                                        // bytes
                x.Mov64(RAX, RDI, RRemain);
                x.Sub64RegReg(RAX, RBX);
                x.MovMem64(RDI, RRemain, RAX);
                // WriteRemainingBcr
                x.Add64Imm(RAX, 3);
                x.Shr64Imm(RAX, 2);                                        // remaining words
                x.Test64RegReg(RAX, RAX);
                int bcrZero = x.JzRel32Placeholder();
                x.Cmp64Imm(RAX, 0xFFFF);
                int big = x.JaRel32Placeholder();
                x.Or32Imm(RAX, 1 << 16);
                x.MovMem32(R14, 0x0E0 + BCR, RAX);
                int bcrSet = x.JmpRel32Placeholder();
                Here(x, big);
                x.Add64Imm(RAX, 0xFFFF - 1);
                x.MovReg32Imm32(RCX, 0xFFFF);
                x.Xor32RegReg(RDX, RDX);
                x.Idiv64Reg(RCX);
                x.MovReg32Imm32(RCX, 0xFFFF);
                x.Cmp64RegReg(RAX, RCX);
                x.Cmova32RegReg(RAX, RCX);
                x.Shl32Imm(RAX, 16);
                x.Or32Imm(RAX, 0xFFFF);
                x.MovMem32(R14, 0x0E0 + BCR, RAX);
                int bcrSet2 = x.JmpRel32Placeholder();
                Here(x, bcrZero);
                x.MovMem32Imm32(R14, 0x0E0 + BCR, 0);
                Here(x, bcrSet, bcrSet2);
                x.Mov64(RAX, R12, 0);
                x.Sub64RegReg(RAX, RBX);
                x.MovMem64(R12, 0, RAX);
                x.CmpMem64Imm8(RDI, RRemain, 0);
                ret.Add(x.JnzRel32Placeholder());
                Here(x, complete);
                x.MovReg32Imm32(RCX, 6);
                x.Xor32RegReg(RDX, RDX);
                iMark.Call(x);
                Here(x, ret);
                x.AddRspImm32(40); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX); x.Pop(R15); x.Pop(R14);
                x.Ret();
            }
            handlerEntries[6] = hOtc;

            // ---- the managed device stub ----
            int hManaged = x.Position;
            x.SubRspImm32(40);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int, ulong*, void>)&ManagedHandler);
            x.CallReg(RAX);
            x.AddRspImm32(40);
            x.Ret();

            foreach (Sub s in new[] { iCheck, iDicrFlag, iCompleteActive, iCompleteScheduled, iStartNext, iMark, iSchedule,
                iClearStopped, iSupersede, iWriteChcr, iQueue, iEnqueue, iTryStart, iStart, iRunAtomic, iAtomic, iAtomicEvent,
                iCompleteEvent, iAdvance, iPump, iDpcr, iDpcr2, iDicr, iDicr2, iEnable, iInten, iSifTag, iClearActive, iCheckPlain })
                s.Patch(x);

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            var labels = new List<string>(entries.Keys);
            var offsets = new List<int>(entries.Values);
            JITx86ExecutableMemory.NameRegionLabels(code, "IOP DMAC", labels.ToArray(), offsets.ToArray());
            long b = (long)code;
            WriteChcr = (delegate* unmanaged<int, uint, void>)(b + entries["WriteChcr"]);
            Queue = (delegate* unmanaged<int, int, void>)(b + entries["Queue"]);
            MarkComplete = (delegate* unmanaged<int, int, void>)(b + entries["MarkComplete"]);
            ScheduleComplete = (delegate* unmanaged<int, int, void>)(b + entries["ScheduleComplete"]);
            WriteDpcr = (delegate* unmanaged<uint, void>)(b + entries["WriteDpcr"]);
            WriteDpcr2 = (delegate* unmanaged<uint, void>)(b + entries["WriteDpcr2"]);
            WriteDicr = (delegate* unmanaged<uint, uint, void>)(b + entries["WriteDicr"]);
            WriteDicr2 = (delegate* unmanaged<uint, uint, void>)(b + entries["WriteDicr2"]);
            WriteDmacEnable = (delegate* unmanaged<uint, void>)(b + entries["WriteDmacEnable"]);
            WriteDmacInten = (delegate* unmanaged<uint, void>)(b + entries["WriteDmacInten"]);
            Advance = (delegate* unmanaged<void>)(b + entries["Advance"]);
            SignalSifTag = (delegate* unmanaged<int, void>)(b + entries["SignalSifTag"]);
            CheckIrq = (delegate* unmanaged<void>)(b + entries["CheckIrq"]);
            QueueEntry = b + entries["Queue"];
            MarkCompleteEntry = b + entries["MarkComplete"];
            ScheduleCompleteEntry = b + entries["ScheduleComplete"];
            SignalSifTagEntry = b + entries["SignalSifTag"];
            CompleteEventEntry = b + entries["CompleteEvent"];
            StoreCells[0] = b + entries["WriteChcr"];
            StoreCells[1] = b + entries["WriteDpcr"];
            StoreCells[2] = b + entries["WriteDpcr2"];
            StoreCells[3] = b + entries["WriteDmacEnable"];
            StoreCells[4] = b + entries["WriteDmacInten"];
            AtomicEventEntry = b + entries["AtomicEvent"];
            for (int ch = 0; ch < Dmac_IOP.Channels; ch++)
                HandlerTable[ch] = handlerEntries.TryGetValue(ch, out int h) ? b + h : b + hManaged;
            EventQueueNative.RegisterKind(CompleteEventKind, b + entries["CompleteEvent"]);
            EventQueueNative.RegisterKind(AtomicResumeEventKind, b + entries["AtomicEvent"]);
        }
    }
}
