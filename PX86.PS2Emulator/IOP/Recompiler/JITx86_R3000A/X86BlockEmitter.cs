using System.Collections.Generic;
using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        public static class X86BlockEmitter
        {
            private const int BaseFrameBytes = 40;

            // Preserve Windows x64 call alignment for standalone blocks.  The optional
            // RBP save changes the push parity, so the TLB-map form needs one extra qword.
            private static int FrameBytes(X64RegPlan p) => p.UseTlbMapBase ? BaseFrameBytes + 8 : BaseFrameBytes;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitRetireCount(X64Emitter x, X64RegPlan p)
            {
                // IOP execution uses one COUNT cycle per successful instruction.
                p.PendingCount++;
            }

            // Adds the retired instructions not yet in COUNT, on this path only: the other
            // paths out of here still owe them. Chain mode keeps COUNT live in R15D for the
            // entire invocation; standalone blocks work on the architectural memory.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitPendingCount(X64Emitter x, X64RegPlan p, int sign = 1)
            {
                if (p.PendingCount == 0)
                    return;
                if (p.CompileMode == X86CompileMode.Chain)
                    x.Add32Imm(p.Count, p.PendingCount * sign);
                else
                    x.AddMem32Imm32(p.CPrBase, X64RegPlan.CprOffset(9), p.PendingCount * sign);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitFlushCount(X64Emitter x, X64RegPlan p)
            {
                EmitPendingCount(x, p);
                p.PendingCount = 0;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitPublishCount(X64Emitter x, X64RegPlan p)
            {
                EmitPendingCount(x, p);
                if (p.CompileMode == X86CompileMode.Chain)
                    x.MovMem32(p.CPrBase, X64RegPlan.CprOffset(9), p.Count);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitReloadCount(X64Emitter x, X64RegPlan p)
            {
                if (p.CompileMode == X86CompileMode.Chain)
                    x.Mov32(p.Count, p.CPrBase, X64RegPlan.CprOffset(9));
                EmitPendingCount(x, p, -1);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitInitBlock(X64Emitter x, X64RegPlan p, IOP iop)
            {
                if (p.CompileMode == X86CompileMode.Standalone)
                {
                    x.Push(p.GPrBase); x.RecordUnwindPush(p.GPrBase);
                    x.Push(p.HIloSABase); x.RecordUnwindPush(p.HIloSABase);
                    x.Push(p.CPrBase); x.RecordUnwindPush(p.CPrBase);
                    x.Push(p.IsBranchingBase); x.RecordUnwindPush(p.IsBranchingBase);
                    if (p.UseTlbMapBase) { x.Push(p.TlbMapBase); x.RecordUnwindPush(p.TlbMapBase); }

                    int frameBytes = FrameBytes(p);
                    if (frameBytes <= byte.MaxValue) x.SubRspImm8((byte)frameBytes); else x.SubRspImm32(frameBytes);
                    x.RecordUnwindStackAllocation(frameBytes);
                }

                // Standalone blocks establish their own architectural bases. Chain blocks
                // inherit the permanent RunX86Chain ABI: RBX=GPr, R12=HI/LO/SA,
                // R13=CPr, R14=RuntimeState, RBP=TLB map. Do not rematerialize them
                // at every block entry.
                if (p.CompileMode == X86CompileMode.Standalone)
                {
                    x.MovReg64Imm64(p.GPrBase, (long)iop.GPrPtr);
                    x.MovReg64Imm64(p.HIloSABase, (long)iop.HIloSAPtr);
                    x.MovReg64Imm64(p.CPrBase, (long)iop.CPrPtr);
                    x.MovReg64Imm64(p.IsBranchingBase, (long)iop.runState);
                    if (p.UseTlbMapBase) x.MovReg64Imm64(p.TlbMapBase, (long)iop.tlbMapTablePtr);
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitPublishGlobalIndex(X64Emitter x, X64RegPlan p, int value)
            {
                // Both standalone blocks and chains publish directly to the
                // architectural runtime state; no separate per-cache end slot.
                x.MovMem32Imm32(p.IsBranchingBase, RunStateGlobalIndex, value);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitWriteIsBranching(X64Emitter x, X64RegPlan p, byte value)
            {
                x.MovMem8Imm8(p.IsBranchingBase, RunStateIsBranching, value);
            }


            // ---- links made in place ------------------------------------------------
            // A compiled exit to a known successor does here what the shared normal or
            // static-branch link does on its common way through, and ends in its own
            // indirect jump into the successor (one shared jump served every IOP block
            // transition and mispredicted; an exit nearly always goes to the same block).
            // Every case the common way does not cover goes to the shared code in exactly
            // the state it would have had there: COUNT == Compare or a parked IOP to the
            // shared link itself (R10/R11 set, nothing yet done), an asserted external
            // INTC level to the interrupt footer (mode 2, RDI the target), a spent budget to
            // the finish (RDX the elapsed COUNT), a stale or uncompiled successor to the
            // generic loop (GlobalIndex published).
            private static void EmitLinkTail(X64Emitter x, long entryPtr, List<int> toFinish, List<int> toLoop, bool spins = false)
            {
                x.MovReg32Reg32(X64Reg.RDX, X64Reg.R15);
                x.Sub32(X64Reg.RDX, X64Reg.RSP, ChainCountStartRsp);
                x.Cmp64(X64Reg.RDX, X64Reg.RSP, ChainCycleLimitRsp);
                toFinish.Add(x.JgeRel32Placeholder());
                if (spins)
                {
                    // A branch to itself, two cycles a turn: the turns that end before both the
                    // budget and COUNT == Compare change nothing but COUNT.
                    x.Mov64(X64Reg.RAX, X64Reg.RSP, ChainCycleLimitRsp);
                    x.Sub64RegReg(X64Reg.RAX, X64Reg.RDX);
                    x.Add64Imm(X64Reg.RAX, -1);
                    x.Mov32(X64Reg.R9, X64Reg.R13, 11 * 4);
                    x.Sub32RegReg(X64Reg.R9, X64Reg.R15);
                    x.Sub32Imm(X64Reg.R9, 1);
                    x.Cmp64RegReg(X64Reg.R9, X64Reg.RAX);
                    int budgetFirst = x.JaeRel32Placeholder();
                    x.MovReg64Reg64(X64Reg.RAX, X64Reg.R9);
                    x.PatchRel32(budgetFirst, x.Position);
                    x.And32Imm(X64Reg.RAX, -2);
                    x.Add32RegReg(X64Reg.R15, X64Reg.RAX);
                }
                x.MovReg64Imm64(X64Reg.RDI, entryPtr);
                x.CmpMem8Imm8(X64Reg.RDI, EntryCacheValid, 0);
                toLoop.Add(x.JzRel32Placeholder());
                x.Mov64(X64Reg.RAX, X64Reg.RDI, EntryDelegate);
                x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
                toLoop.Add(x.JzRel32Placeholder());
                x.JmpReg(X64Reg.RAX);
            }

            private static void EmitLinkStubs(X64Emitter x, List<int> toFinish, List<int> toLoop)
            {
                foreach (int j in toFinish) x.PatchRel32(j, x.Position);
                x.MovReg64Imm64(X64Reg.R9, (long)_iopChainFinishPtr);
                x.JmpReg(X64Reg.R9);
                foreach (int j in toLoop) x.PatchRel32(j, x.Position);
                x.MovReg64Imm64(X64Reg.R9, (long)_iopChainLoopPtr);
                x.JmpReg(X64Reg.R9);
            }

            private static void EmitToSharedLink(X64Emitter x, long entryPtr, int targetIndex, long linkPtr)
            {
                x.MovReg64Imm64(X64Reg.R10, entryPtr);
                x.MovReg32Imm32(X64Reg.R11, targetIndex);
                x.MovReg64Imm64(X64Reg.R9, linkPtr);
                x.JmpReg(X64Reg.R9);
            }

            // The normal (fallthrough) link: COUNT/Compare, parked, publish, budget, enter.
            private static void EmitInPlaceNormalLink(X64Emitter x, X64RegPlan p, long entryPtr, int targetIndex)
            {
                var shared = new List<int>(2);
                var toFinish = new List<int>(1);
                var toLoop = new List<int>(2);
                x.Cmp32(X64Reg.R15, X64Reg.R13, 11 * 4);
                shared.Add(x.JzRel32Placeholder());
                x.CmpMem8Imm8(X64Reg.R14, RunStateIsParked, 0);
                shared.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(X64Reg.R14, RunStateGlobalIndex, targetIndex);
                EmitLinkTail(x, entryPtr, toFinish, toLoop);
                foreach (int j in shared) x.PatchRel32(j, x.Position);
                EmitToSharedLink(x, entryPtr, targetIndex, p.NormalChainLinkPtr);
                EmitLinkStubs(x, toFinish, toLoop);
            }

            // The static-branch link: COUNT/Compare, publish, SetPolling (RDI the source),
            // the interrupt footer's no-interrupt way (wasPolling, the external INTC level not
            // asserted, Cause.IP2 cleared), then the static resume: budget, enter.
            private static void EmitInPlaceStaticLink(X64Emitter x, X64RegPlan p, long entryPtr, int targetIndex, bool spins = false)
            {
                var toFinish = new List<int>(1);
                var toLoop = new List<int>(2);
                x.Cmp32(X64Reg.R15, X64Reg.R13, 11 * 4);
                int shared = x.JzRel32Placeholder();
                x.MovMem32Imm32(X64Reg.R14, RunStateGlobalIndex, targetIndex);
                x.CmpMem8Imm8(X64Reg.R14, RunStateIsInterrupted, 0);
                int keepPolling = x.JnzRel32Placeholder();
                x.Movzx32FromMem8(X64Reg.RDX, X64Reg.RDI, ICacheOwnersAndFlagsOffset);
                x.And32Imm(X64Reg.RDX, (int)global::PX86.PS2Emulator.IOP.IOP.JitICacheEntry.FlagPolling);
                x.MovMem8FromReg8(X64Reg.R14, RunStatePollingMode, X64Reg.RDX);
                int pollingKnown = x.Position;
                x.MovMem8FromReg8(X64Reg.R14, RunStateWasPolling, X64Reg.RDX);
                x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxIntcStat);
                x.Mov32(X64Reg.RDX, X64Reg.RAX, 0);
                x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxIntcMask);
                x.And32(X64Reg.RDX, X64Reg.RAX, 0);
                int external = x.JnzRel32Placeholder();
                int noExternal = x.Position;
                x.AndMem32Imm32(X64Reg.R13, 13 * 4, unchecked((int)~0x00000400u));
                EmitLinkTail(x, entryPtr, toFinish, toLoop, spins);

                // While an interrupt is being served the mode stays what it was.
                x.PatchRel32(keepPolling, x.Position);
                x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStatePollingMode);
                x.PatchRel32(x.JmpRel32Placeholder(), pollingKnown);

                x.PatchRel32(external, x.Position);
                x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxIntcCtrl);
                x.TestMem32Imm(X64Reg.RAX, 0, 1);
                x.PatchRel32(x.JzRel32Placeholder(), noExternal);
                x.MovReg64Imm64(X64Reg.RDI, entryPtr);
                x.MovMem32Imm32(X64Reg.RSP, ChainInterruptModeRsp, 2);
                x.MovReg64Imm64(X64Reg.R9, (long)_iopChainFooterPtr);
                x.JmpReg(X64Reg.R9);

                x.PatchRel32(shared, x.Position);
                EmitToSharedLink(x, entryPtr, targetIndex, p.StaticBranchChainLinkPtr);
                EmitLinkStubs(x, toFinish, toLoop);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitKnownNormalChainExit(X64Emitter x, X64RegPlan p, int result, int endIndex, int targetIndex)
            {
                if ((uint)targetIndex < (uint)p.ICacheCount)
                {
                    if (p.NormalChainLinkPtr == 0)
                        throw new System.InvalidOperationException("IOP chain block compiled without normal ChainLink pointer.");

                    // R10 is the exact successor ICacheEntry*. The dedicated normal-link
                    // path performs the architectural block-boundary checks and jumps
                    // directly through this entry when it is still valid.
                    long entryPtr = p.ICacheBasePtr + ((long)targetIndex * ICacheEntrySize);
                    EmitInPlaceNormalLink(x, p, entryPtr, targetIndex);
                    return;
                }

                // Out-of-range fallthrough is cold and must use the authoritative generic
                // dispatcher so it can raise the normal fetch address error. Publish the
                // completed instruction index exactly as the legacy generic path expects.
                EmitPublishGlobalIndex(x, p, endIndex);
                x.MovEaxImm32(result);
                if (p.ChainLinkPtr == 0)
                    throw new System.InvalidOperationException("IOP chain block compiled without ChainLink pointer.");
                x.MovReg64Imm64(X64Reg.R9, p.ChainLinkPtr);
                x.JmpReg(X64Reg.R9);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitNormalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
            {
                int epilogue = x.Position;
                x.PatchEpiloguePatches(epilogue);
                EmitPendingCount(x, p);
                if (p.CompileMode == X86CompileMode.Chain)
                {
                    // The dedicated normal linker publishes the successor directly from
                    // R11D after the parked check. Avoid writing endIndex and then loading/
                    // incrementing/storing it again at every ordinary block boundary.
                    EmitKnownNormalChainExit(x, p, result, endIndex, endIndex + 1);
                }
                else
                {
                    EmitPublishGlobalIndex(x, p, endIndex);
                    EmitWriteIsBranching(x, p, 0);
                    x.MovEaxImm32(result);
                    EmitLeave(x, p);
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitTerminalBranchExitBlock(X64Emitter x, X64RegPlan p, int targetIndex, bool spins = false)
            {
                int epilogue = x.Position;
                x.PatchEpiloguePatches(epilogue);
                EmitPendingCount(x, p);

                if (p.CompileMode == X86CompileMode.Chain &&
                    (uint)targetIndex < (uint)p.ICacheCount)
                {
                    if (p.StaticBranchChainLinkPtr == 0)
                        throw new System.InvalidOperationException("IOP chain block compiled without static-branch ChainLink pointer.");

                    // Static branch targets are already known by the emitter.  Do not
                    // publish the legacy isBranching=3 dispatcher state and then make
                    // RunX86Chain decode it again.  Carry the exact target entry/index
                    // directly to the dedicated branch linker.  That linker preserves
                    // the existing polling + interrupt boundary before entering target.
                    long entryPtr = p.ICacheBasePtr + ((long)targetIndex * ICacheEntrySize);
                    EmitInPlaceStaticLink(x, p, entryPtr, targetIndex, spins);
                    return;
                }

                // Cold/out-of-range static targets retain the authoritative generic
                // dispatcher path so fetch faults and unusual region transitions keep
                // exactly their existing behavior.
                EmitPublishGlobalIndex(x, p, targetIndex);
                EmitWriteIsBranching(x, p, 3);
                x.MovEaxImm32(0);
                EmitLeave(x, p);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitVerticalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
            {
                EmitPendingCount(x, p);
                if (p.CompileMode == X86CompileMode.Chain)
                {
                    int targetIndex = endIndex + 1;
                    if ((uint)targetIndex < (uint)p.ICacheCount)
                    {
                        if (p.StaticBranchChainLinkPtr == 0)
                            throw new System.InvalidOperationException("IOP chain block compiled without static-branch ChainLink pointer.");

                        // The retained up-branch body always returns to the statically
                        // known branch head (endIndex + 1).  State 4 existed only so the
                        // generic dispatcher could increment GlobalIndex, set polling,
                        // and run the branch-boundary interrupt check.  The static branch
                        // linker already performs those same final-state operations when
                        // handed the exact target, so do not manufacture isBranching=4.
                        long entryPtr = p.ICacheBasePtr + ((long)targetIndex * ICacheEntrySize);
                        EmitInPlaceStaticLink(x, p, entryPtr, targetIndex);
                        return;
                    }
                }

                // Standalone/cold fallback retains the original state-4 dispatcher
                // contract.
                EmitPublishGlobalIndex(x, p, endIndex);
                EmitWriteIsBranching(x, p, 4);
                x.MovEaxImm32(result);
                EmitLeave(x, p);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitRegisterJumpExitBlock(X64Emitter x, X64RegPlan p)
            {
                // JR/JALR arms isBranching=5 in the successful resolver path before
                // the architectural delay slot. No cycle total needs publishing here.
                EmitReturnBlock(x, p, 0);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitExceptionExitBlock(X64Emitter x, X64RegPlan p, int faultIndex, int result)
            {
                if (p.EmittingDelaySlot)
                    EmitWriteIsBranching(x, p, 1);
                EmitPublishGlobalIndex(x, p, faultIndex);
                EmitReturnBlock(x, p, result);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitSyscallExitBlock(X64Emitter x, X64RegPlan p, int faultIndex, bool delaySlot)
            {
                int savedOffset = (delaySlot ? faultIndex - 1 : faultIndex) << 2;

                x.Mov32(p.T0, p.CPrBase, X64RegPlan.CprOffset(13));
                x.And32Imm(p.T0, unchecked((int)~0x7Fu));
                x.Or32Imm(p.T0, 8 << 2);
                if (delaySlot)
                    x.Or32Imm(p.T0, unchecked((int)0x80000000u));
                else
                    x.And32Imm(p.T0, 0x7FFFFFFF);
                x.MovMem32(p.CPrBase, X64RegPlan.CprOffset(13), p.T0);

                x.Mov32(p.T0, p.IsBranchingBase, RunStateBaseAddress);
                x.Or32Imm(p.T0, savedOffset);
                x.MovMem32(p.CPrBase, X64RegPlan.CprOffset(14), p.T0);

                x.Mov32(p.T0, p.CPrBase, X64RegPlan.CprOffset(12));
                x.MovReg32Reg32(p.T1, p.T0);
                x.And32Imm(p.T0, unchecked((int)~0x3Fu));
                x.And32Imm(p.T1, 0x0F);
                x.Shl32Imm(p.T1, 2);
                x.Or32RegReg(p.T0, p.T1);
                x.MovMem32(p.CPrBase, X64RegPlan.CprOffset(12), p.T0);

                x.MovMem8Imm8(p.IsBranchingBase, RunStateIsParked, 0);
                x.MovMem8Imm8(p.IsBranchingBase, RunStateIsInterrupted, 1);

                // The exception vector is a region-changing jump, published exactly
                // like JR/JALR: {GlobalNewIndex, NewBaseAddress, newRAM backing} then
                // isBranching=5. BEV=1 -> 0xBFC00180 (ROM0), BEV=0 -> 0x80000080 (RAM).
                x.Test32Imm(p.T0, 0x00400000);
                int normalVector = x.JzRel32Placeholder();

                EmitPublishConstJump(x, p, 0x180 >> 2, 0xBFC00000u, _nativeRom08);
                int doneVector = x.JmpRel32Placeholder();

                x.PatchRel32(normalVector, x.Position);
                EmitPublishConstJump(x, p, 0x80 >> 2, 0x80000000u, _nativeIopRam8);

                x.PatchRel32(doneVector, x.Position);
                EmitWriteIsBranching(x, p, 5);
                p.PendingCount++;
                EmitRegisterJumpExitBlock(x, p);
                p.PendingCount--;
            }

            // Publish a compile-time-constant register-jump target into the pinned
            // handoff slots (same slots JR/JALR resolution writes). No CALL.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitPublishConstJump(X64Emitter x, X64RegPlan p, int index, uint baseAddr, ulong backing)
            {
                x.MovMem32Imm32(p.IsBranchingBase, RunStateGlobalNewIndex, index);
                x.MovMem32Imm32(p.IsBranchingBase, RunStateNewBaseAddress, unchecked((int)baseAddr));
                x.MovMem8Imm8(p.IsBranchingBase, RunStateNewRam, (byte)(backing == _nativeRom08 ? 0 : 1));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitExceptionEaxExitBlock(X64Emitter x, X64RegPlan p, int faultIndex)
            {
                if (p.EmittingDelaySlot)
                    EmitWriteIsBranching(x, p, 1);
                EmitPublishGlobalIndex(x, p, faultIndex);
                EmitReturnEaxBlock(x, p);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitReturnBlock(X64Emitter x, X64RegPlan p, int result)
            {
                x.MovEaxImm32(result);
                EmitReturnEaxBlock(x, p);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitRestoreBlockFrame(X64Emitter x, X64RegPlan p)
            {
                int frameBytes = FrameBytes(p);
                if (frameBytes <= byte.MaxValue) x.AddRspImm8((byte)frameBytes); else x.AddRspImm32(frameBytes);
                if (p.UseTlbMapBase) x.Pop(p.TlbMapBase);
                x.Pop(p.IsBranchingBase);
                x.Pop(p.CPrBase);
                x.Pop(p.HIloSABase);
                x.Pop(p.GPrBase);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitReturnEaxBlock(X64Emitter x, X64RegPlan p)
            {
                EmitPendingCount(x, p);
                EmitLeave(x, p);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitLeave(X64Emitter x, X64RegPlan p)
            {
                if (p.CompileMode == X86CompileMode.Chain)
                {
                    if (p.ChainLinkPtr == 0)
                        throw new System.InvalidOperationException("IOP chain block compiled without ChainLink pointer.");
                    x.MovReg64Imm64(X64Reg.R9, p.ChainLinkPtr);
                    x.JmpReg(X64Reg.R9);
                    return;
                }

                EmitRestoreBlockFrame(x, p);
                x.Ret();
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitNativeInvalidationCall(X64Emitter x)
            {
                int patch = x.CallRel32Placeholder();
                x.NativeInvalidationCallPatches.Add(patch);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitNativeInvalidationFooter(X64Emitter x, X64RegPlan p)
            {
                if (x.NativeInvalidationCallPatches.Count == 0)
                    return;

                int footer = x.Position;
                for (int i = 0; i < x.NativeInvalidationCallPatches.Count; i++)
                    x.PatchRel32(x.NativeInvalidationCallPatches[i], footer);
                x.NativeInvalidationCallPatches.Clear();

                x.Push(X64Reg.RCX);

                long ramCacheBase = _iop != null ? (long)_iop.IOP_RAM_JitCache : 0;
                if (ramCacheBase == 0)
                {
                    x.Pop(X64Reg.RCX);
                    x.Ret();
                    return;
                }

                if (_nativeIopRamCacheValid != 0)
                {
                    x.MovReg64Imm64(X64Reg.R10, unchecked((long)_nativeIopRamCacheValid));
                    x.MovMem8Imm8BaseIndex(X64Reg.R10, X64Reg.RCX, 0);
                }

                x.MovReg64Imm64(X64Reg.R10, ramCacheBase);
                x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
                x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
                if (ICacheEntryShift >= 0) x.Shl64Imm(X64Reg.RAX, (byte)ICacheEntryShift);
                else x.Imul64RegImm32(X64Reg.RAX, ICacheEntrySize);
                x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

                x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
                x.Mov32(X64Reg.R11, X64Reg.RAX, ICacheOwnersAndFlagsOffset);
                x.And32Imm(X64Reg.R11, ~(int)PX86.PS2Emulator.EE.JITx86.OwnerStore.FlagBits);
                int doneNoList = x.JzRel32Placeholder();
                x.Shr32Imm(X64Reg.R11, PX86.PS2Emulator.EE.JITx86.OwnerStore.OffsetShift);
                x.MovReg64Imm64(X64Reg.RDX, (long)IopOwners.Base);
                x.Add64RegReg(X64Reg.R11, X64Reg.RDX);
                x.Mov32(X64Reg.RDX, X64Reg.R11, PX86.PS2Emulator.EE.JITx86.OwnerStore.CountOffset);
                x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.EE.JITx86.OwnerStore.CountOffset, 0);
                x.Cmp32Imm(X64Reg.RDX, 0);
                int doneNoCount = x.JleRel32Placeholder();

                int loop = x.Position;
                x.Mov32(X64Reg.RAX, X64Reg.R11, 0);
                x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
                if (ICacheEntryShift >= 0) x.Shl64Imm(X64Reg.RAX, (byte)ICacheEntryShift);
                else x.Imul64RegImm32(X64Reg.RAX, ICacheEntrySize);
                x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

                x.Movzx32FromMem8(X64Reg.RCX, X64Reg.RAX, ICacheIsBlockHeadOffset);
                x.Cmp32Imm(X64Reg.RCX, 0);
                int nextOwner = x.JzRel32Placeholder();
                x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
                // Keep the fast RAM validity map consistent with cacheValid. Without
                // this, later writes to an invalidated owner reenter this footer.
                if (_nativeIopRamCacheValid != 0)
                {
                    x.Mov32(X64Reg.RCX, X64Reg.R11, 0);
                    x.Cmp32Imm(X64Reg.RCX, (int)(PX86.PS2Emulator.Memory.RAM.SIZE_IOP / 4));
                    int ownerOutsideRam = x.JaeRel32Placeholder();
                    x.MovReg64Imm64(X64Reg.RAX, unchecked((long)_nativeIopRamCacheValid));
                    x.MovMem8Imm8BaseIndex(X64Reg.RAX, X64Reg.RCX, 0);
                    x.PatchRel32(ownerOutsideRam, x.Position);
                }
                x.PatchRel32(nextOwner, x.Position);

                x.Add64Imm(X64Reg.R11, 4);
                x.Sub32Imm(X64Reg.RDX, 1);
                int back = x.JnzRel32Placeholder();
                x.PatchRel32(back, loop);

                x.PatchRel32(doneNoList, x.Position);
                x.PatchRel32(doneNoCount, x.Position);
                x.Pop(X64Reg.RCX);
                x.Ret();
            }
        }
    }
}
