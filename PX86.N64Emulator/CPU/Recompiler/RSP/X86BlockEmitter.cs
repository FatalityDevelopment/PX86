namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;

    public static unsafe partial class JITx86_RSP
    {
        public static class X86BlockEmitter
        {
            // R15 counts RCP clocks, including scalar pipeline stalls. All
            // dependency metadata comes from the existing decoded instruction.
            internal static void EmitRetireCount(X64Emitter x, X64RegPlan p, int index = -1)
            {
                ref PX86.RSP.ICacheEntry op = ref _view[index < 0 ? p.CurrentIndex : index];
                int readMask = unchecked((int)op.ScalarReadMask);
                bool store = (op.Flags & PX86.RSP.PipelineStore) != 0;
                uint result = (op.Flags & PX86.RSP.DelayedScalarResult) != 0
                    ? (1u << op.Rt) & ~1u : 0;
                if ((op.Flags & PX86.RSP.PipelineLoad) != 0) result |= 1;

                // Both masks known at compile time: the stall the code below would
                // select at run time, with the same stores and clock count. With only
                // Stage0 known, the two outcomes that never read Stage1 fold as well:
                // no dependency test at all (one clock), or a read waiting on Stage0.
                bool s1Irrelevant = p.StageTracking && p.StageS0Known &&
                    ((readMask == 0 && !store) || ((uint)readMask & p.StageS0) != 0);
                if (s1Irrelevant || (p.StageTracking && p.StageS0Known && p.StageS1Known))
                {
                    uint s0 = p.StageS0, s1 = p.StageS1, mask = (uint)readMask;
                    int cycles;
                    if ((mask & s0) != 0)
                        cycles = 3;
                    else if ((mask & s1) != 0)
                        cycles = store && (s0 & 1) != 0 ? 3 : 2;
                    else if (store && (s1 & 1) != 0)
                        cycles = (s0 & 1) != 0 ? 3 : 2;
                    else
                        cycles = 1;
                    uint stage1 = cycles == 1 ? s0 : 0;
                    x.MovMem32Imm32(X64Reg.R14, StateScalarStage1, unchecked((int)stage1));
                    x.Add64Imm(p.Count, cycles);
                    x.MovMem32Imm32(X64Reg.R14, StateScalarStage0, unchecked((int)result));
                    p.StageS1Known = true;
                    p.StageS1 = stage1;
                    p.StageS0 = result;
                    return;
                }
                // Run-time selection. Afterwards Stage1 is known when every path agrees:
                // no test (it is Stage0's old value) or an old Stage0 of 0 (every path 0).
                bool tested = readMask != 0 || store;
                p.StageS1Known = p.StageTracking && p.StageS0Known && (!tested || p.StageS0 == 0);
                p.StageS1 = p.StageS1Known ? p.StageS0 : 0;
                p.StageS0Known = p.StageTracking;
                p.StageS0 = result;
                int waitTwo = 0, waitOne = 0, storeWaitTwo = 0, storeWaitOne = 0;
                if (readMask != 0)
                {
                    x.TestMem32Imm(X64Reg.R14, StateScalarStage0, readMask);
                    waitTwo = x.JnzRel32Placeholder();
                    x.TestMem32Imm(X64Reg.R14, StateScalarStage1, readMask);
                    waitOne = x.JnzRel32Placeholder();
                }
                if (store)
                {
                    x.TestMem32Imm(X64Reg.R14, StateScalarStage1, 1);
                    int noLoad = x.JzRel32Placeholder();
                    x.TestMem32Imm(X64Reg.R14, StateScalarStage0, 1);
                    storeWaitTwo = x.JnzRel32Placeholder();
                    storeWaitOne = x.JmpRel32Placeholder();
                    x.PatchRel32(noLoad, x.Position);
                }

                x.Mov32(X64Reg.R8, X64Reg.R14, StateScalarStage0);
                x.MovMem32(X64Reg.R14, StateScalarStage1, X64Reg.R8);
                x.Add64Imm(p.Count, 1);
                if (readMask != 0 || store)
                {
                    int issued = x.JmpRel32Placeholder();
                    if (waitOne != 0) x.PatchRel32(waitOne, x.Position);
                    if (storeWaitOne != 0) x.PatchRel32(storeWaitOne, x.Position);
                    int secondLoad = 0;
                    if (store)
                    {
                        x.TestMem32Imm(X64Reg.R14, StateScalarStage0, 1);
                        secondLoad = x.JnzRel32Placeholder();
                    }
                    x.Add64Imm(p.Count, 2);
                    int stalled = x.JmpRel32Placeholder();
                    if (waitTwo != 0) x.PatchRel32(waitTwo, x.Position);
                    if (storeWaitTwo != 0) x.PatchRel32(storeWaitTwo, x.Position);
                    if (secondLoad != 0) x.PatchRel32(secondLoad, x.Position);
                    x.Add64Imm(p.Count, 3);
                    x.PatchRel32(stalled, x.Position);
                    x.MovMem32Imm32(X64Reg.R14, StateScalarStage1, 0);
                    x.PatchRel32(issued, x.Position);
                }

                x.MovMem32Imm32(X64Reg.R14, StateScalarStage0, unchecked((int)result));
            }

            // SP_PC = the instruction at IMEM index `index` (IMEM wraps at 4 KiB).
            internal static void EmitPublishGlobalIndex(X64Emitter x, X64RegPlan p, int index)
            {
                x.MovMem32Imm32(p.IsBranchingBase, StatePC, (index & 1023) << 2);
            }

            // R10 = the successor's entry, R11 = its index: the dedicated link settles the
            // budget and halt before entering it.
            private static void EmitKnownChainExit(X64Emitter x, X64RegPlan p, long link, int targetIndex)
            {
                targetIndex &= 1023;
                x.MovReg64Imm64(X64Reg.R10, p.ICacheBasePtr + (long)targetIndex * ICacheEntrySize);
                x.MovReg32Imm32(X64Reg.R11, targetIndex);
                x.MovReg64Imm64(X64Reg.R9, link);
                x.JmpReg(X64Reg.R9);
            }

            public static void EmitNormalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
            {
                x.PatchEpiloguePatches(x.Position);
                EmitKnownChainExit(x, p, p.NormalChainLinkPtr, endIndex + 1);
            }

            public static void EmitTerminalBranchExitBlock(X64Emitter x, X64RegPlan p, int targetIndex)
            {
                x.PatchEpiloguePatches(x.Position);
                EmitKnownChainExit(x, p, p.StaticBranchChainLinkPtr, targetIndex);
            }

            public static void EmitVerticalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
            {
                EmitKnownChainExit(x, p, p.StaticBranchChainLinkPtr, endIndex + 1);
            }

            // JR/JALR published their target to BranchTarget before the delay slot.
            public static void EmitRegisterJumpExitBlock(X64Emitter x, X64RegPlan p)
            {
                x.Mov32(X64Reg.RAX, p.IsBranchingBase, StateBranchTarget);
                x.MovMem32(p.IsBranchingBase, StatePC, X64Reg.RAX);
                EmitReturnBlock(x, p, 0);
            }

            // A failure at faultIndex (an undecodable word): the chain returns the code.
            public static void EmitExceptionExitBlock(X64Emitter x, X64RegPlan p, int faultIndex, int result)
            {
                EmitPublishGlobalIndex(x, p, faultIndex);
                EmitReturnBlock(x, p, result);
            }

            public static void EmitReturnBlock(X64Emitter x, X64RegPlan p, int result)
            {
                x.MovEaxImm32(result);
                EmitReturnEaxBlock(x, p);
            }

            public static void EmitReturnEaxBlock(X64Emitter x, X64RegPlan p)
            {
                x.MovReg64Imm64(X64Reg.R9, p.ChainLinkPtr);
                x.JmpReg(X64Reg.R9);
            }
        }
    }
}
