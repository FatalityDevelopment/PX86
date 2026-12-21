namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;

    public static unsafe partial class JITx86_RSP
    {
        public static class X86BlockEmitter
        {
            internal static void EmitRetireCount(X64Emitter x, X64RegPlan p, int index = -1)
            {
                if (index < 0) index = p.CurrentIndex;
                if (index == p.PairEnd) return;
                RSP.Issue issue = RSP.Issue.Decode(_view[index]);
                if (index + 1 == p.PairEnd)
                    issue = issue.With(RSP.Issue.Decode(_view[index + 1]));
                EmitIssue(x, p, issue);
            }

            // S0,V0 and S1,V1 are adjacent pairs. Shift both masks together.
            private static void EmitShift(X64Emitter x, in RSP.Issue issue)
            {
                x.Mov32(X64Reg.R8, X64Reg.R14, Stage + 12);
                x.MovMem32(X64Reg.R14, Stage + 16, X64Reg.R8);
                x.Mov64(X64Reg.R8, X64Reg.R14, Stage);
                x.MovMem64(X64Reg.R14, Stage + 8, X64Reg.R8);
                if (issue.VectorWrites == 0 && issue.ScalarWrites < 0x80000000u)
                    x.MovMem64Imm32(X64Reg.R14, Stage, (int)issue.ScalarWrites);
                else
                {
                    x.MovMem32Imm32(X64Reg.R14, Stage, (int)issue.ScalarWrites);
                    x.MovMem32Imm32(X64Reg.R14, Stage + 4, (int)issue.VectorWrites);
                }
            }

            internal static void EmitIssue(X64Emitter x, X64RegPlan p, in RSP.Issue issue)
            {
                int known = p.StageTracking ? p.KnownStages : 0;
                int required = issue.VectorReads != 0 ? 3 : issue.ScalarReads != 0 || issue.Store ? 2 : 0;
                // For older, uncertain stages Stages contains a superset of
                // possible destinations. No intersection means no interlock.
                if (known >= required || p.StageTracking && !p.Stages.Blocked(issue))
                {
                    RSP.Pipeline before = p.Stages;
                    int cycles = p.Stages.Advance(issue);
                    if (cycles == 1 && known < 2)
                        EmitShift(x, issue);
                    else
                    {
                        // The newest two stages are known. Most scalar ALU
                        // sequences leave their empty masks unchanged.
                        if (before.S0 != p.Stages.S0) x.MovMem32Imm32(X64Reg.R14, Stage, (int)p.Stages.S0);
                        if (before.V0 != p.Stages.V0) x.MovMem32Imm32(X64Reg.R14, Stage + 4, (int)p.Stages.V0);
                        if (before.S1 != p.Stages.S1) x.MovMem32Imm32(X64Reg.R14, Stage + 8, (int)p.Stages.S1);
                        if (before.V1 != p.Stages.V1) x.MovMem32Imm32(X64Reg.R14, Stage + 12, (int)p.Stages.V1);
                        if (known < 3 || before.V2 != p.Stages.V2) x.MovMem32Imm32(X64Reg.R14, Stage + 16, (int)p.Stages.V2);
                    }
                    x.Add64Imm(p.Count, cycles);
                    p.KnownStages = Math.Min(3, known + cycles);
                    return;
                }

                // At a join, a previous block can still have results in flight.
                // Insert bubbles until the entire issue group is ready (at most three).
                int test = x.Position;
                Span<int> busy = stackalloc int[5];
                int count = 0;
                if (issue.ScalarReads != 0)
                {
                    x.TestMem32Imm(X64Reg.R14, Stage, (int)issue.ScalarReads);
                    busy[count++] = x.JnzRel32Placeholder();
                }
                if (issue.ScalarReads != 0 || issue.Store)
                {
                    x.TestMem32Imm(X64Reg.R14, Stage + 8, (int)issue.ScalarReads | (issue.Store ? 1 : 0));
                    busy[count++] = x.JnzRel32Placeholder();
                }
                if (issue.VectorReads != 0)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        x.TestMem32Imm(X64Reg.R14, Stage + (i == 2 ? 16 : i * 8 + 4), (int)issue.VectorReads);
                        busy[count++] = x.JnzRel32Placeholder();
                    }
                }
                int ready = x.JmpRel32Placeholder();
                for (int i = 0; i < count; i++) x.PatchRel32(busy[i], x.Position);
                EmitShift(x, default);
                x.Add64Imm(p.Count, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), test);
                x.PatchRel32(ready, x.Position);
                EmitShift(x, issue);
                x.Add64Imm(p.Count, 1);
                // One or more stalls can only push an earlier destination
                // farther back. V2 may inherit either V1 or V0.
                uint possibleV2 = p.Stages.V1 | p.Stages.V0;
                p.Stages.Shift(issue);
                p.Stages.V2 = possibleV2;
                p.KnownStages = 1;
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
