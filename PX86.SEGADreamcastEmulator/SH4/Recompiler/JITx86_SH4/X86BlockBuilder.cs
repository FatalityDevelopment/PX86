#nullable disable
using System;
using System.Collections.Generic;
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        internal sealed class X86BuildResult
        {
            public int CodeLength;
            public X64Emitter Emitter;
            public readonly IndexBuffer InstructionIndices = new IndexBuffer();
            public readonly IndexBuffer InstructionOffsets = new IndexBuffer();
        }

        internal static class X86BlockBuilder
        {
            private static readonly X64Emitter _compileEmitter = new X64Emitter();
            private static readonly X86BuildResult result = new X86BuildResult();
            private static readonly IndexMap labels = new IndexMap(4);
            private static readonly IndexSet jumpTargets = new IndexSet(4);
            private static readonly IndexSet inlineFooterTargets = new IndexSet(4);
            private static readonly List<(int Rel32, int Target)> branchPatches = new List<(int, int)>(256);
            private static X86BlockShape shape;
            // Cycles of emitted instructions not yet added to the count. A straight run retires as
            // one addition: before every label an edge can land on, every transfer and every exit.
            private static int pendingCycles;

            private static void FlushCycles(X64Emitter x, X64RegPlan p, int extra = 0)
            {
                X86BlockEmitter.EmitRetireCount(x, p, pendingCycles + extra);
                pendingCycles = 0;
            }

            // Compiler-only reuse planning for the GPR cache: the guests the next straight-line
            // instructions read. A register overwritten before a future read does not make its old
            // value worth retaining.
            private static uint GprCacheWantAfter(int index, X64RegPlan p)
            {
                uint want = 0, near = 0, overwritten = 0;
                int end = Math.Min(_icacheEntries - 1, index + 32);
                for (int k = index + 1; k <= end; k++)
                {
                    ref ISA.ICacheEntry n = ref _icache[k];
                    if (!n.cacheValid || n.Width != 2)
                        break;
                    GetRegisterUse(ref n, out uint reads, out uint writes);
                    reads &= 0xFFFFu & ~overwritten;
                    want |= reads;
                    if (k <= index + 4)
                        near |= reads;
                    overwritten |= writes;
                    if (IsControlFlow(ref n) && !IsConditionalBranch(ref n) || k != index + 1 && jumpTargets.Contains(k))
                        break;
                }
                p.GprCacheNearMask = near;
                return want;
            }

            public static X86BuildResult Build(ISA.ICacheEntry* cache, X86BlockShape blockShape, X64RegPlan p)
            {
                shape = blockShape;
                X64Emitter x = _compileEmitter;
                x.Reset();
                labels.Reset(4, 0, 0);
                jumpTargets.Reset(4, 0, 0);
                inlineFooterTargets.Reset(4, 0, 0);
                branchPatches.Clear();
                pendingCycles = 0;
                result.Emitter = x;

                ReadOnlySpan<int> indices = shape.OrderedIndices.AsSpan();
                for (int i = 0; i < shape.InlineBodyHeads.Length; i++)
                {
                    inlineFooterTargets.Add(shape.InlineBodyHeads[i]);
                    jumpTargets.Add(shape.InlineBodyHeads[i]);
                }
                // Every index an in-block edge can land on ends the straight run before it.
                for (int i = 0; i < indices.Length; i++)
                {
                    ref ISA.ICacheEntry op = ref cache[indices[i]];
                    if (!IsControlFlow(ref op))
                        continue;
                    if (op.bTarget >= 0) jumpTargets.Add(op.bTarget);
                    if (op.iTarget >= 0) jumpTargets.Add(op.iTarget);
                }
                for (int i = 0; i < indices.Length; i++)
                {
                    int next = indices[i] + (HasDelaySlot(ref cache[indices[i]]) ? 2 : 1);
                    if ((i + 1 == indices.Length || indices[i + 1] != next) && shape.Nodes.Contains(next))
                        jumpTargets.Add(next);
                }

                X86BlockEmitter.EmitInitBlock(x, p, indices[0], shape.NeedsModeGuard, shape.ModeMask);

                for (int i = 0; i < indices.Length; i++)
                {
                    int index = indices[i];
                    shape.Nodes.TryGetValue(index, out int node);
                    p.CurrentBody = node >> 8;
                    p.CurrentMode = p.BlockMode & ~ModeFlags | (uint)(node & 0xFF);
                    if (jumpTargets.Contains(index))
                    {
                        // Another path can enter here: nothing known about registers survives.
                        FlushCycles(x, p);
                        p.GprCacheProducer = -1;
                        p.FlagsPosition = -1;
                        p.ForgetResolvedBases();
                    }
                    labels.Set(index, x.Position);
                    ref ISA.ICacheEntry op = ref cache[index];
                    int next = index + (HasDelaySlot(ref op) ? 2 : 1);

                    bool fallsThrough;
                    if (IsControlFlow(ref op)) p.ForgetResolvedBases();
                    if (EmitModeFault(x, p, index) || op.Index is ISA.OpIndexes.ASM_TRAPA or ISA.OpIndexes.ASM_SLEEP)
                        fallsThrough = false;
                    else if (IsConditionalBranch(ref op))
                        fallsThrough = EmitNativeBranch(x, p, index);
                    else if (shape.IsElidedAlwaysTakenBranch(index))
                        fallsThrough = EmitElidedAlwaysTakenControl(x, p, index);
                    else if (shape.IsInlineReturnJump(index))
                    {
                        EmitInlineReturn(x, p, index);
                        fallsThrough = false;
                    }
                    else if (IsRegisterJump(ref op))
                    {
                        EmitNativeRegisterJump(x, p, index);
                        fallsThrough = false;
                    }
                    else
                    {
                        EmitPlain(x, p, index);
                        fallsThrough = true;
                    }
                    // Host code is contiguous where the guest's is; any other continuation is an
                    // edge of its own.
                    if (fallsThrough && (i + 1 == indices.Length || indices[i + 1] != next))
                    {
                        FlushCycles(x, p);
                        EmitEdge(x, p, index, next);
                    }
                }

                p.ForgetResolvedBases();
                x.EmitColdPaths();
                foreach ((int rel32, int target) in branchPatches)
                {
                    if (!labels.TryGetValue(target, out int label))
                        throw new InvalidOperationException("SH4 JIT edge to an index without a label.");
                    x.PatchRel32(rel32, label);
                }
                Instructions.SH4.EmitDeferredMemoryPaths(x, p);

                result.CodeLength = x.Code.Count;
                result.InstructionIndices.SetLength(indices.Length);
                result.InstructionOffsets.SetLength(indices.Length);
                for (int k = 0; k < indices.Length; k++)
                {
                    result.InstructionIndices[k] = indices[k];
                    result.InstructionOffsets[k] = labels.TryGetValue(indices[k], out int at) ? at : -1;
                }
                return result;
            }

            // Instructions of a straight run through one base register: how far they reach around
            // its value now, and the alignment they need.
            internal static bool SelectMemoryBaseReuse(int index, int baseRegister, X64RegPlan p, out Instructions.BaseRun run)
            {
                run = new Instructions.BaseRun { Low = int.MaxValue, High = int.MinValue, Last = -1 };
                int accesses = 0, moved = 0, widest = 0;
                uint mode = p.CurrentMode;
                for (int k = index; k < _icacheEntries && k < index + 48; k++)
                {
                    ref ISA.ICacheEntry op = ref _icache[k];
                    if (!shape.Nodes.Contains(k) || k != index && jumpTargets.Contains(k) || op.Index == UndefinedOpcode || IsControlFlow(ref op))
                        break;
                    int step = 0;
                    if (Instructions.SH4.DecodeMemory(ref op, mode, out Instructions.MemoryAccess m) && m.Base == baseRegister)
                    {
                        if (m.Index < 0)
                        {
                            int at = moved + m.Displacement + (m.Store ? m.Adjust : 0), bytes = m.Bits >> 3;
                            int low = Math.Min(run.Low, at), high = Math.Max(run.High, at + bytes);
                            if (high - low > 2048 || accesses != 0 && ((at - run.AlignOffset) & (Math.Min(bytes, widest) - 1)) != 0)
                                break;
                            run.Low = low;
                            run.High = high;
                            if (bytes > widest) { widest = bytes; run.AlignOffset = at; }
                            run.Stores |= m.Store;
                            run.Last = k;
                            accesses++;
                        }
                        step = m.Adjust;
                        if (!m.Store && m.Data == baseRegister) break;
                    }
                    else if (op.Index == ISA.OpIndexes.ASM_ADD && op.Form == 1 && op.Reg1 == baseRegister)
                        step = (sbyte)op.Reg0;
                    else
                    {
                        GetRegisterUse(ref op, out _, out uint writes);
                        if ((writes & (1u << baseRegister)) != 0) break;
                    }
                    moved += step;
                    mode = ModeAfter(ref op, mode);
                }
                run.AlignMask = widest - 1;
                return accesses >= 4;
            }

            // An instruction that raises in the mode it runs in ends its path in the exception.
            private static bool EmitModeFault(X64Emitter x, X64RegPlan p, int index)
            {
                int fault = ModeFault(ref _icache[index], p.CurrentMode, p.DelaySlotBranchIndex >= 0);
                if (fault == 0 && _icache[index].Index is not (ISA.OpIndexes.ASM_TRAPA or ISA.OpIndexes.ASM_SLEEP))
                    return false;
                p.CurrentInstructionIndex = index;
                p.PendingCountCycles = pendingCycles;
                if (fault != 0) Instructions.Control.EmitRaise(x, p, fault);
                else X86InstructionDispatch.Emit(x, p, ref _icache[index]);
                pendingCycles = 0;
                return true;
            }

            // One instruction that is not control flow. Register-only ones and memory accesses
            // join the pending batch: a memory access's rare paths add the pending cycles
            // themselves before anything that sees the clock.
            private static void EmitPlain(X64Emitter x, X64RegPlan p, int index)
            {
                p.CurrentInstructionIndex = index;
                p.PendingCountCycles = pendingCycles;
                p.GprCacheWantMask = GprCacheWantAfter(index, p);
                if (!X86InstructionDispatch.Emit(x, p, ref _icache[index]))
                    throw new InvalidOperationException($"SH4 JIT: no emitter for {ISA.Disassemble((ushort)_icache[index].Raw32)}.");
                p.CurrentMode = ModeAfter(ref _icache[index], p.CurrentMode);
                pendingCycles++;
            }

            // The instruction in a delay slot; its branch is in the pending batch already. A rare
            // path that has to leave after it goes where the branch goes.
            private static void EmitDelaySlotInstruction(X64Emitter x, X64RegPlan p, int branchIndex, byte continuation, int continuationIndex)
            {
                int delayIndex = branchIndex + 1;
                p.CurrentInstructionIndex = delayIndex;
                p.PendingCountCycles = pendingCycles;
                p.DelaySlotBranchIndex = branchIndex;
                p.Continuation = continuation;
                p.ContinuationIndex = continuationIndex;
                p.GprCacheWantMask = p.GprCacheNearMask = 0;
                if (!EmitModeFault(x, p, delayIndex))
                {
                    if (!X86InstructionDispatch.Emit(x, p, ref _icache[delayIndex]))
                        throw new InvalidOperationException($"SH4 JIT: no emitter for {ISA.Disassemble((ushort)_icache[delayIndex].Raw32)}.");
                    pendingCycles++;
                }
                p.CurrentMode = ModeAfter(ref _icache[delayIndex], p.CurrentMode);
                p.DelaySlotBranchIndex = -1;
                p.Continuation = ContinueNext;
            }

            // Whether control may pass inside the block from one instruction to another: both
            // retained in the same body, the target compiled for the mode the source leaves in.
            // Between bodies only CALL and RET may go.
            private static bool IsInBlockEdge(X64RegPlan p, int target)
            {
                if (!shape.Nodes.TryGetValue(target, out int node))
                    return false;
                return node == X86BlockScanner.NodeOf(p.CurrentMode, p.CurrentBody);
            }

            // Go to target; the cycles are settled. Up-edges return to the dispatcher at the
            // budget, so no loop runs past the slice.
            private static void EmitEdge(X64Emitter x, X64RegPlan p, int from, int target)
            {
                if (!IsInBlockEdge(p, target))
                {
                    // Past the instruction, or past its delay slot.
                    bool runsOff = target == from + 1 || target == from + 2;
                    if (!runsOff) X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                    else if (shape.IsVerticalBranchBlock) X86BlockEmitter.EmitVerticalBlockExitBlock(x, p, target - 1);
                    else X86BlockEmitter.EmitNormalBlockExitBlock(x, p, target - 1);
                }
                else if (target > from)
                    branchPatches.Add((x.JmpRel32Placeholder(), target));
                else if (shape.PollingBranches.TryGetValue(from, out int cyclesPerPass))
                    branchPatches.Add((X86BlockEmitter.EmitConditionPollLoopBackEdge(x, p, target, cyclesPerPass), target));
                else
                    branchPatches.Add((X86BlockEmitter.EmitUpBranchInBlock(x, p, target), target));
            }

            // Jump on T: straight on the flags of the compare just emitted, else on the register.
            private static int EmitBranchConditionToTaken(X64Emitter x, X64RegPlan p, bool onTrue, int flagsCc)
            {
                if (flagsCc < 0)
                {
                    x.Test32RegReg(X64RegPlan.TFlag, X64RegPlan.TFlag);
                    flagsCc = 5;        // not zero: T = 1
                }
                return x.JccRel32Placeholder((byte)(0x80 | (onTrue ? flagsCc : flagsCc ^ 1)));
            }

            // BT, BF and their delayed forms. The not-taken path runs straight on; the taken one
            // is a jump to its label, or a path of its own at the end of the block.
            private static bool EmitNativeBranch(X64Emitter x, X64RegPlan p, int index)
            {
                ref ISA.ICacheEntry op = ref _icache[index];
                bool hasSlot = HasDelaySlot(ref op), onTrue = BranchesOnTrue(ref op);
                int target = op.bTarget;
                int flagsCc = p.FlagsPosition == x.Position ? p.FlagsCc : -1;
                bool cacheStands = p.GprCacheProducer == index - 1;

                // A register-only slot that leaves T alone runs once, ahead of the branch.
                bool slotFirst = false;
                if (hasSlot)
                {
                    ref ISA.ICacheEntry delay = ref _icache[index + 1];
                    GetRegisterUse(ref delay, out _, out uint writes);
                    slotFirst = IsCountBatchable(ref delay) && !IsOtherPageLiteral(index + 1) && (writes & UseT) == 0 && ModeFault(ref delay, p.CurrentMode, true) == 0;
                    if (slotFirst)
                    {
                        pendingCycles++;
                        int before = x.Position;
                        uint want = GprCacheWantAfter(index + 1, p);
                        if (cacheStands) p.GprCacheProducer = index;
                        p.CurrentInstructionIndex = index + 1;
                        p.PendingCountCycles = pendingCycles;
                        p.GprCacheWantMask = want;
                        X86InstructionDispatch.Emit(x, p, ref _icache[index + 1]);
                        p.CurrentMode = ModeAfter(ref delay, p.CurrentMode);
                        if (x.Position != before) flagsCc = -1;
                        cacheStands = p.GprCacheProducer == index + 1;
                        pendingCycles++;
                    }
                }

                if (!hasSlot || slotFirst)
                {
                    FlushCycles(x, p, hasSlot ? 0 : 1);
                    int taken = EmitBranchConditionToTaken(x, p, onTrue, flagsCc);
                    if (target > index && IsInBlockEdge(p, target))
                        branchPatches.Add((taken, target));
                    else
                    {
                        uint mode = p.CurrentMode;
                        int body = p.CurrentBody;
                        x.AddColdPath(taken, c =>
                        {
                            p.CurrentMode = mode;
                            p.CurrentBody = body;
                            EmitEdge(c, p, index, target);
                        });
                    }
                    if (shape.PollingBranches.Contains(index)) X86BlockEmitter.EmitPollLoopLeft(x);
                    p.GprCacheProducer = cacheStands ? index + (hasSlot ? 1 : 0) : -1;
                    return true;
                }

                // The slot may leave the block, so each path runs its own copy, knowing where it
                // goes next.
                FlushCycles(x, p, 1);
                int takenPath = EmitBranchConditionToTaken(x, p, onTrue, flagsCc);
                {
                    uint mode = p.CurrentMode;
                    int body = p.CurrentBody;
                    int guest0 = cacheStands ? p.GprCacheGuest[0] : -1, guest1 = cacheStands ? p.GprCacheGuest[1] : -1;
                    x.AddColdPath(takenPath, c =>
                    {
                        p.CurrentMode = mode;
                        p.CurrentBody = body;
                        p.GprCacheGuest[0] = guest0;
                        p.GprCacheGuest[1] = guest1;
                        p.GprCacheProducer = index;
                        pendingCycles = 0;
                        EmitDelaySlotInstruction(c, p, index, ContinueIndex, target);
                        FlushCycles(c, p);
                        EmitEdge(c, p, index, target);
                    });
                }
                if (shape.PollingBranches.Contains(index)) X86BlockEmitter.EmitPollLoopLeft(x);
                p.GprCacheProducer = cacheStands ? index : -1;
                EmitDelaySlotInstruction(x, p, index, ContinueIndex, index + 2);
                return true;
            }

            private static uint AddressOf(X64RegPlan p, int index) => (p.BlockMode & ~ModeFlags) + (uint)index * 2u;

            // BRA, BSR and calls into a routine this block holds. True: execution goes on after
            // the call.
            private static bool EmitElidedAlwaysTakenControl(X64Emitter x, X64RegPlan p, int index)
            {
                ref ISA.ICacheEntry op = ref _icache[index];
                int target = op.iTarget;
                if (p.GprCacheProducer == index - 1) p.GprCacheProducer = index;

                if (op.Index == ISA.OpIndexes.ASM_BRA)
                {
                    pendingCycles++;
                    EmitDelaySlotInstruction(x, p, index, ContinueIndex, target);
                    FlushCycles(x, p);
                    EmitEdge(x, p, index, target);
                    return false;
                }

                bool inlined = shape.TryGetForcedNext(index + 1, out int footer);
                if (op.Index == ISA.OpIndexes.ASM_JSR)
                {
                    // The address came from the literal pool; the register decides.
                    target = footer;
                    shape.PredictedTargets.TryGetValue(index, out int address);
                    GprCache.Cmp32Imm(x, p, (int)op.Reg0, address);
                    int cycles = pendingCycles;
                    uint mode = p.CurrentMode;
                    int body = p.CurrentBody;
                    x.AddColdPath(x.JnzRel32Placeholder(), c =>
                    {
                        p.CurrentMode = mode;
                        p.CurrentBody = body;
                        p.GprCacheProducer = -1;
                        pendingCycles = cycles;
                        EmitNativeRegisterJump(c, p, index);
                    });
                }
                x.MovMem32Imm32(X64RegPlan.Bank, X64RegPlan.RegOffset(PR), (int)(AddressOf(p, index) + 4));
                pendingCycles++;
                EmitDelaySlotInstruction(x, p, index, ContinueIndex, target);
                FlushCycles(x, p);
                p.GprCacheProducer = -1;
                if (!inlined)
                {
                    EmitEdge(x, p, index, target);
                    return false;
                }

                // The return address the routine's RTS must find in PR rides on the stack, which
                // also keeps RSP aligned in the routine.
                x.PushImm32((int)(AddressOf(p, index) + 4));
                branchPatches.Add((x.CallRel32Placeholder(), footer));
                x.AddRspImm8(8);
                jumpTargets.Add(index + 2);
                return true;
            }

            // RTS in an inlined routine: back to the CALL when PR is what that call linked, and
            // an ordinary register jump when it is not.
            private static void EmitInlineReturn(X64Emitter x, X64RegPlan p, int index)
            {
                bool cacheStands = p.GprCacheProducer == index - 1;
                x.Mov32(X64Reg.RAX, X64RegPlan.Bank, X64RegPlan.RegOffset(PR));
                x.Cmp32(X64Reg.RAX, X64Reg.RSP, 8);
                int cycles = pendingCycles;
                uint mode = p.CurrentMode;
                int body = p.CurrentBody;
                x.AddColdPath(x.JnzRel32Placeholder(), c =>
                {
                    p.CurrentMode = mode;
                    p.CurrentBody = body;
                    p.GprCacheProducer = -1;
                    pendingCycles = cycles;
                    EmitNativeRegisterJump(c, p, index);
                });
                // Where a slot that has to leave the block goes on.
                if (!IsCountBatchable(ref _icache[index + 1]) || IsOtherPageLiteral(index + 1))
                    x.MovMem32(X64RegPlan.RunState, RunStateGlobalNewAddressOffset, X64Reg.RAX);
                pendingCycles++;
                if (cacheStands) p.GprCacheProducer = index;
                EmitDelaySlotInstruction(x, p, index, ContinueRegister, 0);
                FlushCycles(x, p);
                x.Ret();
            }

            // JMP, JSR, BRAF, BSRF, RTS: the target is read before the slot runs.
            private static void EmitNativeRegisterJump(X64Emitter x, X64RegPlan p, int index)
            {
                ref ISA.ICacheEntry op = ref _icache[index];
                if (op.Index == ISA.OpIndexes.ASM_RTE)
                {
                    EmitReturnFromException(x, p, index);
                    return;
                }
                bool cacheStands = p.GprCacheProducer == index - 1;
                if (!cacheStands) GprCache.Clear(p);
                uint next = AddressOf(p, index) + 4;
                X64Reg target = X64Reg.RAX;
                if (op.Index == ISA.OpIndexes.ASM_RTS)
                    x.Mov32(X64Reg.RAX, X64RegPlan.Bank, X64RegPlan.RegOffset(PR));
                else if (op.Index == ISA.OpIndexes.ASM_BRAF || op.Index == ISA.OpIndexes.ASM_BSRF)
                    GprCache.ReadAddress32(x, p, X64Reg.RAX, (int)op.Reg0, (int)next);
                else
                    target = GprCache.Source32(x, p, (int)op.Reg0, X64Reg.RAX);
                x.MovMem32(X64RegPlan.RunState, RunStateGlobalNewAddressOffset, target);
                if (op.Index == ISA.OpIndexes.ASM_JSR || op.Index == ISA.OpIndexes.ASM_BSRF)
                    x.MovMem32Imm32(X64RegPlan.Bank, X64RegPlan.RegOffset(PR), (int)next);
                pendingCycles++;
                if (cacheStands) p.GprCacheProducer = index;
                EmitDelaySlotInstruction(x, p, index, ContinueRegister, 0);
                FlushCycles(x, p);
                X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
            }

            // RTE: SR comes back before the slot runs, so the slot runs in the restored mode and
            // banks; then the link takes over, since what SR masked may be accepted now.
            private static void EmitReturnFromException(X64Emitter x, X64RegPlan p, int index)
            {
                x.Mov32(X64Reg.RAX, X64RegPlan.Bank, X64RegPlan.RegOffset(SPC));
                x.MovMem32(X64RegPlan.RunState, RunStateGlobalNewAddressOffset, X64Reg.RAX);
                x.Mov32(X64Reg.RAX, X64RegPlan.Bank, X64RegPlan.RegOffset(SSR));
                Instructions.Control.EmitWriteSR(x);
                GprCache.Clear(p);
                pendingCycles++;
                // The slot is compiled for a restored mode that allows it; one that forbids it raises.
                p.CurrentMode &= ~(ModeFD | ModeUser);
                foreach (uint bit in new[] { ModeFD, ModeUser })
                {
                    int fault = ModeFault(ref _icache[index + 1], p.CurrentMode | bit, true);
                    if (fault == 0 || fault == ModeFault(ref _icache[index + 1], p.CurrentMode, true))
                        continue;
                    int pending = pendingCycles;
                    x.TestMem8Imm8(X64RegPlan.RunState, RunStateModeOffset, (byte)bit);
                    x.AddColdPath(x.JnzRel32Placeholder(), c =>
                    {
                        p.PendingCountCycles = pending;
                        p.CurrentInstructionIndex = index + 1;
                        p.DelaySlotBranchIndex = index;
                        Instructions.Control.EmitRaise(c, p, fault);
                        p.DelaySlotBranchIndex = -1;
                    });
                }
                EmitDelaySlotInstruction(x, p, index, ContinueRegister, 0);
                FlushCycles(x, p);
                x.JmpAbsoluteRel32(p.ChainLink3Ptr);
            }
        }
    }
}
