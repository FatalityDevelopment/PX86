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
                ee.ICacheRAMPtr == null || X86.NativeHelpers.CopyRoutine == 0 || X86.NativeHelpers.CopyToEeRoutine == 0)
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
            Ctx[CCodeCache / 8] = (long)ee.ICacheRAMPtr;
            Ctx[CCopy / 8] = X86.NativeHelpers.CopyRoutine;
            Ctx[CCopyToEe / 8] = X86.NativeHelpers.CopyToEeRoutine;
            Ctx[CWatch / 8] = (long)DmaTrace.NativeActive;
            Ctx[CScheduler / 8] = (long)Vif.SchedulerNative;
            Ctx[CDmac / 8] = (long)Dmac.Native;
            Ctx[CReady / 8] = 1;
        }

        // int Store32(Register128* g, uint address, int rt): the managed thunk's contract.
        internal static IntPtr BuildStore32(IntPtr managed)
        {
            var x = new X64Emitter();
            var toManaged = new System.Collections.Generic.List<int>();     // with the frame
            var toManagedBare = new System.Collections.Generic.List<int>(); // before it

            // Only the two SPR CHCRs (the address's low half, as HW_Write_EE decodes it).
            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, 0xFBFF);
            x.Cmp32Imm(RAX, 0xD000);
            toManagedBare.Add(x.JnzRel32Placeholder());
            x.MovReg64Imm64(R9, (long)Ctx);
            x.CmpMem32Imm8(R9, CReady, 0);
            toManagedBare.Add(x.JzRel32Placeholder());

            // A described prologue, so stack walks (the sampler's included) unwind through it.
            foreach (X64Reg saved in new[] { RBX, RSI, RDI, R12, R13 })
            {
                x.Push(saved);
                x.RecordUnwindPush(saved);
            }
            x.SubRspImm32(Frame);
            x.RecordUnwindStackAllocation(Frame);
            x.MovMem64(X64Reg.RSP, SRcx, RCX);
            x.MovMem64(X64Reg.RSP, SRdx, RDX);
            x.MovMem64(X64Reg.RSP, SR8, R8);
            x.MovReg64Reg64(RDI, R9);                                       // RDI = Ctx
            x.Mov64(RBX, RDI, CHwRegs);                                     // RBX = HW_REGS
            x.MovReg32Reg32(RSI, RDX);
            x.And32Imm(RSI, 0xFFFF);                                        // ESI = 0xD000 / 0xD400
            x.MovReg64Reg64(R13, RBX);
            x.Add64RegReg(R13, RSI);                                        // R13 = the channel's registers
            // R12D = the value: GPr[rt].u32 (what HW_Write_EE reads).
            x.Mov64(RAX, RDI, CGpr);
            x.MovReg32Reg32(RCX, R8);
            x.Shl32Imm(RCX, 4);
            x.Add64RegReg(RAX, RCX);
            x.Mov32(R12, RAX, 0);

            // ---- the store starts the channel in normal mode ----
            x.Mov32(RAX, R13, 0x00);
            x.Test32Imm(RAX, 0x100);
            toManaged.Add(x.JnzRel32Placeholder());                         // already started
            x.MovReg32Reg32(RAX, R12);
            x.Test32Imm(RAX, 0x100);
            toManaged.Add(x.JzRel32Placeholder());                          // not a start
            x.Test32Imm(RAX, 0x0C);
            toManaged.Add(x.JnzRel32Placeholder());                         // chain / interleave

            // ---- the DMAC enabled, the channel idle, nothing that changes the transaction ----
            x.Mov64(R9, RDI, CDmac);
            x.Mov32(RAX, R9, DEnable);
            x.Test32Imm(RAX, 0x10000);
            toManaged.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBX, 0xE000);
            x.Test32Imm(RAX, 1);
            toManaged.Add(x.JzRel32Placeholder());
            EmitChannel(x);                                                 // RCX = 8 / 9
            x.Mov64BaseIndexScale8(RAX, R9, RCX);
            x.Test64RegReg(RAX, RAX);
            toManaged.Add(x.JnzRel32Placeholder());
            x.Mov32BaseIndexScale4Disp32(RAX, R9, RCX, DPendingCount);
            x.Cmp32Imm(RAX, 0);
            toManaged.Add(x.JnzRel32Placeholder());
            x.Mov64(RAX, RDI, CScheduler);
            x.CmpMem32Imm8(RAX, 12, 0);                                     // VU1 on its thread
            toManaged.Add(x.JnzRel32Placeholder());
            x.Mov64(RAX, RDI, CWatch);
            x.CmpMem32Imm8(RAX, 0, 0);
            toManaged.Add(x.JnzRel32Placeholder());
            x.Mov64(RAX, RDI, CScheduledCompletion);
            x.Add64RegReg(RAX, RCX);
            x.CmpMem8Imm8(RAX, 0, 0);
            toManaged.Add(x.JnzRel32Placeholder());

            // ---- EE RAM <-> scratchpad, neither wrapping ----
            x.Mov32(R10, R13, 0x20);                                        // QWC
            x.Cmp32Imm(R10, 0);
            toManaged.Add(x.JzRel32Placeholder());
            x.Mov32(R11, R13, 0x10);                                        // MADR
            x.MovReg32Reg32(RAX, R11);
            x.And32Imm(RAX, 0x70000000);
            x.Cmp32Imm(RAX, 0x70000000);
            toManaged.Add(x.JzRel32Placeholder());                          // the scratchpad
            x.And32Imm(R11, 0x1FFFFFF0);
            x.Cmp32Imm(R11, 0x02000000);
            toManaged.Add(x.JaeRel32Placeholder());                         // VU windows, I/O
            x.Shl32Imm(R10, 4);                                             // bytes
            x.MovReg32Reg32(RAX, R11);
            x.Add32RegReg(RAX, R10);
            x.Cmp32Imm(RAX, 0x02000000);
            toManaged.Add(x.JaRel32Placeholder());
            x.Mov32(RDX, R13, 0x80);                                        // SADR
            x.And32Imm(RDX, 0x3FF0);
            x.MovReg32Reg32(RAX, RDX);
            x.Add32RegReg(RAX, R10);
            x.Cmp32Imm(RAX, 0x4000);
            toManaged.Add(x.JaRel32Placeholder());

            // ---- fromSPR: no stall control, not into the MFIFO ring, the drain channel idle ----
            x.Cmp32Imm(RSI, 0xD000);
            int notFrom = x.JnzRel32Placeholder();
            x.Mov32(RAX, RBX, 0xE000);
            x.Shr32Imm(RAX, 4);
            x.And32Imm(RAX, 3);
            x.Cmp32Imm(RAX, 2);
            toManaged.Add(x.JzRel32Placeholder());
            x.Mov32(RAX, RBX, 0xE040);                                      // RBSR
            x.Cmp32Imm(RAX, 0);
            int noRing = x.JzRel32Placeholder();
            x.Mov32(R8, RBX, 0xE050);                                       // RBOR
            x.And32Imm(R8, 0x1FFFFFF0);
            x.Cmp32RegReg(R11, R8);
            int belowRing = x.JbRel32Placeholder();
            x.Add32RegReg(RAX, R8);
            x.Add32Imm(RAX, 16);
            x.Cmp32RegReg(R11, RAX);
            toManaged.Add(x.JbRel32Placeholder());                          // inside the ring
            x.PatchRel32(noRing, x.Position);
            x.PatchRel32(belowRing, x.Position);
            x.Mov32(RAX, R9, DMfifoDrain);
            x.Cmp32Imm(RAX, 1);
            int drainChannel = x.JzRel32Placeholder();
            x.Cmp32Imm(RAX, 2);
            int noDrain = x.JnzRel32Placeholder();
            x.PatchRel32(drainChannel, x.Position);
            x.Mov64BaseIndexScale8(RAX, R9, RAX);
            x.Test64RegReg(RAX, RAX);
            toManaged.Add(x.JnzRel32Placeholder());                         // ResumeMfifoDrain would run it
            x.PatchRel32(noDrain, x.Position);
            x.PatchRel32(notFrom, x.Position);

            // ================= taken: nothing below falls back =================
            x.MovMem32(X64Reg.RSP, SBytes, R10);
            x.MovMem32(X64Reg.RSP, SPhys, R11);
            x.MovMem32(X64Reg.RSP, SSpr, RDX);
            x.MovMem32(R13, 0x00, R12);                                     // CHCR as stored
            x.Mov64(RAX, RDI, CTerminalRetired);                            // QueueDMA
            x.Add64RegReg(RAX, RCX);
            x.MovMem8Imm8(RAX, 0, 0);

            // The copy, through the same copiers Spr's fast paths call.
            x.Cmp32Imm(RSI, 0xD000);
            int toSpr = x.JnzRel32Placeholder();
            // fromSPR: copyToEe(scratchpad, spr, EE RAM, phys, bytes, code cache)
            x.Mov64(RCX, RDI, CEeSpr);
            x.Mov64(RAX, RDI, CEeRam);
            x.MovReg64Reg64(R8, RAX);
            x.MovReg32Reg32(R9, R11);
            x.MovMem64(X64Reg.RSP, 32, R10);
            x.Mov64(RAX, RDI, CCodeCache);
            x.MovMem64(X64Reg.RSP, 40, RAX);
            x.Mov64(RAX, RDI, CCopyToEe);
            x.CallReg(RAX);
            int copied = x.JmpRel32Placeholder();
            x.PatchRel32(toSpr, x.Position);
            // toSPR: copy(EE RAM, phys, scratchpad, spr, bytes)
            x.MovReg32Reg32(R9, RDX);
            x.MovReg32Reg32(RDX, R11);
            x.Mov64(RCX, RDI, CEeRam);
            x.Mov64(R8, RDI, CEeSpr);
            x.MovMem64(X64Reg.RSP, 32, R10);
            x.Mov64(RAX, RDI, CCopy);
            x.CallReg(RAX);
            x.PatchRel32(copied, x.Position);

            // MADR / SADR past the transfer, QWC 0 (Spr), then CompleteChannel.
            x.Mov32(RAX, X64Reg.RSP, SPhys);
            x.Add32(RAX, X64Reg.RSP, SBytes);
            x.And32Imm(RAX, 0x1FFFFFF0);
            x.MovMem32(R13, 0x10, RAX);
            x.Mov32(RAX, X64Reg.RSP, SSpr);
            x.Add32(RAX, X64Reg.RSP, SBytes);
            x.And32Imm(RAX, 0x3FFF);
            x.MovMem32(R13, 0x80, RAX);
            x.MovMem32Imm32(R13, 0x20, 0);
            x.Mov32(RAX, R13, 0x00);
            x.And32Imm(RAX, unchecked((int)~0x100u));
            x.MovMem32(R13, 0x00, RAX);
            EmitChannel(x);
            x.MovReg32Imm32(RAX, 1);
            x.Shl32Cl(RAX);
            x.Or32MemReg(RBX, 0xE010, RAX);                                 // D_STAT
            // The channel's DMAC flags as CompleteActiveRequest leaves them.
            foreach (int cell in new[] { CDmaActive, CAtomicResume })
            {
                x.Mov64(RAX, RDI, cell);
                x.Add64RegReg(RAX, RCX);
                x.MovMem8Imm8(RAX, 0, 0);
            }
            x.Mov64(RAX, RDI, CByteCredit);
            x.Shl32Imm(RCX, 3);
            x.Add64RegReg(RAX, RCX);
            x.MovMem64Imm32(RAX, 0, 0);

            // ---- Dmac.CheckInterrupt: CPCOND0, then the DMAC (IP3) line ----
            x.Mov64(R9, RDI, CCpr);
            x.Mov32(RAX, RBX, 0xE010);                                      // D_STAT
            x.Mov32(RDX, RBX, 0xE020);                                      // D_PCR
            x.Not32(RDX);
            x.Or32RegReg(RDX, RAX);
            x.And32Imm(RDX, 0x3FF);
            x.Mov32(RCX, R9, 13 * 4);                                       // Cause
            x.Cmp32Imm(RDX, 0x3FF);
            int condClear = x.JnzRel32Placeholder();
            x.Or32Imm(RCX, 1 << 23);
            int condDone = x.JmpRel32Placeholder();
            x.PatchRel32(condClear, x.Position);
            x.And32Imm(RCX, ~(1 << 23));
            x.PatchRel32(condDone, x.Position);
            var lineActive = new System.Collections.Generic.List<int>();
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32RegReg(RDX, RAX);
            x.Test32Imm(RDX, 0x3FF);
            lineActive.Add(x.JnzRel32Placeholder());                        // a channel IRQ
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0x20002000);
            x.Cmp32Imm(RDX, 0x20002000);
            lineActive.Add(x.JzRel32Placeholder());                         // SIS & SIM
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0x40004000);
            x.Cmp32Imm(RDX, 0x40004000);
            lineActive.Add(x.JzRel32Placeholder());                         // MEIS & MEIM
            x.Test32Imm(RAX, 0x8000);
            lineActive.Add(x.JnzRel32Placeholder());                        // bus error
            x.And32Imm(RCX, ~0x800);
            int lineSet = x.JmpRel32Placeholder();
            foreach (int j in lineActive) x.PatchRel32(j, x.Position);
            x.Or32Imm(RCX, 0x800);
            x.PatchRel32(lineSet, x.Position);
            x.MovMem32(R9, 13 * 4, RCX);
            // Intc.SetEeInterruptLine: arm once while any line is up, disarm when none is.
            x.Mov64(RAX, RDI, CEeRun);
            x.Test32Imm(RCX, 0xC00);
            int noLine = x.JzRel32Placeholder();
            x.CmpMem8Imm8(RAX, EePendingInterrupt, 0);
            int armed = x.JnzRel32Placeholder();
            x.MovMem8Imm8(RAX, EePendingInterrupt, 1);
            x.Mov32(RDX, R9, 9 * 4);                                        // COUNT
            x.Add32Imm(RDX, 5);
            x.MovMem32(RAX, EeInterruptExecCount, RDX);
            int lineDone = x.JmpRel32Placeholder();
            x.PatchRel32(noLine, x.Position);
            x.MovMem8Imm8(RAX, EePendingInterrupt, 0);
            x.PatchRel32(armed, x.Position);
            x.PatchRel32(lineDone, x.Position);

            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(Frame);
            x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
            x.Ret();

            // ---- the managed store, with the arguments it was given ----
            foreach (int j in toManaged) x.PatchRel32(j, x.Position);
            x.Mov64(RCX, X64Reg.RSP, SRcx);
            x.Mov64(RDX, X64Reg.RSP, SRdx);
            x.Mov64(R8, X64Reg.RSP, SR8);
            x.AddRspImm32(Frame);
            x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
            foreach (int j in toManagedBare) x.PatchRel32(j, x.Position);
            x.MovReg64Imm64(RAX, managed.ToInt64());
            x.JmpReg(RAX);

            IntPtr code = JITx86ExecutableMemory.Allocate(x, x.Code.Count);
            JITx86ExecutableMemory.NameRegionLabels(code, "EE HW store32 (SPR kick)", new[] { "store32" }, new[] { 0 });
            return code;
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
