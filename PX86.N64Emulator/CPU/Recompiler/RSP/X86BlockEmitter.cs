namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;

    public static unsafe partial class JITx86_RSP
    {
        public static class X86BlockEmitter
        {
            // One per completed instruction: R15 = instructions this RunX86Chain call ran.
            internal static void EmitRetireCount(X64Emitter x, X64RegPlan p)
            {
                x.Add64Imm(p.Count, 1);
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
