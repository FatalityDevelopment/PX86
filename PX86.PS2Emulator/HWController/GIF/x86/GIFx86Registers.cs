using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using Gs = PX86.PS2Emulator.GS.PS2Vulkan;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The GIF's registers, as native code: the EE load / store paths' GIF classes land here.
    //
    //  uint GifLoad(uint offset)               ECX the HW offset (0x3000..0x30A0, 0x6000)
    //  void GifStore(uint offset, uint value)  ECX the HW offset, EDX the (merged) word
    //
    //  Loads: CTRL, MODE, STAT (a pending FQC latch retires with a commit, the value read
    //  before it), the TAG/CNT words while stopped, the register file otherwise. Stores:
    //  CTRL (RST: the GS told, the GIF reset; else the stop state and a commit), MODE (an
    //  IMT release drains and resumes DMA2), the FIFO words (a full qword goes to PATH3),
    //  the read-only registers ignored, the register file otherwise.
    // ======================================================================================
    internal static unsafe partial class GIFx86
    {
        internal static readonly long* GifLoadCell = (long*)NativeMemory.AllocZeroed(8);
        internal static readonly long* GifStoreCell = (long*)NativeMemory.AllocZeroed(8);
        private static bool _registersBuilt;

        [UnmanagedCallersOnly] private static void GsNotifyGifReset() => Gs.instance?.NotifyGifReset();

        private static int Gf(string n) => (int)Marshal.OffsetOf<GifRuntimeState>(n);

        internal static void BuildRegisters()
        {
            if (_registersBuilt)
                return;
            _registersBuilt = true;
            X64Emitter x = new X64Emitter();
            long hwRegs = (long)Memory.X86.HwRegisterFile.Ee;
            const uint StatStop = 1u << 3;

            // ================= uint GifLoad(ECX offset) =================
            int eLoad = x.Position;
            {
                var ret = new List<int>();
                x.Push(R15);
                x.SubRspImm32(32);
                x.Xor32RegReg(RAX, RAX);
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());   // no GIF: 0
                x.And32Imm(RCX, 0xFFFF);
                x.Mov32(RAX, R15, Gf(nameof(GifRuntimeState.Stat)));          // the snapshot
                void Case(int offset, Action body)
                {
                    x.Cmp32Imm(RCX, offset);
                    int next = x.JnzRel32Placeholder();
                    body();
                    ret.Add(x.JmpRel32Placeholder());
                    x.PatchRel32(next, x.Position);
                }
                Case(0x3000, () => x.Mov32(RAX, R15, Gf(nameof(GifRuntimeState.Ctrl))));
                Case(0x3010, () => x.Mov32(RAX, R15, Gf(nameof(GifRuntimeState.Mode))));
                Case(0x3020, () =>
                {
                    x.CmpMem32Imm8(R15, P1.PendingFifoQwc, 0);
                    int noLatch = x.JzRel32Placeholder();
                    x.MovReg32Reg32(R8, RAX);                                    // the commit is leaf code on RAX/RCX/RDX
                    x.MovMem32Imm32(R15, P1.PendingFifoQwc, 0);
                    EmitCommitStatMaybeBatched(x);
                    x.MovReg32Reg32(RAX, R8);
                    x.PatchRel32(noLatch, x.Position);
                });
                // The TAG and CNT words read back only while the GIF is stopped.
                (int reg, int field)[] stoppedOnly =
                {
                    (0x3040, Gf(nameof(GifRuntimeState.Tag))), (0x3050, Gf(nameof(GifRuntimeState.Tag)) + 4),
                    (0x3060, Gf(nameof(GifRuntimeState.Tag)) + 8), (0x3070, Gf(nameof(GifRuntimeState.Tag)) + 12),
                    (0x3080, Gf(nameof(GifRuntimeState.Cnt))), (0x3090, Gf(nameof(GifRuntimeState.P3cnt))),
                    (0x30A0, Gf(nameof(GifRuntimeState.P3tag))),
                };
                foreach (var (reg, field) in stoppedOnly)
                {
                    Case(reg, () =>
                    {
                        x.Test32Imm(RAX, (int)StatStop);
                        int running = x.JzRel32Placeholder();
                        x.Mov32(RAX, R15, field);
                        int read = x.JmpRel32Placeholder();
                        x.PatchRel32(running, x.Position);
                        x.Xor32RegReg(RAX, RAX);
                        x.PatchRel32(read, x.Position);
                    });
                }
                // Anything else: the register file.
                x.MovReg64Imm64(RDX, hwRegs);
                x.Mov32BaseIndexDisp(RAX, RDX, RCX, 0);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // ================= void GifStore(ECX offset, EDX value) =================
            int eStore = x.Position;
            {
                var ret = new List<int>();
                x.Push(RBX); x.Push(RSI); x.Push(R15);
                x.SubRspImm32(32);                                              // 8 + 24 + 32: aligned
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                x.And32Imm(RCX, 0xFFFF);
                x.MovReg32Reg32(RBX, RDX);
                int ctrlOff = Gf(nameof(GifRuntimeState.Ctrl)), modeOff = Gf(nameof(GifRuntimeState.Mode));

                // ---- CTRL ----
                x.Cmp32Imm(RCX, 0x3000);
                int notCtrl = x.JnzRel32Placeholder();
                {
                    x.MovReg32Reg32(RAX, RBX);
                    x.And32Imm(RAX, 9);
                    x.MovMem32(R15, ctrlOff, RAX);
                    x.Test32Imm(RBX, 1);
                    int noReset = x.JzRel32Placeholder();
                    x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<void>)&GsNotifyGifReset);
                    x.CallReg(RAX);
                    EmitGifReset(x);
                    ret.Add(x.JmpRel32Placeholder());
                    x.PatchRel32(noReset, x.Position);
                    // RefreshStoppedState: a SIGNAL stall or CTRL.PSE.
                    x.Mov32(RAX, R15, P1.SignalStalled);
                    x.Mov32(RCX, R15, ctrlOff);
                    x.Shr32Imm(RCX, 3);
                    x.And32Imm(RCX, 1);
                    x.Or32RegReg(RAX, RCX);
                    x.MovMem32(R15, P1.Stopped, RAX);
                    EmitCommitStatMaybeBatched(x);
                    ret.Add(x.JmpRel32Placeholder());
                }
                x.PatchRel32(notCtrl, x.Position);

                // ---- MODE ----
                x.Cmp32Imm(RCX, 0x3010);
                int notMode = x.JnzRel32Placeholder();
                {
                    x.Mov32(RSI, R15, modeOff);                                 // the old mode
                    x.MovReg32Reg32(RAX, RBX);
                    x.And32Imm(RAX, 5);
                    x.MovMem32(R15, modeOff, RAX);
                    EmitCommitStatMaybeBatched(x);
                    x.Test32Imm(RSI, 1); ret.Add(x.JzRel32Placeholder());
                    x.Test32Imm(RBX, 1); ret.Add(x.JnzRel32Placeholder());
                    // IMT released: the drain, then DMA2.
                    x.MovReg32Imm32(RCX, int.MaxValue);
                    x.MovReg64Imm64(RAX, (long)(Path3Cells + 5));
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.MovReg32Imm32(RCX, 2);
                    x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
                    x.CallReg(RAX);
                    ret.Add(x.JmpRel32Placeholder());
                }
                x.PatchRel32(notMode, x.Position);

                // ---- the FIFO's words ----
                x.MovReg32Reg32(RAX, RCX);
                x.Sub32Imm(RAX, 0x6000);
                x.Cmp32Imm(RAX, 0x10);
                int notFifo = x.JaeRel32Placeholder();
                {
                    int words = Gf(nameof(GifRuntimeState.FifoWords)), masks = Gf(nameof(GifRuntimeState.FifoByteMask));
                    x.Shr32Imm(RAX, 2);
                    x.And32Imm(RAX, 3);
                    x.Lea64(RDX, R15, words);
                    x.MovMem32BaseIndexScale4Disp32(RDX, RAX, 0, RBX);
                    x.Lea64(RDX, R15, masks);
                    x.MovMem32BaseIndexScale4Imm32(RDX, RAX, 0xF);
                    // TryFlushFifoWords: every byte of the qword written.
                    x.Mov32(RAX, R15, masks);
                    x.And32(RAX, R15, masks + 4);
                    x.And32(RAX, R15, masks + 8);
                    x.And32(RAX, R15, masks + 12);
                    x.And32Imm(RAX, 0xF);
                    x.Cmp32Imm(RAX, 0xF); ret.Add(x.JnzRel32Placeholder());
                    x.Mov64(RCX, R15, words);                                   // w1:w0
                    x.Mov64(RDX, R15, words + 8);                               // w3:w2
                    x.Xor32RegReg(RAX, RAX);
                    x.MovMem64(R15, words, RAX);
                    x.MovMem64(R15, words + 8, RAX);
                    x.MovMem64(R15, masks, RAX);
                    x.MovMem64(R15, masks + 8, RAX);
                    x.MovReg64Imm64(RAX, (long)(Path3Cells + 11));             // EnqueuePath3Qword
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    ret.Add(x.JmpRel32Placeholder());
                }
                x.PatchRel32(notFifo, x.Position);

                // ---- STAT, the TAG/CNT words: read-only ----
                foreach (int ro in new[] { 0x3020, 0x3040, 0x3050, 0x3060, 0x3070, 0x3080, 0x3090, 0x30A0 })
                {
                    x.Cmp32Imm(RCX, ro);
                    ret.Add(x.JeRel32Placeholder());
                }
                // Anything else: the register file.
                x.MovReg64Imm64(RDX, hwRegs);
                x.MovMem32BaseIndexDisp(RDX, RCX, 0, RBX);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "GIF registers", new[] { "load", "store" }, new[] { eLoad, eStore });
            GifLoadCell[0] = (long)code + eLoad;
            GifStoreCell[0] = (long)code + eStore;
        }

        // Gif.Reset() (rings emptied, not released), R15 the state: every register, the
        // rings, the three path parsers, the FIFO's partial qword, then the commit.
        private static void EmitGifReset(X64Emitter x)
        {
            string[] zero32 =
            {
                nameof(GifRuntimeState.Ctrl), nameof(GifRuntimeState.Mode), nameof(GifRuntimeState.Stat),
                nameof(GifRuntimeState.NoRenderSink), nameof(GifRuntimeState.DisabledPathMask),
                nameof(GifRuntimeState.StatCommitBatchDepth), nameof(GifRuntimeState.StatCommitPending),
                nameof(GifRuntimeState.Path2StagedPending), nameof(GifRuntimeState.InlineDrainInProgress),
                nameof(GifRuntimeState.SignalSchedulerYieldPending), nameof(GifRuntimeState.Path3DrainWake),
                nameof(GifRuntimeState.Path1StagedPending), nameof(GifRuntimeState.PendingPresentCommand),
                nameof(GifRuntimeState.Cnt), nameof(GifRuntimeState.P3cnt), nameof(GifRuntimeState.P3tag),
                nameof(GifRuntimeState.FifoQwc), nameof(GifRuntimeState.PendingFifoQwc),
                nameof(GifRuntimeState.Path3StatusPending), nameof(GifRuntimeState.Stopped),
                nameof(GifRuntimeState.Path3MaskedByVif), nameof(GifRuntimeState.Path1Queued),
                nameof(GifRuntimeState.Path2Queued), nameof(GifRuntimeState.Path3Queued),
                nameof(GifRuntimeState.ActivePath), nameof(GifRuntimeState.SignalStalled),
                nameof(GifRuntimeState.Vif1ResumePending), nameof(GifRuntimeState.PresentDmaResumeScheduled),
                nameof(GifRuntimeState.Path1Head), nameof(GifRuntimeState.Path1Tail), nameof(GifRuntimeState.Path1Count),
                nameof(GifRuntimeState.Path2Head), nameof(GifRuntimeState.Path2Tail), nameof(GifRuntimeState.Path2Count),
                nameof(GifRuntimeState.Path3Head), nameof(GifRuntimeState.Path3Tail), nameof(GifRuntimeState.Path3Count),
                nameof(GifRuntimeState.Path3FinishAfterDrain), nameof(GifRuntimeState.Path2TransferEndPending),
            };
            foreach (string n in zero32)
                x.MovMem32Imm32(R15, Gf(n), 0);
            x.Xor32RegReg(RAX, RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.EnqueueSeq)), RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.RetiredTotal)), RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.Tag)), RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.Tag)) + 8, RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.FifoWords)), RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.FifoWords)) + 8, RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.FifoByteMask)), RAX);
            x.MovMem64(R15, Gf(nameof(GifRuntimeState.FifoByteMask)) + 8, RAX);
            x.LockAndMem32Imm32(R15, Gf(nameof(GifRuntimeState.PendingPath1Publications)), 0);   // Interlocked.Exchange(.., 0)
            x.MovMem64Imm32(R15, Gf(nameof(GifRuntimeState.PresentMark)), -1);
            foreach (string n in new[]
            {
                nameof(GifRuntimeState.CommittedStat), nameof(GifRuntimeState.CommittedCtrl),
                nameof(GifRuntimeState.CommittedMode), nameof(GifRuntimeState.CommittedCnt),
                nameof(GifRuntimeState.CommittedP3cnt), nameof(GifRuntimeState.CommittedP3tag),
            })
                x.MovMem32Imm32(R15, Gf(n), -1);
            for (int i = 0; i < 4; i++)
                x.MovMem32Imm32(R15, Gf(nameof(GifRuntimeState.CommittedTag)) + i * 4, -1);
            x.AddMem64Imm8(R15, Gf(nameof(GifRuntimeState.Path3StatusGeneration)), 1);
            // The three path parsers (GifPathState.Reset).
            int savedBuild = P1.BuildPath;
            for (int p = 1; p <= 3; p++)
            {
                P1.BuildPath = p;
                x.MovMem32Imm32(R15, P1.DecodeKeyValid, 0);
                x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
                x.MovMem32Imm32(R15, P1.Nloop, 0);
                x.MovMem32Imm32(R15, P1.Regs, 0);
                x.MovMem32Imm32(R15, P1.Format, 0);
                x.MovMem32Imm32(R15, P1.Eop, 0);
                x.MovMem64Imm32(R15, P1.RegList, 0);
                x.MovMem32Imm32(R15, P1.RegIndex, 0);
                x.MovMem32Imm32(R15, P1.RegsConsumedInLoop, 0);
                x.MovMem32Imm32(R15, P1.SingleReg, 0);
                x.MovMem32Imm32(R15, P1.BatchablePackedPattern, 0);
                x.MovMem32Imm32(R15, P1.AllAdPattern, 0);
            }
            P1.BuildPath = savedBuild;
            EmitCommitStatMaybeBatched(x);
        }
    }
}
