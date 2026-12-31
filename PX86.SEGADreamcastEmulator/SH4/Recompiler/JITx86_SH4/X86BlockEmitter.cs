#nullable disable
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        public static class X86BlockEmitter
        {
            // Permanent chain registers, established once by RunX86Chain and nonvolatile across
            // every emitted block and call. Every local is addressed off FrameBase and never off
            // RSP, so a CALL into an inlined routine shifts no displacement.
            internal const X64Reg FrameBase = X64Reg.R14;
            internal const X64Reg ChainCountReg = X64Reg.R15;      // RuntimeState.Cycle while the chain runs
            internal const X64Reg ChainTlbMapReg = X64Reg.R13;     // FastLoadTable

            // Retire instructions: one cycle each. LEA, so host flags survive between a compare
            // and the branch that reads them.
            public static void EmitRetireCount(X64Emitter x, X64RegPlan p, int instructionCycles)
            {
                if (instructionCycles != 0)
                    x.Lea64(ChainCountReg, ChainCountReg, instructionCycles);
            }

            // A block that depends on the mode enters only in the one it was compiled for; any
            // other asks for that version of the head.
            public static void EmitInitBlock(X64Emitter x, X64RegPlan p, int startIndex, bool modeGuard, uint modeMask)
            {
                if (!modeGuard)
                    return;
                if (modeMask == uint.MaxValue)
                    x.CmpMem32Imm32(X64RegPlan.RunState, RunStateModeOffset, (int)p.BlockMode);
                else
                {
                    x.Mov32(X64Reg.RAX, X64RegPlan.RunState, RunStateModeOffset);
                    x.And32Imm(X64Reg.RAX, (int)modeMask);
                    x.Cmp32Imm(X64Reg.RAX, (int)(p.BlockMode & modeMask));
                }
                x.AddColdPath(x.JnzRel32Placeholder(), c =>
                {
                    c.MovMem32Imm32(X64RegPlan.RunState, RunStateGlobalIndexOffset, startIndex);
                    c.JmpAbsoluteRel32(_chainRecompileEntryPtr);
                });
            }

            // Leave to a known instruction: the known link's normal path done here -- the cycle
            // budget and the target's gates -- then this exit's OWN indirect jump. One shared jmp
            // would serve every transition of the CPU and mispredict; a static exit nearly always
            // goes to the same block. Anything more than a dispatch goes to the link, with R10
            // already set. No interrupt test: what can raise one or unmask it (hardware access,
            // SR) leaves the block by itself right after that instruction.
            private static void EmitKnownChainExit(X64Emitter x, X64RegPlan p, int chainLink, int targetIndex)
            {
                (long link, long knownLink) = chainLink switch
                {
                    0 => (p.ChainLink0Ptr, p.ChainKnownLink0Ptr),
                    1 => (p.ChainLink1Ptr, p.ChainKnownLink1Ptr),
                    _ => (p.ChainLink2Ptr, p.ChainKnownLink2Ptr)
                };
                if (OutsidePage(targetIndex))
                {
                    EmitOtherPageExit(x, p, targetIndex);
                    return;
                }
                if ((uint)targetIndex >= (uint)_icacheEntries)
                {
                    // Runs off the region: the fetch there decides.
                    x.MovMem32Imm32(X64RegPlan.RunState, RunStateGlobalIndexOffset, targetIndex);
                    x.JmpAbsoluteRel32(link);
                    return;
                }
                if (p.CurrentBody != 0)
                    x.MovReg64Reg64(X64Reg.RSP, FrameBase);
                x.MovReg64Imm64(X64Reg.R10, p.CurrentCacheBasePtr + ((long)targetIndex << ICacheEntryShift));
                x.Cmp64(ChainCountReg, FrameBase, ChainCycleLimitRsp);
                int overBudget = x.JaeRel32Placeholder();
                x.CmpMem32Imm32(X64Reg.R10, ICacheCacheValidOffset, 0x01010101);
                int gates = x.JnzRel32Placeholder();
                x.JmpMem(X64Reg.R10, ICacheDelegatePtrOffset);
                x.PatchRel32(overBudget, x.Position);
                x.PatchRel32(gates, x.Position);
                x.JmpAbsoluteRel32(knownLink);
            }

            // Another page than the block's mapped one: where its address leads is the page
            // table's to say.
            private static void EmitOtherPageExit(X64Emitter x, X64RegPlan p, int targetIndex)
            {
                x.MovMem32Imm32(X64RegPlan.RunState, RunStateGlobalNewAddressOffset, (int)((p.BlockMode & ~ModeFlags) + (uint)targetIndex * 2u));
                x.JmpAbsoluteRel32(p.ChainLink3Ptr);
            }

            // The block ran off its end.
            public static void EmitNormalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex) =>
                EmitKnownChainExit(x, p, 0, endIndex + 1);

            // A branch out of the block.
            public static void EmitTerminalBranchExitBlock(X64Emitter x, X64RegPlan p, int targetIndex) =>
                EmitKnownChainExit(x, p, 1, targetIndex);

            // A loop block's condition no longer holds.
            public static void EmitVerticalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex) =>
                EmitKnownChainExit(x, p, 2, endIndex + 1);

            // Leave to RuntimeState.GlobalNewAddress (JMP, JSR, BRAF, BSRF, RTS). A target in another
            // region, the budget, or a target to compile or interpret goes to ChainLink3.
            public static void EmitRegisterJumpExitBlock(X64Emitter x, X64RegPlan p)
            {
                if (p.CurrentBody != 0)
                    x.MovReg64Reg64(X64Reg.RSP, FrameBase);
                x.Mov32(X64Reg.R9, X64RegPlan.RunState, RunStateGlobalNewAddressOffset);
                x.Sub32(X64Reg.R9, X64RegPlan.RunState, RunStateBaseAddressOffset);
                // The odd bit lands at the top, so a misaligned target is out of range as well.
                x.Rotate32Imm(1, X64Reg.R9, 1);
                x.Cmp32(X64Reg.R9, X64RegPlan.RunState, RunStateJumpLimitOffset);
                int otherRegion = x.JaeRel32Placeholder();
                x.Cmp64(ChainCountReg, FrameBase, ChainCycleLimitRsp);
                int overBudget = x.JaeRel32Placeholder();
                x.Shl64Imm(X64Reg.R9, ICacheEntryShift);
                x.Add64(X64Reg.R9, X64RegPlan.RunState, RunStateICachePtrOffset);
                x.CmpMem32Imm32(X64Reg.R9, ICacheCacheValidOffset, 0x01010101);
                int gates = x.JnzRel32Placeholder();
                x.JmpMem(X64Reg.R9, ICacheDelegatePtrOffset);
                x.PatchRel32(otherRegion, x.Position);
                x.PatchRel32(overBudget, x.Position);
                x.PatchRel32(gates, x.Position);
                x.JmpAbsoluteRel32(p.ChainLink3Ptr);
            }

            // Leave after an instruction that asks for the dispatcher: to a known index, or to
            // where a register jump goes. The link looks at everything.
            public static void EmitContinuation(X64Emitter x, X64RegPlan p, byte continuation, int index)
            {
                if (continuation == ContinueRegister)
                {
                    x.JmpAbsoluteRel32(p.ChainLink3Ptr);
                    return;
                }
                if (OutsidePage(index))
                {
                    EmitOtherPageExit(x, p, index);
                    return;
                }
                x.MovMem32Imm32(X64RegPlan.RunState, RunStateGlobalIndexOffset, index);
                x.JmpAbsoluteRel32(p.ChainLink0Ptr);
            }

            // Taken up-branch to a label inside this block: straight to the label while the
            // cycle budget lasts, and a terminal exit at the budget. A write that replaced any of
            // the block's code has already left it. Returns the jump to patch to the label.
            public static int EmitUpBranchInBlock(X64Emitter x, X64RegPlan p, int targetIndex)
            {
                x.Cmp64(ChainCountReg, FrameBase, ChainCycleLimitRsp);
                int toLabel = x.JbRel32Placeholder();
                EmitTerminalBranchExitBlock(x, p, targetIndex);
                return toLabel;
            }

            // The back edge of a loop that only polls memory (X86BlockScanner.TryMarkPollingLoop).
            // Nothing it reads can change before the devices run again, which is at the budget:
            // once a whole pass from the top has read only RAM, the passes left are charged at
            // once -- the clock ends exactly where running them would end it.
            public static int EmitConditionPollLoopBackEdge(X64Emitter x, X64RegPlan p, int targetIndex, int cyclesPerPass)
            {
                x.MovReg64Reg64(X64Reg.RAX, ChainCountReg);
                x.Sub64(X64Reg.RAX, FrameBase, ChainCycleLimitRsp);
                int overBudget = x.JaeRel32Placeholder();

                // A pass that read hardware, or the first one to get here, proves nothing yet.
                x.MovReg32Imm32(X64Reg.RCX, targetIndex);
                x.Cmp32(X64Reg.RCX, FrameBase, ChainPollLoopRsp);
                int firstPass = x.JnzRel32Placeholder();
                x.CmpMem8Imm8(FrameBase, ChainPollDirtyRsp, 0);
                int readHardware = x.JnzRel32Placeholder();

                // RAX = limit - count (> 0); passes = ceil(RAX / cyclesPerPass).
                x.Neg32(X64Reg.RAX);
                x.Add32Imm(X64Reg.RAX, cyclesPerPass - 1);
                x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
                x.MovReg32Imm32(X64Reg.RCX, cyclesPerPass);
                x.Div32Reg(X64Reg.RCX);
                x.Imul32RegRegImm32(X64Reg.RAX, X64Reg.RAX, cyclesPerPass);
                x.Add64RegReg(ChainCountReg, X64Reg.RAX);
                x.PatchRel32(overBudget, x.Position);
                EmitTerminalBranchExitBlock(x, p, targetIndex);

                x.PatchRel32(firstPass, x.Position);
                x.PatchRel32(readHardware, x.Position);
                x.MovMem32(FrameBase, ChainPollLoopRsp, X64Reg.RCX);
                x.MovMem8Imm8(FrameBase, ChainPollDirtyRsp, 0);
                return x.JmpRel32Placeholder();
            }

            // Whoever comes back may enter the loop past its reads.
            public static void EmitPollLoopLeft(X64Emitter x) => x.MovMem32Imm32(FrameBase, ChainPollLoopRsp, -1);
        }
    }
}
