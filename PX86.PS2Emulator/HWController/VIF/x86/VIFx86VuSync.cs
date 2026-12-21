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
    //  The VU-synchronised VIF1 commands in the emitted parser: MSCAL, MSCALF, MSCNT, FLUSH,
    //  FLUSHA and FLUSHE (FLUSHA without the GIF test), as ProcessWord -> ProcessCommand (Commands.cs) and Micro.cs run them for a
    //  word without the I bit.
    //
    //  The command waits (latched as waitingExecCommand) while VU1 is busy, or for FLUSH /
    //  FLUSHA / MSCALF while the GIF paths they test are busy. FLUSH's test (IsPath1Or2Busy)
    //  first brings a running VU1 up to the EE, so FLUSH is taken here only with VU1 stopped. Otherwise MSCAL/MSCALF/MSCNT do the
    //  launch bookkeeping (PrepareMicroStart: ITOP, TOP, TOPS and the double-buffer flag),
    //  queue the start and take it straight off the queue (ExecuteQueuedVu), and start or
    //  continue VU1 (StartMicro / ResumeMicro with PrepareVu1Program's smartV2 path) --
    //  ending with the launch's one-boundary yield (microLaunchJustStarted). The parser
    //  returns after a latch or a launch; its caller retains the rest as after ProcessWord.
    //
    //  Left to managed code, decided before the first state write: VIF0; VU1 not on smartV2
    //  or on its thread; a start already queued; an EE micro upload in flight; a launch pair
    //  smartV2 has not compiled; and a launch ExecuteQueuedVu would run VU1 inline for (that
    //  run calls managed code, which the parser's SuppressGCTransition callers forbid).
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        internal static class VuSyncContext
        {
            internal static Vu1.RuntimeState* Vu1Run;
            internal static PX86.PS2Emulator.VU.VU1.VectorUnit_Registers* Vu1Regs;
            internal static byte* Vu0VpuStat;
            internal static uint* EeCount;
            internal static Vu1.SmartV2_IndexEntry* Rows;
            internal static int* BatchRegion;
            internal static GifRuntimeState* Gif;
            internal static bool Available;
            // The emitted MPG: VU1 micro memory, its decode cache and smartV2's view of it.
            internal static uint* Vu1Code;
            internal static byte* Vu1ICache;
            internal static uint* Seen;
            // VU1's smartV2 sync entry (SyncVu1ToEe's call on smartV2), 0 until its chain is built.
            internal static readonly long* Vu1SmartV2SyncCell = (long*)NativeMemory.AllocZeroed(8);
            // VU1's smartV2 catalog (SmartV2Native): CompleteUpload, EnsureFast.
            internal static long Vu1CatalogComplete, Vu1CatalogEnsure;
            // VU0: its run state (0: none linked), its smartV2 sync entry (0 until its chain is built).
            internal static PX86.PS2Emulator.VU.VU0.VU0.RuntimeState* Vu0Run;
            // The emitted VIF0 MPG: VU0 micro memory, its decode cache, smartV2's view, the batch.
            internal static uint* Vu0Code;
            internal static byte* Vu0ICache;
            internal static uint* Vu0Seen;
            internal static int* Vu0BatchRegion;
            internal static PX86.PS2Emulator.VU.VU0.VectorUnit_Registers* Vu0Regs;
            // VU0's smartV2 catalog EnsureFast (SmartV2Native), 0 until its row table exists.
            internal static long Vu0CatalogEnsure;
            internal static bool Vu0Available;
            // VU0 smartV2's row table (set as its chain is built; 0 until then).
            internal static readonly long* Vu0RowsCell = (long*)NativeMemory.AllocZeroed(8);
            private static GCHandle vu0CodePin, vu0IcachePin;
            internal static readonly long* Vu0SmartV2SyncCell = (long*)NativeMemory.AllocZeroed(8);
            private static GCHandle codePin, icachePin;

            internal static void Capture()
            {
                Vu1 vu1 = Vif.LinkedVu1;
                PX86.PS2Emulator.VU.VU0.VU0 vu0 = Vif.LinkedVu0;
                Gif gif = PX86.PS2Emulator.HWController.Gif.instance;
                uint* ee = Vif.EeCountAddress;
                Available = false;
                Vu0Available = false;
                if (vu0 != null)
                {
                    Vu0Run = vu0.runState;
                    if (vu0.CodeMem != null && vu0.CodeMem.Length == 0x400 && vu0.VU_ICache != null && vu0.VU_ICache.Length >= 0x200 &&
                        vu0.v0registers != null && unitCommit[0] != 0)
                    {
                        if (vu0CodePin.IsAllocated && !ReferenceEquals(vu0CodePin.Target, vu0.CodeMem)) vu0CodePin.Free();
                        if (!vu0CodePin.IsAllocated) vu0CodePin = GCHandle.Alloc(vu0.CodeMem, GCHandleType.Pinned);
                        if (vu0IcachePin.IsAllocated && !ReferenceEquals(vu0IcachePin.Target, vu0.VU_ICache)) vu0IcachePin.Free();
                        if (!vu0IcachePin.IsAllocated) vu0IcachePin = GCHandle.Alloc(vu0.VU_ICache, GCHandleType.Pinned);
                        Vu0Code = (uint*)vu0CodePin.AddrOfPinnedObject();
                        Vu0ICache = (byte*)vu0IcachePin.AddrOfPinnedObject();
                        VifMicroProgramCache cache0 = Vif.GetVu0MicroProgramCache(vu0);
                        Vu0Seen = cache0.SmartV2Vu0SeenPointer;
                        Vu0BatchRegion = cache0.SmartV2Vu0BatchRegionSlot;
                        Vu0VpuStat = (byte*)vu0.v0registers + Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VectorUnit_Registers>(
                            nameof(PX86.PS2Emulator.VU.VU0.VectorUnit_Registers.VPU_STAT));
                        Vu0Regs = vu0.v0registers;
                        Vu0CatalogEnsure = cache0.SmartV2Vu0EnsureFastEntry;
                        Vu0Available = ee != null;
                    }
                }
                if (vu1 == null || vu1.runState == null || vu1.v1registers == null || vu1.SmartV2_Table == null ||
                    vu0 == null || vu0.v0registers == null || gif == null || gif.runState == null || ee == null ||
                    unitCommit[1] == 0)
                    return;
                Vu1Run = vu1.runState;
                Vu1Regs = vu1.v1registers;
                Vu0VpuStat = (byte*)vu0.v0registers + Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VectorUnit_Registers>(
                    nameof(PX86.PS2Emulator.VU.VU0.VectorUnit_Registers.VPU_STAT));
                EeCount = ee;
                Rows = vu1.SmartV2_Table;
                BatchRegion = Vif.GetVu1MicroProgramCache(vu1).SmartV2BatchRegionSlot;
                Gif = gif.runState;
                if (vu1.CodeMem == null || vu1.CodeMem.Length != 0x1000 || vu1.VU_ICache == null || vu1.VU_ICache.Length < 0x800)
                    return;
                if (codePin.IsAllocated && !ReferenceEquals(codePin.Target, vu1.CodeMem)) codePin.Free();
                if (!codePin.IsAllocated) codePin = GCHandle.Alloc(vu1.CodeMem, GCHandleType.Pinned);
                if (icachePin.IsAllocated && !ReferenceEquals(icachePin.Target, vu1.VU_ICache)) icachePin.Free();
                if (!icachePin.IsAllocated) icachePin = GCHandle.Alloc(vu1.VU_ICache, GCHandleType.Pinned);
                Vu1Code = (uint*)codePin.AddrOfPinnedObject();
                Vu1ICache = (byte*)icachePin.AddrOfPinnedObject();
                Seen = Vif.GetVu1MicroProgramCache(vu1).SmartV2SeenPointer;
                Vu1CatalogComplete = Vif.GetVu1MicroProgramCache(vu1).SmartV2CompleteUploadEntry;
                Vu1CatalogEnsure = Vif.GetVu1MicroProgramCache(vu1).SmartV2EnsureFastEntry;
                Available = Vu1CatalogComplete != 0 && Vu1CatalogEnsure != 0;
            }
        }

        private static int Vr(string f) => (int)Marshal.OffsetOf<Vu1.RuntimeState>(f);
        private static int Rg(string f) => (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VectorUnit_Registers>(f);
        private static int Gr(string f) => (int)Marshal.OffsetOf<GifRuntimeState>(f);
        private static int Gp(int path, string f) => Gr("Path" + path) + (int)Marshal.OffsetOf<GifPathNative>(f);

        private const uint VpsIdle = 0, VpsWait = 1, VpsDecode = 2;

        // RAX the command, RCX its CMD, R15D its slot, RDI its index, RBX the unit state.
        // Exits (to the parser's exit, RDI unchanged) before writing anything when the
        // command is not taken here.
        private static void EmitVuSync(X64Emitter x, List<int> exits, nint stateAddress)
        {
            const int SpillCatchUp = SpillRun;
            const int SpillGifWait = SpillVectors, SpillVuBlocked = SpillWordIndex,
                SpillLaunchTop = SpillSourceBytes, SpillLaunchItop = SpillDone;

            x.MovMem32(RBP, SpillCommand, RAX);
            // smartV2, not on VU1's thread, no start queued.
            x.MovReg64Imm64(R8, (long)Vif.SchedulerNative);
            x.CmpMem32Imm8(R8, 8, 3); exits.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R8, 12, 0); exits.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.QueuedVuCount)), 0); exits.Add(x.JnzRel32Placeholder());

            // gifSyncWait: FLUSHA IsAnyPathBusy, MSCALF IsPath1Or2BusySynchronous, FLUSH
            // IsPath1Or2Busy -- with VU1 stopped its SyncVu1ToEe does nothing and the test is
            // MSCALF's.
            x.Xor32RegReg(R10, R10);
            x.MovReg64Imm64(R9, (long)VuSyncContext.Gif);
            x.Cmp32Imm(RCX, 0x11);
            int notFlush = x.JnzRel32Placeholder();
            // IsPath1Or2Busy brings VU1 level first (SyncVu1ToEe: running and behind the EE).
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(RDX, Vr(nameof(Vu1.RuntimeState.Running)), 0);
            int levelled = x.JzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)VuSyncContext.EeCount);
            x.Mov32(RAX, RAX, 0);
            x.Cmp32(RAX, RDX, Vr(nameof(Vu1.RuntimeState.Count)));
            int levelled2 = x.JeRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)VuSyncContext.Vu1SmartV2SyncCell);
            x.Mov64(RAX, RAX, 0);
            x.Test64RegReg(RAX, RAX);
            exits.Add(x.JzRel32Placeholder());
            x.CallReg(RAX);
            x.MovReg64Imm64(R8, (long)Vif.SchedulerNative);
            x.MovReg64Imm64(R9, (long)VuSyncContext.Gif);
            x.Xor32RegReg(R10, R10);
            x.MovReg32Imm32(RCX, 0x11);
            x.PatchRel32(levelled, x.Position);
            x.PatchRel32(levelled2, x.Position);
            EmitGifBusy(x, anyPath: false);
            int flushGifDone = x.JmpRel32Placeholder();
            x.PatchRel32(notFlush, x.Position);
            x.Cmp32Imm(RCX, 0x13);
            int notFlusha = x.JnzRel32Placeholder();
            EmitGifBusy(x, anyPath: true);
            int gifDone = x.JmpRel32Placeholder();
            x.PatchRel32(notFlusha, x.Position);
            x.Cmp32Imm(RCX, 0x15);
            int notMscalf = x.JnzRel32Placeholder();
            EmitGifBusy(x, anyPath: false);
            x.PatchRel32(notMscalf, x.Position);
            x.PatchRel32(gifDone, x.Position);
            x.PatchRel32(flushGifDone, x.Position);

            // vuBlocked: VU1's busy bit, or Running.
            x.Xor32RegReg(R11, R11);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Regs);
            x.Mov32(RAX, RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.VPU_STAT)));
            x.Test32Imm(RAX, 0x100);
            int blocked = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(RDX, Vr(nameof(Vu1.RuntimeState.Running)), 0);
            int notBlocked = x.JzRel32Placeholder();
            x.PatchRel32(blocked, x.Position);
            x.MovReg32Imm32(R11, 1);
            x.PatchRel32(notBlocked, x.Position);
            x.MovMem32(RBP, SpillGifWait, R10);
            x.MovMem32(RBP, SpillVuBlocked, R11);
            x.MovReg32Reg32(RAX, R10);
            x.Or32RegReg(RAX, R11);
            int toLatch = x.JnzRel32Placeholder();

            // ---- taken: the launch's preconditions (FLUSH / FLUSHA have none) ----
            x.Mov32(RCX, RBP, SpillCommand);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.Cmp32Imm(RCX, 0x13);
            int flushaTaken = x.JzRel32Placeholder();
            x.Cmp32Imm(RCX, 0x11);
            int flushTaken = x.JzRel32Placeholder();
            x.Cmp32Imm(RCX, 0x10);
            int flusheTaken = x.JzRel32Placeholder();
            // No EE micro upload to complete (CompleteEeMicroUpload).
            x.CmpMem32Imm8(R8, 16, 0); exits.Add(x.JgeRel32Placeholder());
            // smartV2 has an entry at the launch pair (SmartV2EnsureEntry's first test).
            x.Cmp32Imm(RCX, 0x17);
            int pairOfMscnt = x.JzRel32Placeholder();
            x.Mov32(RAX, RBP, SpillCommand);
            x.And32Imm(RAX, 0x7FF);                                      // (imm << 3 & 0x3FFF) >> 3
            int havePair = x.JmpRel32Placeholder();
            x.PatchRel32(pairOfMscnt, x.Position);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Regs);
            x.Mov32(RAX, RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.position)));
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, 0x7FF);
            x.PatchRel32(havePair, x.Position);
            x.MovReg32Reg32(R11, RAX);
            x.Shl64Imm(RAX, 5);                                          // 32-byte rows
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Rows);
            x.Add64RegReg(RDX, RAX);
            x.CmpMem64Imm8(RDX, (int)Marshal.OffsetOf<Vu1.SmartV2_IndexEntry>(nameof(Vu1.SmartV2_IndexEntry.Entry)), 0);
            int haveEntry = x.JnzRel32Placeholder();
            // None: a cataloged program republished by pointer (SmartV2EnsureEntry's fast
            // part, SmartV2Native's EnsureFast); anything more is the managed path's.
            x.MovReg32Reg32(RCX, R11);
            x.MovReg64Imm64(RAX, VuSyncContext.Vu1CatalogEnsure);
            x.CallReg(RAX);
            x.Test32RegReg(RAX, RAX);
            exits.Add(x.JzRel32Placeholder());
            // What the call took: R8 the scheduler cells, RCX the command's CMD.
            x.MovReg64Imm64(R8, (long)Vif.SchedulerNative);
            x.Mov32(RCX, RBP, SpillCommand);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.PatchRel32(haveEntry, x.Position);
            // ExecuteQueuedVu's catch-up run: (queueProcessing || VIF1 DMA handler) &&
            // InScheduler && StopCountValid. Run here only when the emitted walk called the
            // parser (SchedulerNative[5]); its other callers forbid the managed code a VU1
            // run reaches.
            x.MovMem32Imm32(RBP, SpillCatchUp, 0);
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.QueueProcessing)), 0);
            int catchUpCaller = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RDX, (long)Dmac.Native);
            x.Mov64(RDX, RDX, 8);                                        // Active[1]
            x.Test64RegReg(RDX, RDX);
            int noCatchUp = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RDX, (int)Marshal.OffsetOf<Dmac.DmaRequestNative>(nameof(Dmac.DmaRequestNative.HandlerExecuting)), 0);
            int noCatchUp2 = x.JzRel32Placeholder();
            x.PatchRel32(catchUpCaller, x.Position);
            x.CmpMem32Imm8(R8, 0, 0);                                    // InScheduler
            int noCatchUp3 = x.JzRel32Placeholder();
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(RDX, Vr(nameof(Vu1.RuntimeState.StopCountValid)), 0);
            int noCatchUp4 = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R8, 20, 0);
            exits.Add(x.JzRel32Placeholder());
            x.MovMem32Imm32(RBP, SpillCatchUp, 1);
            x.PatchRel32(noCatchUp4, x.Position);
            x.PatchRel32(noCatchUp, x.Position);
            x.PatchRel32(noCatchUp2, x.Position);
            x.PatchRel32(noCatchUp3, x.Position);
            x.PatchRel32(flushaTaken, x.Position);
            x.PatchRel32(flushTaken, x.Position);
            x.PatchRel32(flusheTaken, x.Position);

            // ---- ProcessWord / ProcessCommand ----
            // ProcessWord's slot -- not for a held command retried (ProcessCommand alone).
            x.CmpMem32Imm8(RBP, SpillRetryHeld, 0);
            int heldSlot = x.JnzRel32Placeholder();
            EmitWordSlot(x);
            x.PatchRel32(heldSlot, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32Imm(RDX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RDX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RDX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), RCX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsDecode);
            x.Cmp32Imm(RCX, 0x13);
            int toTail = x.JzRel32Placeholder();                         // FLUSHA: ExecuteQueuedVu, queue empty
            x.Cmp32Imm(RCX, 0x11);
            int flushToTail = x.JzRel32Placeholder();                    // FLUSH: the same
            x.Cmp32Imm(RCX, 0x10);
            int flusheToTail = x.JzRel32Placeholder();                   // FLUSHE: the same

            // ---- PrepareMicroStart ----
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.VuExecuting)), 1);
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.Itops)));
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Itop)), RAX);
            x.MovMem32(RBP, SpillLaunchItop, RAX);
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.Tops)));
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Top)), RAX);
            x.MovMem32(RBP, SpillLaunchTop, RAX);
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.BaseReg)));
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.DoubleBufferFlag)), 0);
            int dbfClear = x.JzRel32Placeholder();
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Tops)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DoubleBufferFlag)), 0);
            int dbfDone = x.JmpRel32Placeholder();
            x.PatchRel32(dbfClear, x.Position);
            x.Add32(RAX, RBX, Off(nameof(VifRuntimeState.Ofst)));
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Tops)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DoubleBufferFlag)), 1);
            x.PatchRel32(dbfDone, x.Position);
            x.MovReg64Imm64(RAX, (long)unitCommit[1]);
            x.CallReg(RAX);

            // ---- EnqueueVuStart + ExecuteQueuedVu: the start goes in and straight out; its
            // slot ends cleared as it began, head and tail each step one ----
            foreach (string cursor in new[] { nameof(VifRuntimeState.QueuedVuHead), nameof(VifRuntimeState.QueuedVuTail) })
            {
                x.Mov32(RAX, RBX, Off(cursor));
                x.Add32Imm(RAX, 1);
                x.And32Imm(RAX, 63);
                x.MovMem32(RBX, Off(cursor), RAX);
            }
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.QueuedVuUnpackCalls)), 0);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Regs);
            x.Mov32(RAX, RBP, SpillLaunchTop);
            x.MovMem16FromReg16(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.TOP)), RAX);
            x.Mov32(RAX, RBP, SpillLaunchItop);
            x.MovMem16FromReg16(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.ITOP)), RAX);

            // ---- StartMicro (MSCAL/MSCALF) / ResumeMicro (MSCNT) ----
            x.MovReg64Imm64(R9, (long)VuSyncContext.Vu1Run);
            x.Mov32(RCX, RBP, SpillCommand);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.Cmp32Imm(RCX, 0x17);
            int resume = x.JzRel32Placeholder();
            x.Mov32(RAX, RBP, SpillCommand);
            x.And32Imm(RAX, 0xFFFF);
            x.Shl32Imm(RAX, 3);                                          // byte address
            x.MovReg32Reg32(RCX, RAX);
            x.And32Imm(RCX, 0x3FFF);
            x.Shr32Imm(RCX, 2);
            x.MovMem32(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.position)), RCX);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 3);
            x.And32Imm(RCX, 0x7FF);
            x.MovMem32(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.TPC)), RCX);
            // A fresh start clears the FMAC pipe and every branch and stop latch.
            int fmac = Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.FmacPipe));
            int fmacBytes = Marshal.SizeOf<PX86.PS2Emulator.VU.VU1.VU1.FmacPipe>();
            x.Xor32RegReg(RAX, RAX);
            for (int b = 0; b + 8 <= fmacBytes; b += 8) x.MovMem64(RDX, fmac + b, RAX);
            for (int b = fmacBytes & ~7; b < fmacBytes; b += 4) x.MovMem32(RDX, fmac + b, RAX);
            foreach (string latch in new[] { nameof(Vu1.RuntimeState.BranchPending), nameof(Vu1.RuntimeState.DelayBranchPending),
                         nameof(Vu1.RuntimeState.DelayBranchTarget), nameof(Vu1.RuntimeState.EndsAfterPair),
                         nameof(Vu1.RuntimeState.TBitPending), nameof(Vu1.RuntimeState.DBitPending) })
                x.MovMem32Imm32(R9, Vr(latch), 0);
            int started = x.JmpRel32Placeholder();
            x.PatchRel32(resume, x.Position);
            x.Mov32(RAX, RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.position)));
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, 0x7FF);
            x.MovMem32(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.TPC)), RAX);
            x.PatchRel32(started, x.Position);
            // PrepareVu1Program, smartV2: the batch dropped, the entry resolved (tested above).
            x.MovReg64Imm64(RAX, (long)VuSyncContext.BatchRegion);
            x.MovMem32Imm32(RAX, 0, -1);
            x.MovMem64Imm32(R9, Vr(nameof(Vu1.RuntimeState.SmartResume)), 0);
            // The clock levelled with the EE; Running; the busy bit here and in VU0's VPU_STAT.
            x.MovReg64Imm64(RAX, (long)VuSyncContext.EeCount);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(R9, Vr(nameof(Vu1.RuntimeState.Count)), RAX);
            x.MovMem32Imm32(R9, Vr(nameof(Vu1.RuntimeState.Running)), 1);
            x.MovMem32Imm32(R9, Vr(nameof(Vu1.RuntimeState.Stalled)), 0);
            int vpu = Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.VPU_STAT));
            x.Mov32(RAX, RDX, vpu);
            x.And32Imm(RAX, unchecked((int)~0xFF00u));
            x.Or32Imm(RAX, 0x100);
            x.MovMem32(RDX, vpu, RAX);
            x.MovReg64Imm64(RAX, (long)VuSyncContext.Vu0VpuStat);
            x.LockOrMem32Imm32(RAX, 0, 0x100);
            // ExecuteQueuedVu's tail. The catch-up run: VU1 from its stop cycle (never before
            // the slice began) up to the EE; a program that stops inside it needs no yield.
            x.MovMem32Imm32(R9, Vr(nameof(Vu1.RuntimeState.StopCountValid)), 0);
            x.CmpMem32Imm8(RBP, SpillCatchUp, 0);
            int plainLaunch = x.JzRel32Placeholder();
            x.Mov32(RAX, R9, Vr(nameof(Vu1.RuntimeState.StopCount)));
            x.MovReg64Imm64(RDX, (long)Vif.SchedulerNative);
            x.Mov32(RCX, RDX, 4);                                        // SchedulerSliceStart
            x.MovReg32Reg32(R10, RAX);
            x.Sub32RegReg(R10, RCX);
            int startInSlice = x.JnsRel32Placeholder();
            x.MovReg32Reg32(RAX, RCX);
            x.PatchRel32(startInSlice, x.Position);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.EeCount);
            x.Mov32(RCX, RDX, 0);
            x.Sub32RegReg(RCX, RAX);
            x.Cmp32Imm(RCX, 0);
            int nothingOwed = x.JleRel32Placeholder();
            x.MovMem32(R9, Vr(nameof(Vu1.RuntimeState.Count)), RAX);
            x.MovReg64Imm64(RAX, (long)Vu1.SmartV2RunChainSlot);
            x.Mov64(RAX, RAX, 0);
            x.CallReg(RAX);
            x.MovReg64Imm64(R9, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(R9, Vr(nameof(Vu1.RuntimeState.Running)), 0);
            int stillRunning = x.JnzRel32Placeholder();
            int finishedHere = x.JmpRel32Placeholder();
            x.PatchRel32(stillRunning, x.Position);
            x.PatchRel32(nothingOwed, x.Position);
            x.PatchRel32(plainLaunch, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.MicroLaunchJustStarted)), 1);
            x.PatchRel32(finishedHere, x.Position);

            // ---- ProcessCommand's tail: VPS idle; the parser returns past the command ----
            x.PatchRel32(toTail, x.Position);
            x.PatchRel32(flushToTail, x.Position);
            x.PatchRel32(flusheToTail, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsIdle);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());

            // ---- latched: waits for VU1 (deferredWaitForVu) and/or the GIF (gifWait) ----
            x.PatchRel32(toLatch, x.Position);
            // ProcessWord's slot -- not for a held command retried (ProcessCommand alone).
            x.CmpMem32Imm8(RBP, SpillRetryHeld, 0);
            int heldSlot2 = x.JnzRel32Placeholder();
            EmitWordSlot(x);
            x.PatchRel32(heldSlot2, x.Position);
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.WaitingExecCommand)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.WaitingExecCommandValid)), 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.Shr32Imm(RAX, 16);
            x.And32Imm(RAX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsWait);
            x.Mov32(RAX, RBP, SpillVuBlocked);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.DeferredWaitForVu)), RAX);
            x.Mov32(RAX, RBP, SpillGifWait);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.GifWait)), RAX);
            x.MovReg64Imm64(RAX, (long)unitCommit[1]);
            x.CallReg(RAX);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());
        }

        // ---- VIF0's VU-synchronised commands (VU0 on smartV2): MSCAL / MSCALF / MSCNT and
        // FLUSHE / FLUSH / FLUSHA ----
        // ProcessCommand for VIF0: no GIF wait; vuBlocked is VU0's busy bit. Taken, a launch
        // is PrepareMicroStart (ITOP from ITOPS, 8 bits), the start in and out of the queue,
        // and VU0's StartMicro / ResumeMicro: PrepareVu0Program (smartV2 has the entry at the
        // launch pair -- tested before anything is written -- and the upload batch ends),
        // the clock levelled with the EE, the pipes and latches cleared, VPU_STAT busy and
        // FillFlagPipe. Left to managed code before the first write: not smartV2, a start
        // queued, VU0 still Running, an EE micro upload in flight, no entry at the pair.
        // RAX the command, RCX its CMD, R15D its slot, RDI its index, RBX the unit state.
        private static void EmitVuSyncVu0(X64Emitter x, List<int> exits)
        {
            const int SpillVuBlocked = SpillWordIndex;
            static int V0(string f) => (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(f);
            // Field offsets from the live block (the parser is built only with it captured).
            PX86.PS2Emulator.VU.VU0.VectorUnit_Registers* r0 = VuSyncContext.Vu0Regs;
            int rPosition = (int)((byte*)&r0->position - (byte*)r0);
            int rTpc = (int)((byte*)&r0->TPC - (byte*)r0);
            int rVpu = (int)((byte*)&r0->VPU_STAT - (byte*)r0);
            int rMac = (int)((byte*)&r0->MAC - (byte*)r0);
            int rStatus = (int)((byte*)&r0->STATUS - (byte*)r0);
            int rClip = (int)((byte*)&r0->CLIP - (byte*)r0);
            int rMacPipe = (int)((byte*)&r0->macFlagPipe - (byte*)r0);
            int rStatusPipe = (int)((byte*)&r0->statusFlagPipe - (byte*)r0);
            int rFlagReady = (int)((byte*)&r0->flagReadyCycle - (byte*)r0);
            int rClipPipe = (int)((byte*)&r0->clipFlagPipe - (byte*)r0);
            int rClipReady = (int)((byte*)&r0->clipReadyCycle - (byte*)r0);
            int rNextFlag = (int)((byte*)&r0->nextFlagWrite - (byte*)r0);
            int rNextClip = (int)((byte*)&r0->nextClipWrite - (byte*)r0);
            int rFlagCycle = (int)((byte*)&r0->flagCycle - (byte*)r0);
            int rCMac = (int)((byte*)&r0->committedMac - (byte*)r0);
            int rCStatus = (int)((byte*)&r0->committedStatus - (byte*)r0);
            int rCClip = (int)((byte*)&r0->committedClip - (byte*)r0);
            int rCFlagReady = (int)((byte*)&r0->committedFlagReady - (byte*)r0);
            int rCClipReady = (int)((byte*)&r0->committedClipReady - (byte*)r0);
            int rowEntry = (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.SmartV2_IndexEntry>(nameof(PX86.PS2Emulator.VU.VU0.VU0.SmartV2_IndexEntry.Entry));
            int rowShift = System.Numerics.BitOperations.Log2((uint)Marshal.SizeOf<PX86.PS2Emulator.VU.VU0.VU0.SmartV2_IndexEntry>());
            int fmac = V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.FmacPipeState));
            int fmacBytes = Marshal.SizeOf<PX86.PS2Emulator.VU.VU0.VU0.FmacPipe>();

            x.MovMem32(RBP, SpillCommand, RAX);
            x.MovReg64Imm64(R8, (long)Vif.SchedulerNative);
            x.CmpMem32Imm8(R8, 24, 3); exits.Add(x.JnzRel32Placeholder());     // VU0 on smartV2
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.QueuedVuCount)), 0); exits.Add(x.JnzRel32Placeholder());

            // vuBlocked: VU0's busy bit.
            x.Xor32RegReg(R11, R11);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0VpuStat);
            x.Mov32(RAX, RDX, 0);
            x.Test32Imm(RAX, 1);
            int notBlocked = x.JzRel32Placeholder();
            x.MovReg32Imm32(R11, 1);
            x.PatchRel32(notBlocked, x.Position);
            x.MovMem32(RBP, SpillVuBlocked, R11);
            x.Test32RegReg(R11, R11);
            int toLatch = x.JnzRel32Placeholder();

            // ---- taken: the launch's preconditions (FLUSHE / FLUSH / FLUSHA have none) ----
            x.Cmp32Imm(RCX, 0x14);
            int notLaunch = x.JbRel32Placeholder();
            x.CmpMem32Imm8(R8, 16, 0); exits.Add(x.JgeRel32Placeholder());     // EE upload in flight
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0Run);
            x.CmpMem32Imm8(RDX, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Running)), 0);
            exits.Add(x.JnzRel32Placeholder());
            x.Cmp32Imm(RCX, 0x17);
            int noEntryTest = x.JzRel32Placeholder();                    // ResumeMicro resolves no entry
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0RowsCell);
            x.Mov64(RDX, RDX, 0);
            x.Test64RegReg(RDX, RDX); exits.Add(x.JzRel32Placeholder());
            x.Mov32(RAX, RBP, SpillCommand);
            x.And32Imm(RAX, 0x1FF);                                      // the start pair
            x.MovReg32Reg32(R11, RAX);
            x.Shl64Imm(RAX, (byte)rowShift);
            x.Add64RegReg(RDX, RAX);
            x.CmpMem64Imm8(RDX, rowEntry, 0);
            if (VuSyncContext.Vu0CatalogEnsure == 0)
                exits.Add(x.JeRel32Placeholder());
            else
            {
                // None: a cataloged program republished by pointer (SmartV2Native's
                // EnsureFast); anything more is the managed path's. RCX is taken again below.
                int haveEntry = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, R11);
                x.MovReg64Imm64(RAX, VuSyncContext.Vu0CatalogEnsure);
                x.CallReg(RAX);
                x.Test32RegReg(RAX, RAX);
                exits.Add(x.JzRel32Placeholder());
                x.PatchRel32(haveEntry, x.Position);
            }
            x.PatchRel32(noEntryTest, x.Position);
            x.PatchRel32(notLaunch, x.Position);

            // ---- ProcessWord / ProcessCommand ----
            x.CmpMem32Imm8(RBP, SpillRetryHeld, 0);
            int heldSlot = x.JnzRel32Placeholder();
            EmitWordSlot(x);
            x.PatchRel32(heldSlot, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32Imm(RDX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RDX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RDX);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), RCX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsDecode);
            x.Cmp32Imm(RCX, 0x14);
            int toTail = x.JbRel32Placeholder();                         // FLUSHE / FLUSH / FLUSHA: queue empty

            // ---- PrepareMicroStart (VIF0: ITOP only) ----
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.VuExecuting)), 1);
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.Itops)));
            x.And32Imm(RAX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Itop)), RAX);
            x.MovReg64Imm64(RAX, (long)unitCommit[0]);
            x.CallReg(RAX);
            // ---- EnqueueVuStart + ExecuteQueuedVu: in and straight out ----
            foreach (string cursor in new[] { nameof(VifRuntimeState.QueuedVuHead), nameof(VifRuntimeState.QueuedVuTail) })
            {
                x.Mov32(RAX, RBX, Off(cursor));
                x.Add32Imm(RAX, 1);
                x.And32Imm(RAX, 63);
                x.MovMem32(RBX, Off(cursor), RAX);
            }
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.QueuedVuUnpackCalls)), 0);

            // ---- VU0 StartMicro / ResumeMicro ----
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0Regs);
            x.MovReg64Imm64(R9, (long)VuSyncContext.Vu0Run);
            x.Mov32(RCX, RBP, SpillCommand);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.Cmp32Imm(RCX, 0x17);
            int resume = x.JzRel32Placeholder();
            x.Mov32(RAX, RBP, SpillCommand);
            x.And32Imm(RAX, 0xFFFF);
            x.Shl32Imm(RAX, 3);                                          // byte address
            x.MovReg32Reg32(RCX, RAX);
            x.And32Imm(RCX, 0x0FFF);
            x.Shr32Imm(RCX, 2);
            x.MovMem32(RDX, rPosition, RCX);
            x.Shr32Imm(RAX, 3);
            x.And32Imm(RAX, 0x1FF);
            x.MovMem32(RDX, rTpc, RAX);
            // PrepareVu0Program, smartV2: the batch dropped, the entry resolved (tested above).
            x.MovReg64Imm64(RAX, (long)VuSyncContext.Vu0BatchRegion);
            x.MovMem32Imm32(RAX, 0, -1);
            x.Xor32RegReg(RAX, RAX);
            x.MovMem64(R9, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.SmartResume)), RAX);
            x.MovMem64(R9, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.SmartGateRow)), RAX);
            x.MovMem32Imm32(R9, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.MacroPipeClockValid)), 0);
            for (int b = 0; b + 8 <= fmacBytes; b += 8) x.MovMem64(R9, fmac + b, RAX);
            for (int b = fmacBytes & ~7; b < fmacBytes; b += 4) x.MovMem32(R9, fmac + b, RAX);
            foreach (string latch in new[] { nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.BranchPending),
                         nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.DelayBranchPending),
                         nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.DelayBranchTarget),
                         nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.EndsAfterPair),
                         nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.TBitPending),
                         nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.DBitPending) })
                x.MovMem32Imm32(R9, V0(latch), 0);
            // FillFlagPipe(MAC, STATUS & 0xC0).
            x.Mov32(R10, RDX, rMac);
            x.Mov32(R11, RDX, rStatus);
            x.And32Imm(R11, 0xC0);
            x.Mov32(RCX, RDX, rClip);
            x.Mov64(RAX, RDX, rFlagCycle);
            for (int i = 0; i < 4; i++)
            {
                x.MovMem32(RDX, rMacPipe + 4 * i, R10);
                x.MovMem32(RDX, rStatusPipe + 4 * i, R11);
                x.MovMem64(RDX, rFlagReady + 8 * i, RAX);
                x.MovMem32(RDX, rClipPipe + 4 * i, RCX);
                x.MovMem64(RDX, rClipReady + 8 * i, RAX);
            }
            x.MovMem32Imm32(RDX, rNextFlag, 0);
            x.MovMem32Imm32(RDX, rNextClip, 0);
            x.MovMem32(RDX, rCMac, R10);
            x.MovMem32(RDX, rCStatus, R11);
            x.MovMem32(RDX, rCClip, RCX);
            x.MovMem64(RDX, rCFlagReady, RAX);
            x.MovMem64(RDX, rCClipReady, RAX);
            int started = x.JmpRel32Placeholder();
            x.PatchRel32(resume, x.Position);
            x.Mov32(RAX, RDX, rPosition);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, 0x1FF);
            x.MovMem32(RDX, rTpc, RAX);
            x.MovMem32Imm32(R9, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.MacroPipeClockValid)), 0);
            x.PatchRel32(started, x.Position);
            // The clock levelled with the EE; Running; VPU_STAT's low byte busy.
            x.MovReg64Imm64(RAX, (long)Vif.EeCountAddress);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(R9, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Count)), RAX);
            x.MovMem32Imm32(R9, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Running)), 1);
            x.MovMem32Imm32(R9, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Stalled)), 0);
            x.MovMem8Imm8(RDX, rVpu, 1);
            // The launch's one-boundary yield.
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.MicroLaunchJustStarted)), 1);

            // ---- ProcessCommand's tail: VPS idle; the parser returns past the command ----
            x.PatchRel32(toTail, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsIdle);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());

            // ---- latched: waits for VU0 (deferredWaitForVu) ----
            x.PatchRel32(toLatch, x.Position);
            x.CmpMem32Imm8(RBP, SpillRetryHeld, 0);
            int heldSlot2 = x.JnzRel32Placeholder();
            EmitWordSlot(x);
            x.PatchRel32(heldSlot2, x.Position);
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.WaitingExecCommand)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.WaitingExecCommandValid)), 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.Shr32Imm(RAX, 16);
            x.And32Imm(RAX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsWait);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DeferredWaitForVu)), 1);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovReg64Imm64(RAX, (long)unitCommit[0]);
            x.CallReg(RAX);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());
        }

        // ---- MPG (VIF1, smartV2): the command and its whole payload ----
        // ProcessCommand's MPG (ExecuteQueuedVu with nothing queued, VU1 not busy) and the
        // payload words after it (WriteVuCodeWords: each word stored, its pair's decode
        // invalidated -- smartV2 folds no hash and withdraws no pair), then the completion of
        // the last word: the upload compared with smartV2's view of micro memory (what
        // SmartV2CompleteUpload's TakeChangedWords compares) -- unchanged, it only ends the
        // upload batch; changed, the managed completion (NativeVif1MpgComplete), called here
        // when the emitted walk called the parser (SchedulerNative[5]) and otherwise recorded
        // for the managed caller to run as the parser returns after it. Left to managed
        // code before the first write: not smartV2 / VU1 on its thread / an EE upload in
        // flight / a start queued / VU1 busy (the command waits). A payload that runs past
        // this transfer is taken as far as it goes and the command left open; the emitted
        // walk's DirectLoop finishes it. RAX the command, RDI its index, R15D its slot.
        private static void EmitMpg(X64Emitter x, List<int> exits)
        {
            const int SpillMpgWords = SpillWords, SpillMpgStart = SpillWordIndex, SpillSlotsSave = SpillDone;
            x.MovReg64Imm64(R8, (long)Vif.SchedulerNative);
            x.CmpMem32Imm8(R8, 8, 3); exits.Add(x.JnzRel32Placeholder());   // smartV2
            x.CmpMem32Imm8(R8, 12, 0); exits.Add(x.JnzRel32Placeholder());  // VU1 thread
            x.CmpMem32Imm8(R8, 16, 0); exits.Add(x.JgeRel32Placeholder());  // EE upload in flight
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.QueuedVuCount)), 0); exits.Add(x.JnzRel32Placeholder());
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Regs);
            x.Mov32(RCX, RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.VPU_STAT)));
            x.Test32Imm(RCX, 0x100); exits.Add(x.JnzRel32Placeholder());
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(RDX, Vr(nameof(Vu1.RuntimeState.Running)), 0); exits.Add(x.JnzRel32Placeholder());
            // R9D = payload words: NUM (0 = 256) instructions of two words.
            x.MovReg32Reg32(R9, RAX);
            x.Shr32Imm(R9, 16);
            x.And32Imm(R9, 0xFF);
            x.MovReg32Imm32(R10, 256);
            x.Cmp32Imm(R9, 0);
            x.Cmove32RegReg(R9, R10);
            x.Shl32Imm(R9, 1);
            x.MovReg32Reg32(R10, RDI);
            x.Add32RegReg(R10, R9);
            x.Cmp32RegReg(R10, R12);                                     // last payload word < total
            int partial = x.JgeRel32Placeholder();


            // ---- taken ----
            x.MovMem32(RBP, SpillCommand, RAX);
            x.MovMem32(RBP, SpillMpgWords, R9);
            x.MovReg32Reg32(R8, RAX);
            x.And32Imm(R8, 0xFFFF);
            x.Shl32Imm(R8, 1);
            x.And32Imm(R8, 0xFFF);                                       // first word
            x.MovMem32(RBP, SpillMpgStart, R8);
            // The words, two at a time (a pair: the start is even): stored, the pair's decode
            // invalidated, the difference from smartV2's view gathered in R11. RDI and R12 are
            // spilled for the loop; micro memory wraps once at most (a second segment from 0).
            int icacheStride = Marshal.SizeOf<Vu1.VU_ICacheEntry>();
            int validOffset = (int)Marshal.OffsetOf<Vu1.VU_ICacheEntry>(nameof(Vu1.VU_ICacheEntry.Valid));
            x.MovMem64(RBP, SpillKernel, RDI);
            x.MovMem64(RBP, SpillSlotsSave, R12);
            x.MovReg32Reg32(R10, RDI);
            x.Add32Imm(R10, 1);
            x.Lea64BaseIndexScale4(R10, RSI, R10);                       // R10 = the first payload word
            x.Shr32Imm(R8, 1);                                           // R8D = the first pair
            x.Shr32Imm(R9, 1);                                           // R9D = pairs
            x.Xor32RegReg(R11, R11);
            x.MovReg32Imm32(RAX, 0x800);
            x.Sub32RegReg(RAX, R8);
            x.Cmp32RegReg(RAX, R9);
            x.Cmovg32RegReg(RAX, R9);                                    // the first segment
            x.Sub32RegReg(R9, RAX);                                      // what wraps to pair 0
            x.MovReg64Reg64(R12, R8);
            x.Shl64Imm(R12, 3);
            x.MovReg64Imm64(RCX, (long)VuSyncContext.Vu1Code);
            x.Add64RegReg(RCX, R12);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Seen);
            x.Add64RegReg(RDX, R12);
            x.Imul64RegRegImm32(RDI, R8, icacheStride);
            x.MovReg64Imm64(R12, (long)VuSyncContext.Vu1ICache + validOffset);
            x.Add64RegReg(RDI, R12);
            x.MovReg32Reg32(R8, RAX);
            int pairLoop = x.Position;
            x.Mov64(RAX, R10, 0);
            x.MovMem64(RCX, 0, RAX);                                     // code
            x.Xor64(RAX, RDX, 0);
            x.Or64RegReg(R11, RAX);                                      // differs from the view
            x.MovMem8Imm8(RDI, 0, 0);                                    // VU_ICache[pair].Valid
            x.Add64Imm(R10, 8);
            x.Add64Imm(RCX, 8);
            x.Add64Imm(RDX, 8);
            x.Add64Imm(RDI, icacheStride);
            x.Sub32Imm(R8, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), pairLoop);
            x.Test32Imm(R9, -1);
            int copied = x.JzRel32Placeholder();
            x.MovReg64Imm64(RCX, (long)VuSyncContext.Vu1Code);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Seen);
            x.MovReg64Imm64(RDI, (long)VuSyncContext.Vu1ICache + validOffset);
            x.MovReg32Reg32(R8, R9);
            x.Xor32RegReg(R9, R9);
            x.PatchRel32(x.JmpRel32Placeholder(), pairLoop);
            x.PatchRel32(copied, x.Position);
            x.Mov64(RDI, RBP, SpillKernel);
            x.Mov64(R12, RBP, SpillSlotsSave);

            // ---- ProcessCommand's and the payload's state ----
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32Imm(RDX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RDX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), 0x4A);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Num)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsIdle);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingCommandWords)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PayloadIndex)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingMpg)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.MpgWordsRemaining)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingUnpack)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.UnpackWordsRemaining)), 0);
            x.Mov32(RDX, RBP, SpillMpgStart);
            x.Add32(RDX, RBP, SpillMpgWords);
            x.And32Imm(RDX, 0xFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.MpgWordIndex)), RDX);
            // The last payload word's slot (its ProcessWord).
            x.MovReg32Reg32(R9, RDI);
            x.Add32(R9, RBP, SpillMpgWords);
            EmitSlot(x, RDX, R9, 0, R10);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.ActiveWordInQword)), RDX);
            x.Add32Imm(RDX, 1);
            x.And32Imm(RDX, 3);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.StreamWordOffset)), RDX);

            // ---- the completion ----
            x.Test64RegReg(R11, R11);
            int changed = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)VuSyncContext.BatchRegion);
            x.MovMem32Imm32(RAX, 0, -1);                                 // the upload batch ends
            int completed = x.JmpRel32Placeholder();
            x.PatchRel32(changed, x.Position);
            // Changed: the catalog's completion (SmartV2Native's CompleteUpload) -- no EE
            // upload is in flight (tested before the first write), so it is the whole of it.
            x.Mov32(RCX, RBP, SpillMpgStart);
            x.Mov32(RDX, RBP, SpillMpgWords);
            x.MovReg64Imm64(RAX, VuSyncContext.Vu1CatalogComplete);
            x.CallReg(RAX);
            x.PatchRel32(completed, x.Position);
            x.Mov32(RAX, RBP, SpillMpgWords);
            x.Add32RegReg(RDI, RAX);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());

            // ---- a payload that runs past this transfer ----
            // ProcessCommand's MPG, and the payload words that are here (WriteVuCodeWords),
            // with the command left open for the next transfer: what ProcessWord leaves
            // after the transfer's last word. The emitted walk's DirectLoop finishes it.
            x.PatchRel32(partial, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.MovReg32Reg32(R11, RAX);
            x.And32Imm(R11, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), R11);
            x.Shl32Imm(R11, 1);
            x.And32Imm(R11, 0xFFF);                                      // R11D = the first word
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 16);
            x.And32Imm(RCX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RCX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), 0x4A);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingMpg)), 1);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsWait);
            x.MovReg32Reg32(R10, R12);
            x.Sub32RegReg(R10, RDI);
            x.Sub32Imm(R10, 1);                                          // R10D = payload words here
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PayloadIndex)), R10);
            x.Sub32RegReg(R9, R10);                                      // the words still to come
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.MpgWordsRemaining)), R9);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommandWords)), R9);
            // NUM: the command's own field, or after payload words UpdatePayloadNum's
            // instructions outstanding (a half-received one counted).
            x.Test32RegReg(R10, R10);
            int noWords = x.JzRel32Placeholder();
            x.MovReg32Reg32(RCX, R9);
            x.Add32Imm(RCX, 1);
            x.Shr32Imm(RCX, 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RCX);
            x.MovReg32Reg32(R8, RDI);
            x.Add32Imm(R8, 1);
            x.Lea64BaseIndexScale4(R8, RSI, R8);
            EmitMpgWordRun(x);
            int wordsDone = x.JmpRel32Placeholder();
            x.PatchRel32(noWords, x.Position);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RCX);
            x.PatchRel32(wordsDone, x.Position);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.MpgWordIndex)), R11);
            // The slot of the transfer's last word (the command's when no payload is here).
            x.MovReg32Reg32(R9, R12);
            x.Sub32Imm(R9, 1);
            EmitSlot(x, RDX, R9, 0, R10);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.ActiveWordInQword)), RDX);
            x.Add32Imm(RDX, 1);
            x.And32Imm(RDX, 3);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.StreamWordOffset)), RDX);
            x.MovReg32Reg32(RDI, R12);
            exits.Add(x.JmpRel32Placeholder());
        }

        // MPG payload words, R10D of them (> 0) from R8, stored to VU1 micro memory from word
        // R11D on (wrapping at its end), each one's pair decode invalidated: WriteVuCodeWords
        // outside smartVU and the CD cache. Leaves R11D the word after the run. RAX, RCX,
        // RDX, R8, R9, R10 scratch.
        internal static void EmitMpgWordRun(X64Emitter x)
        {
            int icacheStride = Marshal.SizeOf<Vu1.VU_ICacheEntry>();
            int validOffset = (int)Marshal.OffsetOf<Vu1.VU_ICacheEntry>(nameof(Vu1.VU_ICacheEntry.Valid));
            x.MovReg64Imm64(RCX, (long)VuSyncContext.Vu1Code);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1ICache + validOffset);
            int loop = x.Position;
            x.Mov32(RAX, R8, 0);
            x.MovMem32BaseIndexScale4(RCX, R11, RAX);
            x.MovReg32Reg32(R9, R11);
            x.Shr32Imm(R9, 1);
            x.Imul64RegRegImm32(R9, R9, icacheStride);
            x.MovMem8Imm8BaseIndex(RDX, R9, 0);
            x.Add64Imm(R8, 4);
            x.Add32Imm(R11, 1);
            x.And32Imm(R11, 0xFFF);
            x.Sub32Imm(R10, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), loop);
        }

        // ---- MPG (VIF0, VU0 on smartV2): EmitMpg with VU0's micro memory (0x400 words), its
        // decode cache, smartV2's view of it and its upload batch; VU0's busy bit the wait. ----
        private static void EmitMpgVu0(X64Emitter x, List<int> exits)
        {
            const int SpillMpgWords = SpillWords, SpillMpgStart = SpillWordIndex, SpillSlotsSave = SpillDone;
            x.MovReg64Imm64(R8, (long)Vif.SchedulerNative);
            x.CmpMem32Imm8(R8, 24, 3); exits.Add(x.JnzRel32Placeholder());  // VU0 smartV2
            x.CmpMem32Imm8(R8, 16, 0); exits.Add(x.JgeRel32Placeholder());  // EE upload in flight
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.QueuedVuCount)), 0); exits.Add(x.JnzRel32Placeholder());
            // vuBlocked: VU0's busy bit (ProcessCommand's waitsForVu test for VIF0).
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0VpuStat);
            x.Mov32(RCX, RDX, 0);
            x.Test32Imm(RCX, 0x01); exits.Add(x.JnzRel32Placeholder());
            // R9D = payload words: NUM (0 = 256) instructions of two words.
            x.MovReg32Reg32(R9, RAX);
            x.Shr32Imm(R9, 16);
            x.And32Imm(R9, 0xFF);
            x.MovReg32Imm32(R10, 256);
            x.Cmp32Imm(R9, 0);
            x.Cmove32RegReg(R9, R10);
            x.Shl32Imm(R9, 1);
            x.MovReg32Reg32(R10, RDI);
            x.Add32RegReg(R10, R9);
            x.Cmp32RegReg(R10, R12);                                     // last payload word < total
            int partial = x.JgeRel32Placeholder();


            // ---- taken ----
            x.MovMem32(RBP, SpillCommand, RAX);
            x.MovMem32(RBP, SpillMpgWords, R9);
            x.MovReg32Reg32(R8, RAX);
            x.And32Imm(R8, 0xFFFF);
            x.Shl32Imm(R8, 1);
            x.And32Imm(R8, 0x3FF);                                       // first word
            x.MovMem32(RBP, SpillMpgStart, R8);
            // The words, two at a time (a pair: the start is even): stored, the pair's decode
            // invalidated, the difference from smartV2's view gathered in R11. RDI and R12 are
            // spilled for the loop; micro memory wraps once at most (a second segment from 0).
            int icacheStride = Marshal.SizeOf<PX86.PS2Emulator.VU.VU0.VU0.VU_ICacheEntry>();
            int validOffset = (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.VU_ICacheEntry>(nameof(PX86.PS2Emulator.VU.VU0.VU0.VU_ICacheEntry.Valid));
            x.MovMem64(RBP, SpillKernel, RDI);
            x.MovMem64(RBP, SpillSlotsSave, R12);
            x.MovReg32Reg32(R10, RDI);
            x.Add32Imm(R10, 1);
            x.Lea64BaseIndexScale4(R10, RSI, R10);                       // R10 = the first payload word
            x.Shr32Imm(R8, 1);                                           // R8D = the first pair
            x.Shr32Imm(R9, 1);                                           // R9D = pairs
            x.Xor32RegReg(R11, R11);
            x.MovReg32Imm32(RAX, 0x200);
            x.Sub32RegReg(RAX, R8);
            x.Cmp32RegReg(RAX, R9);
            x.Cmovg32RegReg(RAX, R9);                                    // the first segment
            x.Sub32RegReg(R9, RAX);                                      // what wraps to pair 0
            x.MovReg64Reg64(R12, R8);
            x.Shl64Imm(R12, 3);
            x.MovReg64Imm64(RCX, (long)VuSyncContext.Vu0Code);
            x.Add64RegReg(RCX, R12);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0Seen);
            x.Add64RegReg(RDX, R12);
            x.Imul64RegRegImm32(RDI, R8, icacheStride);
            x.MovReg64Imm64(R12, (long)VuSyncContext.Vu0ICache + validOffset);
            x.Add64RegReg(RDI, R12);
            x.MovReg32Reg32(R8, RAX);
            int pairLoop = x.Position;
            x.Mov64(RAX, R10, 0);
            x.MovMem64(RCX, 0, RAX);                                     // code
            x.Xor64(RAX, RDX, 0);
            x.Or64RegReg(R11, RAX);                                      // differs from the view
            x.MovMem8Imm8(RDI, 0, 0);                                    // VU_ICache[pair].Valid
            x.Add64Imm(R10, 8);
            x.Add64Imm(RCX, 8);
            x.Add64Imm(RDX, 8);
            x.Add64Imm(RDI, icacheStride);
            x.Sub32Imm(R8, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), pairLoop);
            x.Test32Imm(R9, -1);
            int copied = x.JzRel32Placeholder();
            x.MovReg64Imm64(RCX, (long)VuSyncContext.Vu0Code);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0Seen);
            x.MovReg64Imm64(RDI, (long)VuSyncContext.Vu0ICache + validOffset);
            x.MovReg32Reg32(R8, R9);
            x.Xor32RegReg(R9, R9);
            x.PatchRel32(x.JmpRel32Placeholder(), pairLoop);
            x.PatchRel32(copied, x.Position);
            x.Mov64(RDI, RBP, SpillKernel);
            x.Mov64(R12, RBP, SpillSlotsSave);

            // ---- ProcessCommand's and the payload's state ----
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32Imm(RDX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RDX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), 0x4A);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Num)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsIdle);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingCommandWords)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PayloadIndex)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingMpg)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.MpgWordsRemaining)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingUnpack)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.UnpackWordsRemaining)), 0);
            x.Mov32(RDX, RBP, SpillMpgStart);
            x.Add32(RDX, RBP, SpillMpgWords);
            x.And32Imm(RDX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.MpgWordIndex)), RDX);
            // The last payload word's slot (its ProcessWord).
            x.MovReg32Reg32(R9, RDI);
            x.Add32(R9, RBP, SpillMpgWords);
            EmitSlot(x, RDX, R9, 0, R10);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.ActiveWordInQword)), RDX);
            x.Add32Imm(RDX, 1);
            x.And32Imm(RDX, 3);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.StreamWordOffset)), RDX);

            // ---- the completion ----
            x.Test64RegReg(R11, R11);
            int changed = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)VuSyncContext.Vu0BatchRegion);
            x.MovMem32Imm32(RAX, 0, -1);                                 // the upload batch ends
            int completed = x.JmpRel32Placeholder();
            x.PatchRel32(changed, x.Position);
            x.Mov32(RCX, RBP, SpillMpgStart);
            x.Mov32(RDX, RBP, SpillMpgWords);
            x.MovReg64Imm64(RAX, (long)Vif.SchedulerNative);
            x.CmpMem32Imm8(RAX, 20, 0);
            int recordCompletion = x.JzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)Vif.NativeVif0MpgCompleteEntry);
            x.CallReg(RAX);
            int calledCompletion = x.JmpRel32Placeholder();
            // A managed caller (SchedulerNative[5] clear) called the parser without a GC
            // transition and cannot be called back: the completion is recorded, and the
            // caller runs it as the parser returns -- right after this MPG, before anything
            // else reaches micro memory or smartV2 (Vif.CompletePendingMpg).
            x.PatchRel32(recordCompletion, x.Position);
            x.MovReg64Imm64(RAX, (long)Vif.PendingMpgCompletion);
            x.MovMem32(RAX, 4, RCX);
            x.MovMem32(RAX, 8, RDX);
            x.MovMem32Imm32(RAX, 0, 2);                                   // VIF0's
            x.PatchRel32(completed, x.Position);
            x.PatchRel32(calledCompletion, x.Position);
            x.Mov32(RAX, RBP, SpillMpgWords);
            x.Add32RegReg(RDI, RAX);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());

            // ---- a payload that runs past this transfer ----
            // ProcessCommand's MPG, and the payload words that are here (WriteVuCodeWords),
            // with the command left open for the next transfer: what ProcessWord leaves
            // after the transfer's last word. The emitted walk's DirectLoop finishes it.
            x.PatchRel32(partial, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.MovReg32Reg32(R11, RAX);
            x.And32Imm(R11, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), R11);
            x.Shl32Imm(R11, 1);
            x.And32Imm(R11, 0x3FF);                                      // R11D = the first word
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 16);
            x.And32Imm(RCX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RCX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), 0x4A);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingMpg)), 1);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsWait);
            x.MovReg32Reg32(R10, R12);
            x.Sub32RegReg(R10, RDI);
            x.Sub32Imm(R10, 1);                                          // R10D = payload words here
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PayloadIndex)), R10);
            x.Sub32RegReg(R9, R10);                                      // the words still to come
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.MpgWordsRemaining)), R9);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommandWords)), R9);
            // NUM: the command's own field, or after payload words UpdatePayloadNum's
            // instructions outstanding (a half-received one counted).
            x.Test32RegReg(R10, R10);
            int noWords = x.JzRel32Placeholder();
            x.MovReg32Reg32(RCX, R9);
            x.Add32Imm(RCX, 1);
            x.Shr32Imm(RCX, 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RCX);
            x.MovReg32Reg32(R8, RDI);
            x.Add32Imm(R8, 1);
            x.Lea64BaseIndexScale4(R8, RSI, R8);
            EmitMpgWordRunVu0(x);
            int wordsDone = x.JmpRel32Placeholder();
            x.PatchRel32(noWords, x.Position);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RCX);
            x.PatchRel32(wordsDone, x.Position);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.MpgWordIndex)), R11);
            // The slot of the transfer's last word (the command's when no payload is here).
            x.MovReg32Reg32(R9, R12);
            x.Sub32Imm(R9, 1);
            EmitSlot(x, RDX, R9, 0, R10);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.ActiveWordInQword)), RDX);
            x.Add32Imm(RDX, 1);
            x.And32Imm(RDX, 3);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.StreamWordOffset)), RDX);
            x.MovReg32Reg32(RDI, R12);
            exits.Add(x.JmpRel32Placeholder());
        }

        // MPG payload words, R10D of them (> 0) from R8, stored to VU0 micro memory from word
        // R11D on (wrapping at its end), each one's pair decode invalidated: WriteVuCodeWords
        // outside smartVU and the CD cache. Leaves R11D the word after the run. RAX, RCX,
        // RDX, R8, R9, R10 scratch.
        internal static void EmitMpgWordRunVu0(X64Emitter x)
        {
            int icacheStride = Marshal.SizeOf<PX86.PS2Emulator.VU.VU0.VU0.VU_ICacheEntry>();
            int validOffset = (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.VU_ICacheEntry>(nameof(PX86.PS2Emulator.VU.VU0.VU0.VU_ICacheEntry.Valid));
            x.MovReg64Imm64(RCX, (long)VuSyncContext.Vu0Code);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu0ICache + validOffset);
            int loop = x.Position;
            x.Mov32(RAX, R8, 0);
            x.MovMem32BaseIndexScale4(RCX, R11, RAX);
            x.MovReg32Reg32(R9, R11);
            x.Shr32Imm(R9, 1);
            x.Imul64RegRegImm32(R9, R9, icacheStride);
            x.MovMem8Imm8BaseIndex(RDX, R9, 0);
            x.Add64Imm(R8, 4);
            x.Add32Imm(R11, 1);
            x.And32Imm(R11, 0x3FF);
            x.Sub32Imm(R10, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), loop);
        }

        // Whether the unit's VU micro memory (VU1's, or with unit 0 VU0's) over R9D pairs from
        // pair R8D (wrapping) still holds what smartV2 last saw there (SmartV2CompleteUpload's
        // TakeChangedWords): a difference jumps to one of differs. RAX, RCX, R8, R9, R10, R11 scratch.
        internal static void EmitMpgRangeMatches(X64Emitter x, List<int> differs, int unit = 1)
        {
            x.MovReg64Imm64(R10, unit == 0 ? (long)VuSyncContext.Vu0Code : (long)VuSyncContext.Vu1Code);
            x.MovReg64Imm64(R11, unit == 0 ? (long)VuSyncContext.Vu0Seen : (long)VuSyncContext.Seen);
            int loop = x.Position;
            x.Mov64BaseIndexScale8Disp32(RAX, R10, R8, 0);
            x.Mov64BaseIndexScale8Disp32(RCX, R11, R8, 0);
            x.Cmp64RegReg(RAX, RCX);
            differs.Add(x.JnzRel32Placeholder());
            x.Add32Imm(R8, 1);
            x.And32Imm(R8, unit == 0 ? 0x1FF : 0x7FF);
            x.Sub32Imm(R9, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), loop);
        }

        // ProcessWord's prologue: activeWordInQword = slot, streamWordOffset = slot + 1.
        private static void EmitWordSlot(X64Emitter x)
        {
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.ActiveWordInQword)), R15);
            x.MovReg32Reg32(RAX, R15);
            x.Add32Imm(RAX, 1);
            x.And32Imm(RAX, 3);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.StreamWordOffset)), RAX);
        }

        // R10D = 1 when the GIF paths the command tests are busy (R9 = GifRuntimeState*):
        // IsPath1Or2BusySynchronous, or with anyPath IsAnyPathBusy.
        private static void EmitGifBusy(X64Emitter x, bool anyPath)
        {
            var busy = new List<int>();
            x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.PendingPath1Publications)), 0); busy.Add(x.JnzRel32Placeholder());
            for (int p = 1; p <= 2; p++)
            {
                if (p == 1) { x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path1StagedPending)), 0); busy.Add(x.JnzRel32Placeholder()); }
                x.CmpMem32Imm8(R9, Gr(p == 1 ? nameof(GifRuntimeState.Path1Count) : nameof(GifRuntimeState.Path2Count)), 0);
                busy.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gp(p, nameof(GifPathNative.ExpectingTag)), 0);
                int atTag = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R9, Gp(p, nameof(GifPathNative.Nloop)), 0);
                busy.Add(x.JnzRel32Placeholder());
                x.PatchRel32(atTag, x.Position);
            }
            var idle = new List<int>();
            if (anyPath)
            {
                // PATH3 busy, unless blocked: ((M3R && !active) || (M3P && !active)), with
                // active = Regs != 0 && (!ExpectingTag || !Eop).
                var p3Busy = new List<int>();
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3Count)), 0); p3Busy.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3ExpectingTag)), 0);
                idle.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gp(3, nameof(GifPathNative.Nloop)), 0);
                idle.Add(x.JzRel32Placeholder());
                x.PatchRel32(x.JmpRel32Placeholder(), x.Position + 0);   // fall into the PATH3 test
                foreach (int j in p3Busy) x.PatchRel32(j, x.Position);
                // active?
                x.CmpMem32Imm8(R9, Gp(3, nameof(GifPathNative.Regs)), 0);
                int inactive = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3ExpectingTag)), 0);
                busy.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3Eop)), 0);
                busy.Add(x.JzRel32Placeholder());
                x.PatchRel32(inactive, x.Position);
                x.Mov32(RAX, R9, Gr(nameof(GifRuntimeState.Mode)));
                x.Test32Imm(RAX, 1);
                idle.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3MaskedByVif)), 0);
                idle.Add(x.JnzRel32Placeholder());
                busy.Add(x.JmpRel32Placeholder());
            }
            else
            {
                idle.Add(x.JmpRel32Placeholder());
            }
            foreach (int j in busy) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(R10, 1);
            foreach (int j in idle) x.PatchRel32(j, x.Position);
        }
    }
}
