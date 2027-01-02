using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The EE's 32-bit hardware-register store (the emitted blocks' and the TLB slow path's
    //  NativeEeHwStore32 target), with the SPR DMA kick run natively.
    //
    //  A store that starts DMA8 (fromSPR) or DMA9 (toSPR) in normal mode, on an idle
    //  channel, between EE RAM and the scratchpad without wrapping either, is the whole
    //  managed transaction in a few instructions -- what HW_Write_EE -> Dmac.QueueDMA ->
    //  StartRequest -> Spr.DmaFromSpr / DmaToSpr -> CompleteDMA -> CompleteChannel ->
    //  CheckInterrupt leave behind: CHCR written, the copy (fromSPR invalidates compiled EE
    //  code through the same copier), MADR/SADR advanced, QWC 0, STR clear, the D_STAT bit,
    //  CPCOND0 and the DMAC interrupt line, and the channel's DMAC flags at rest.
    //
    //  Everything else -- another register, a channel already running or queued, chain or
    //  interleave mode, QWC 0, a VU window, the MFIFO ring, fromSPR stall control, a busy
    //  MFIFO drain channel, delayed completion, a DMA watch, VU1 on its own thread (the
    //  interrupt line is then shared under a lock) -- is decided before the first write and
    //  goes to the managed thunk with the arguments untouched.
    //
    //  The routine is built once, at JITx86's static init (the store tables capture its
    //  address), and reads every address through Ctx; until Install fills it every store is
    //  the managed one.
    // ======================================================================================
    internal static unsafe class SprKickX86
    {
        private const int CReady = 0, CHwRegs = 8, CGpr = 16, CCpr = 24, CEeRun = 32, CDmaActive = 40,
            CTerminalRetired = 48, CAtomicResume = 56, CByteCredit = 64, CScheduledCompletion = 72,
            CEeRam = 80, CEeSpr = 88, CCodeCache = 96, CCopy = 104, CCopyToEe = 112, CWatch = 120,
            CScheduler = 128, CDmac = 136;

        internal static readonly long* Ctx = (long*)NativeMemory.AllocZeroed(256);

        // DmacRuntimeState offsets.
        private const int DActive = 0x00, DMfifoDrain = 0x50, DEnable = 0x54, DPendingCount = 0xB0;
        // EE RuntimeState offsets.
        private const int EePendingInterrupt = 0x00, EeInterruptExecCount = 0x48;

        private const int Frame = 112;
        private const int SRcx = 48, SRdx = 56, SR8 = 64, SBytes = 72, SPhys = 80, SSpr = 88;

        private static GCHandle hwRegsPin;

        // RAM.HW_REGS, pinned for the process (emitted code addresses it directly).
        internal static long HwRegsAddress
        {
            get
            {
                if (!hwRegsPin.IsAllocated)
                    hwRegsPin = GCHandle.Alloc(PX86.PS2Emulator.Memory.RAM.HW_REGS, GCHandleType.Pinned);
                return (long)hwRegsPin.AddrOfPinnedObject();
            }
        }

        // Fills the context from the live machine; a missing piece leaves every store managed.
        internal static void Install(Dmac dmac, EE.EE ee)
        {
            Ctx[CReady / 8] = 0;
            if (dmac == null || ee == null || ee.CPrPtr == null || ee.GPrPtr == null || ee.runState == null ||
                ee.EE_RAM_JitCache == null || X86.NativeHelpers.CopyRoutine == 0 || X86.NativeHelpers.CopyToEeRoutine == 0)
                return;
            Ctx[CHwRegs / 8] = HwRegsAddress;
            Ctx[CGpr / 8] = (long)ee.GPrPtr;
            Ctx[CCpr / 8] = (long)ee.CPrPtr;
            Ctx[CEeRun / 8] = (long)ee.runState;
            dmac.PublishChannelFlags(out byte* active, out byte* retired, out byte* atomicResume,
                out ulong* credit, out byte* scheduled);
            Ctx[CDmaActive / 8] = (long)active;
            Ctx[CTerminalRetired / 8] = (long)retired;
            Ctx[CAtomicResume / 8] = (long)atomicResume;
            Ctx[CByteCredit / 8] = (long)credit;
            Ctx[CScheduledCompletion / 8] = (long)scheduled;
            Ctx[CEeRam / 8] = (long)X86.NativeHelpers.EeRamPtr;
            Ctx[CEeSpr / 8] = (long)X86.NativeHelpers.EeScratchpadPtr;
            Ctx[CCodeCache / 8] = (long)ee.EE_RAM_JitCache;
            Ctx[CCopy / 8] = X86.NativeHelpers.CopyRoutine;
            Ctx[CCopyToEe / 8] = X86.NativeHelpers.CopyToEeRoutine;
            Ctx[CWatch / 8] = (long)DmaTrace.NativeActive;
            Ctx[CScheduler / 8] = (long)Vif.SchedulerNative;
            Ctx[CDmac / 8] = (long)Dmac.Native;
            Ctx[CReady / 8] = 1;
        }

        // int Store32(Register128* g, uint address, int rt): the managed thunk's contract.
        // The EE DMAC's registers are the native DMAC's: CHCR (start/stop), MADR/QWC/TADR/
        // ASR0/ASR1/SADR, D_CTRL, D_STAT, D_PCR, D_SQWC/RBSR/RBOR/STADR, D_ENABLEW. Any other
        // register is its device's (the managed store, with the arguments it was given).
        // valueShift: log2 of the register file's stride -- 4 for the GPRs (SW), 2 for the
        // FPRs (SWC1, with RCX = the FPR bank and R8 = ft).
        internal static IntPtr BuildStore32(IntPtr managed, int valueShift = 4)
        {
            IntcNative.Build();
            DmacNative.Build();
            var x = new X64Emitter();
            var toManaged = new System.Collections.Generic.List<int>();
            var stored = new System.Collections.Generic.List<int>();
            var plainStore = new System.Collections.Generic.List<int>();
            long hw = HwRegsAddress;

            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, 0xFFFF);                                        // the register's offset
            x.MovReg32Reg32(R9, R8);
            x.Shl64Imm(R9, (byte)valueShift);
            x.Mov32BaseIndex(R9, RCX, R9);                                  // the value: GPr[rt].u32 / FPr[ft].u32
            x.MovReg64Imm64(R10, hw);

            // ---- a channel's registers (0x8000-0xD4FF) ----
            x.Cmp32Imm(RAX, 0x8000);
            int notChannel = x.JbRel32Placeholder();
            x.Cmp32Imm(RAX, 0xD500);
            int notChannel2 = x.JaeRel32Placeholder();
            var clobbered = new System.Collections.Generic.List<int>();
            x.MovMem64(X64Reg.RSP, 8, RCX);
            x.MovMem64(X64Reg.RSP, 16, RDX);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 10);
            x.MovReg64Imm64(R11, (long)ChannelOfBlock);
            x.Movzx32FromMem8BaseIndex(RCX, R11, RCX);                     // the channel (0xFF none)
            x.Cmp32Imm(RCX, 0xFF); clobbered.Add(x.JeRel32Placeholder());
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0x3FF);
            x.Test32RegReg(RDX, RDX);
            int notChcr = x.JnzRel32Placeholder();
            // CHCR: the DMAC's start/stop.
            x.MovReg32Reg32(RDX, R9);
            x.SubRspImm32(40);
            x.MovReg64Imm64(RAX, (long)DmacNative.WriteChcr);
            x.CallReg(RAX);
            x.AddRspImm32(40);
            stored.Add(x.JmpRel32Placeholder());
            Here(x, notChcr);
            x.Cmp32Imm(RDX, 0x80);
            int notSadr = x.JnzRel32Placeholder();
            x.And32Imm(R9, 0x3FF0);                                         // SADR
            plainStore.Add(x.JmpRel32Placeholder());
            Here(x, notSadr);
            foreach (int reg in new[] { 0x10, 0x20, 0x30, 0x40, 0x50 })
            {
                x.Cmp32Imm(RDX, reg);
                plainStore.Add(x.JeRel32Placeholder());
            }
            clobbered.Add(x.JmpRel32Placeholder());

            // ---- the DMAC's control registers ----
            Here(x, notChannel, notChannel2);
            void Control(int offset, long entry)
            {
                x.Cmp32Imm(RAX, offset);
                int no = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, R9);
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, entry);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                stored.Add(x.JmpRel32Placeholder());
                Here(x, no);
            }
            Control(0xE000, (long)DmacNative.WriteCtrl);
            Control(0xE010, (long)DmacNative.WriteStat);
            Control(0xE100, (long)DmacNative.WriteStat);
            Control(0xE020, (long)DmacNative.WritePcr);
            Control(0xF590, (long)DmacNative.WriteEnable);
            x.Cmp32Imm(RAX, 0xF520);
            stored.Add(x.JeRel32Placeholder());                              // read-only
            foreach (int reg in new[] { 0xE030, 0xE040, 0xE050, 0xE060, 0xF500, 0xF510 })
            {
                x.Cmp32Imm(RAX, reg);
                plainStore.Add(x.JeRel32Placeholder());
            }
            toManaged.Add(x.JmpRel32Placeholder());

            // A register stored as written.
            Here(x, plainStore);
            x.MovMem32BaseIndex(R10, RAX, R9);
            Here(x, stored);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            // ---- the managed store, with the arguments it was given ----
            Here(x, clobbered);
            x.Mov64(RCX, X64Reg.RSP, 8);
            x.Mov64(RDX, X64Reg.RSP, 16);
            Here(x, toManaged);
            x.MovReg64Imm64(RAX, managed.ToInt64());
            x.JmpReg(RAX);

            IntPtr code = JITx86ExecutableMemory.Allocate(x, x.Code.Count);
            JITx86ExecutableMemory.NameRegionLabels(code, valueShift == 4 ? "EE HW store32" : "EE HW store32 COP1", new[] { "store32" }, new[] { 0 });
            return code;
        }

        // The channel of each 1 KB block of the register window (offset >> 10), 0xFF none.
        private static readonly byte* ChannelOfBlock = InitChannelOfBlock();
        private static byte* InitChannelOfBlock()
        {
            byte* t = (byte*)NativeMemory.Alloc(64);
            for (int i = 0; i < 64; i++) t[i] = 0xFF;
            int[] bases = { 0x8000, 0x9000, 0xA000, 0xB000, 0xB400, 0xC000, 0xC400, 0xC800, 0xD000, 0xD400 };
            for (int ch = 0; ch < 10; ch++) t[bases[ch] >> 10] = (byte)ch;
            return t;
        }

        private static void Here(X64Emitter x, System.Collections.Generic.List<int> jumps)
        {
            foreach (int j in jumps) x.PatchRel32(j, x.Position);
            jumps.Clear();
        }

        private static void Here(X64Emitter x, params int[] jumps)
        {
            foreach (int j in jumps) x.PatchRel32(j, x.Position);
        }

        // RCX = 8 (fromSPR) or 9 (toSPR), from ESI = 0xD000 / 0xD400.
        private static void EmitChannel(X64Emitter x)
        {
            x.MovReg32Reg32(RCX, RSI);
            x.Shr32Imm(RCX, 10);
            x.And32Imm(RCX, 1);
            x.Add32Imm(RCX, 8);
        }
    }
}
