using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  A VIF FIFO qword stored by the EE, as native code: VifUnit.WriteFifo128 for either
    //  unit, reached straight from the EE store path's quadword store to 0x10004000 /
    //  0x10005000.
    //
    //  void FifoQword(uint* words)   the qword's four words, in order
    //
    //  VIF0 brings VU0 level with the EE first (its smartV2 sync). FQC counts the qword in;
    //  behind retained input, inside CheckQueue's processing or after a launch the qword is
    //  retained, else its words run as ProcessWord runs them: the parser takes every command
    //  it owns straight from the qword (and its payload inside it), a launch or a latched
    //  command retains the words after it, a stall retains the rest. A word the parser
    //  declines, a pending interrupt's latch and an open command's payload word are the
    //  unit's ProcessWord. VIF0 with VU0 not on smartV2 is the managed WriteFifo128.
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        // [0] VIF0's FifoQword, [1] VIF1's (0: not built: the managed store).
        internal static readonly long* FifoCells = (long*)NativeMemory.AllocZeroed(2, 8);
        private const int FFrame = 0x58;

        private static int V0(string f) => (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(f);

        private static void BuildFifo(VifRuntimeState* state, int id, nint parser)
        {
            X64Emitter x = new X64Emitter();
            long stateBase = (long)state;
            long sched = (long)Vif.SchedulerNative;
            long commit = unitCommit[id];
            int maxFqc = state->MaxFqc;
            long processWord = id == 0 ? Vif.NativeVif0ProcessWordEntry : Vif.NativeVif1ProcessWordEntry;
            int sQueueProcessing = Off(nameof(VifRuntimeState.QueueProcessing));
            void Commit() { x.MovReg64Imm64(RAX, commit); x.CallReg(RAX); }
            var managedWhole = new List<int>();
            var done = new List<int>();
            var end = new List<int>();

            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -FFrame);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, stateBase);
            x.MovReg64Reg64(R12, RCX);                                       // the words
            x.MovReg64Imm64(R13, sched);

            if (id == 0)
            {
                // SyncVu0ToEe: VU0 running behind the EE catches up (smartV2's sync).
                long vu0 = (long)VuSyncContext.Vu0Run;
                if ((long)Vif.EeCountAddress == 0)
                    vu0 = 0;
                x.CmpMem32Imm8(R13, 24, 3); managedWhole.Add(x.JnzRel32Placeholder());   // vu0Mode
                if (vu0 == 0)
                    managedWhole.Add(x.JmpRel32Placeholder());
                else
                {
                    x.MovReg64Imm64(RDX, vu0);
                    x.CmpMem32Imm8(RDX, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Running)), 0);
                    int synced = x.JeRel32Placeholder();
                    x.MovReg64Imm64(RAX, (long)Vif.EeCountAddress);
                    x.Mov32(RAX, RAX, 0);
                    x.Sub32(RAX, RDX, V0(nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Count)));
                    int synced2 = x.JleRel32Placeholder();
                    x.MovReg64Imm64(RAX, (long)VuSyncContext.Vu0SmartV2SyncCell);
                    x.Mov64(RAX, RAX, 0);
                    x.Test64RegReg(RAX, RAX); managedWhole.Add(x.JzRel32Placeholder());
                    x.CallReg(RAX);
                    x.PatchRel32(synced, x.Position);
                    x.PatchRel32(synced2, x.Position);
                }
            }
            // FQC counts the qword in; VPS decoding.
            x.Mov32(RAX, RBX, St.Fqc);
            x.Add32Imm(RAX, 1);
            x.MovReg32Imm32(RCX, maxFqc);
            x.Cmp32RegReg(RAX, RCX);
            x.Cmovg32RegReg(RAX, RCX);
            x.MovMem32(RBX, St.Fqc, RAX);
            x.MovMem32Imm32(RBX, St.Vps, 2);
            // Behind retained input, inside CheckQueue's processing or a launch: retained.
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, St.DeferredInputCount);
            int retain = x.JlRel32Placeholder();
            x.Mov32(RAX, RBX, sQueueProcessing);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Cmp32Imm(RAX, 0);
            int noRetain = x.JzRel32Placeholder();
            x.PatchRel32(retain, x.Position);
            x.MovReg64Reg64(RCX, R12);
            x.Xor32RegReg(RDX, RDX);
            x.MovReg32Imm32(R8, 4);
            EmitAppendDeferred(x, stateBase, id);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(noRetain, x.Position);

            // ---- the words, as ProcessWord takes them ----
            x.Xor32RegReg(RDI, RDI);
            int loop = x.Position;
            x.Cmp32Imm(RDI, 4);
            end.Add(x.JgeRel32Placeholder());
            // A stall or a latched command: the rest is retained (ProcessWord's guards, word by word).
            var retainRest = new List<int>();
            x.Mov32(RAX, RBX, St.StalledStop);
            x.Or32(RAX, RBX, St.StalledForceBreak);
            x.Or32(RAX, RBX, St.StalledInterrupt);
            x.Or32(RAX, RBX, St.WaitingExecCommandValid);
            x.Cmp32Imm(RAX, 0);
            retainRest.Add(x.JnzRel32Placeholder());
            // An open command's payload word, or a pending interrupt: ProcessWord.
            var managedWord = new List<int>();
            x.Mov32(RAX, RBX, St.PendingCommandWords);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, St.PendingInterruptStall);
            x.Cmp32Imm(RAX, 0);
            managedWord.Add(x.JnzRel32Placeholder());
            // The parser from this word (its slots from slot 0); [5] set across it so a launch's
            // MPG completion runs in it.
            x.Mov32(RSI, R13, 20);
            x.MovMem32Imm32(R13, 20, 1);
            x.MovReg64Reg64(RCX, R12);
            x.Xor32RegReg(RDX, RDX);
            x.MovReg32Imm32(R8, 4);
            x.MovReg32Reg32(R9, RDI);
            x.MovMem64Imm32(X64Reg.RSP, 0x20, 0);
            x.MovReg64Imm64(RAX, parser);
            x.CallReg(RAX);
            x.MovMem32(R13, 20, RSI);
            x.Cmp32RegReg(RAX, RDI);
            managedWord.Add(x.JeRel32Placeholder());                         // declined: ProcessWord
            x.MovReg32Reg32(RDI, RAX);
            int after = x.JmpRel32Placeholder();
            // ProcessWord(word, slot).
            foreach (int j in managedWord) x.PatchRel32(j, x.Position);
            x.Mov32BaseIndexScale4Disp32(RCX, R12, RDI, 0);
            x.MovReg32Reg32(RDX, RDI);
            x.MovReg32Imm32(R8, -1);
            x.MovReg64Imm64(RAX, processWord);
            x.CallReg(RAX);
            x.Add32Imm(RDI, 1);
            x.PatchRel32(after, x.Position);
            // A launch: the words after it are retained, the launch flag cleared.
            x.CmpMem32Imm8(RBX, St.MicroLaunchJustStarted, 0);
            x.PatchRel32(x.JzRel32Placeholder(), loop);
            x.Cmp32Imm(RDI, 4);
            int noneLeft = x.JgeRel32Placeholder();
            x.Lea64BaseIndexScale4(RCX, R12, RDI);
            x.MovReg32Reg32(RDX, RDI);
            x.MovReg32Imm32(R8, 4);
            x.Sub32RegReg(R8, RDI);
            EmitAppendDeferred(x, stateBase, id);
            x.PatchRel32(noneLeft, x.Position);
            end.Add(x.JmpRel32Placeholder());
            // The rest retained (a stall or a latched command).
            foreach (int j in retainRest) x.PatchRel32(j, x.Position);
            x.Lea64BaseIndexScale4(RCX, R12, RDI);
            x.MovReg32Reg32(RDX, RDI);
            x.MovReg32Imm32(R8, 4);
            x.Sub32RegReg(R8, RDI);
            EmitAppendDeferred(x, stateBase, id);
            foreach (int j in end) x.PatchRel32(j, x.Position);
            x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);

            // ---- Fifo128Done: FQC back, VPS, the commit ----
            foreach (int j in done) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, RBX, St.Fqc);
            x.Sub32Imm(RAX, 1);
            x.Xor32RegReg(RCX, RCX);
            x.Cmp32Imm(RAX, 0);
            x.Cmovl32RegReg(RAX, RCX);
            x.MovMem32(RBX, St.Fqc, RAX);
            x.Mov32(RAX, RBX, St.PendingCommandWords);
            x.Or32(RAX, RBX, St.PendingDirect);
            int wait = x.JnzRel32Placeholder();
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, St.DeferredInputCount);
            int wait2 = x.JlRel32Placeholder();
            x.MovMem32Imm32(RBX, St.Vps, 0);
            int vpsDone = x.JmpRel32Placeholder();
            x.PatchRel32(wait, x.Position);
            x.PatchRel32(wait2, x.Position);
            x.MovMem32Imm32(RBX, St.Vps, 1);
            x.PatchRel32(vpsDone, x.Position);
            Commit();
            int epilogue = x.JmpRel32Placeholder();

            // ---- the managed store ----
            foreach (int j in managedWhole) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RCX, id);
            x.MovReg64Reg64(RDX, R12);
            x.MovReg64Imm64(RAX, Vif.NativeVifFifo128Entry);
            x.CallReg(RAX);

            x.PatchRel32(epilogue, x.Position);
            x.Add64Imm(X64Reg.RSP, FFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, $"VIF{id} FIFO", new[] { "qword" }, new[] { 0 });
            FifoCells[id] = (long)code;
        }
    }
}
