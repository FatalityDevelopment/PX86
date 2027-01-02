using OpIndexes = global::PX86.R3000A.OpIndexes;
using System;
using System.Collections.Generic;
using PX86;
using static global::PX86.PS2Emulator.IOP.IOP;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        internal sealed class X86BuildResult
        {
            // Temporary, thread-owned buffers: the caller must allocate/copy native
            // code before starting another compilation on the same thread.
            public X64Emitter Emitter;
            public byte[] Code = Array.Empty<byte>();
            public int CodeLength;
            public byte[] WindowsUnwindInfo = Array.Empty<byte>();
            public int WindowsUnwindInfoLength;
            public bool NativeComplete;
            public int NativeOpCount;
            public int EmittedX86InstructionCount;
            public int TerminalBounceIndex = -1;
            public X86BlockShape Shape;
        }

        internal static class X86BlockBuilder
        {
            private sealed class ArrayIndexSet
            {
                private int _min;
                private bool[] _values = Array.Empty<bool>();

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public void Reset(int min, int max)
                {
                    _min = min;
                    int length = Math.Max(1, max - min + 1);
                    if (_values.Length < length)
                        _values = new bool[length];
                    else
                        Array.Clear(_values, 0, length);
                    _length = length;
                }

                private int _length;

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public void Reset(int[] indices, int min, int max)
                {
                    Reset(min, max);
                    for (int i = 0; i < indices.Length; i++) Add(indices[i]);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public void Add(int index)
                {
                    int offset = index - _min;
                    if ((uint)offset < (uint)_length) _values[offset] = true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public bool Contains(int index)
                {
                    int offset = index - _min;
                    return (uint)offset < (uint)_length && _values[offset];
                }
            }

            private sealed class ArrayIndexMap
            {
                private int _min;
                private int _length;
                private int[] _values = Array.Empty<int>();
                private bool[] _present = Array.Empty<bool>();

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public void Reset(int min, int max)
                {
                    _min = min;
                    _length = Math.Max(1, max - min + 1);
                    if (_values.Length < _length)
                    {
                        _values = new int[_length];
                        _present = new bool[_length];
                    }
                    else
                        Array.Clear(_present, 0, _length);
                }

                public int this[int index]
                {
                    set
                    {
                        int offset = index - _min;
                        if ((uint)offset < (uint)_length)
                        {
                            _values[offset] = value;
                            _present[offset] = true;
                        }
                    }
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public bool TryGetValue(int index, out int value)
                {
                    int offset = index - _min;
                    if ((uint)offset < (uint)_length && _present[offset])
                    {
                        value = _values[offset];
                        return true;
                    }
                    value = 0;
                    return false;
                }
            }

            private struct BranchPatch
            {
                public int Rel32;
                public int TargetIndex;
            }

            [ThreadStatic] private static X64Emitter _emitter;
            [ThreadStatic] private static X86BuildResult _result;
            [ThreadStatic] private static ArrayIndexSet _retained;
            [ThreadStatic] private static ArrayIndexSet _consumedDelays;
            [ThreadStatic] private static ArrayIndexSet _jumpTargets;
            [ThreadStatic] private static ArrayIndexMap _labels;
            [ThreadStatic] private static List<BranchPatch> _patches;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static X86BuildResult Build(
                IOP iop,
                IopDecodedOps cache,
                X86BlockShape shape,
                X64RegPlan plan,
                X86InstructionSet instructionSet)
            {
                X86BuildResult result = _result ??= new X86BuildResult();
                result.Shape = shape;
                result.NativeComplete = false;
                result.NativeOpCount = 0;
                result.EmittedX86InstructionCount = 0;
                result.TerminalBounceIndex = -1;
                result.CodeLength = 0;
                result.WindowsUnwindInfoLength = 0;
                if (iop == null || cache == null || shape == null ||
                    shape.OrderedIndices == null || shape.OrderedIndices.Length == 0)
                    return result;

                int[] indices = shape.OrderedIndices;
                X64RegPlan p = plan ?? X64RegPlan.Default();
                X86InstructionSet set = instructionSet ?? X86InstructionDispatch.ActiveInstructionSet;
                X64Emitter x = _emitter ??= new X64Emitter();
                x.Reset();

                JitICacheEntry* nativeCache = cache.Jit;
                if (nativeCache == null)
                    return result;

                int startIndex = indices[0];
                p.ICacheBasePtr = (long)nativeCache;
                p.ICacheCount = cache.Count;
                p.ClearAllConstGpr();
                p.HotAluGpr = 0;
                p.HotIn = 0;
                p.OmitIsolatedModeGuard = false;
                p.IsolatedCopy = false;
                p.PendingCount = 0;
                ChooseMapBase(cache, indices, p);
                X86BlockEmitter.EmitInitBlock(x, p, iop);

                int minIndex = indices[0];
                int maxIndex = indices[0];
                for (int i = 1; i < indices.Length; i++)
                {
                    if (indices[i] < minIndex) minIndex = indices[i];
                    if (indices[i] > maxIndex) maxIndex = indices[i];
                }
                ArrayIndexSet retained = _retained ??= new ArrayIndexSet();
                retained.Reset(indices, minIndex, maxIndex);
                ArrayIndexSet consumedDelays = _consumedDelays ??= new ArrayIndexSet();
                consumedDelays.Reset(minIndex, maxIndex + 1);
                ArrayIndexMap labels = _labels ??= new ArrayIndexMap();
                labels.Reset(minIndex, maxIndex);
                List<BranchPatch> patches = _patches ??= new List<BranchPatch>(8);
                patches.Clear();
                ArrayIndexSet jumpTargets = _jumpTargets ??= new ArrayIndexSet();
                jumpTargets.Reset(minIndex, maxIndex);

                for (int n = 0; n < indices.Length; n++)
                {
                    int idx = indices[n];
                    if ((uint)idx >= (uint)cache.Count)
                        continue;

                    if (shape.IsInlineBranch(idx) || shape.IsElidedAlwaysTakenBranch(idx))
                    {
                        jumpTargets.Add(idx + 2);
                        jumpTargets.Add(IsConditionalBranch(ref cache[idx]) ? cache[idx].bTarget : cache[idx].iTarget);
                    }
                    if (shape.TryGetForcedNext(idx, out int forcedNext))
                        jumpTargets.Add(forcedNext);
                    if (shape.TryGetTerminalControlTargetAfterDelay(idx, out int terminalTarget))
                        jumpTargets.Add(terminalTarget);

                    if ((shape.IsInlineBranch(idx) || shape.IsElidedAlwaysTakenBranch(idx)) &&
                        n + 1 < indices.Length && indices[n + 1] == idx + 1)
                        consumedDelays.Add(idx + 1);
                    else if (IsRegisterJump(ref cache[idx]) && shape.IsRegisterJumpDelayExit(idx + 1) &&
                             n + 1 < indices.Length && indices[n + 1] == idx + 1)
                        consumedDelays.Add(idx + 1);

                    // An inlined call's return delay slot returns through its own jr ra, so it is
                    // no entry point, not even when the next function starts at that instruction.
                    if (shape.IsInlineReturnDelay(idx))
                        consumedDelays.Add(idx);
                }

                List<IsolatedRun> isolatedRuns = _isolatedRuns ??= new List<IsolatedRun>(16);
                isolatedRuns.Clear();
                IsolatedRun isolatedRun = default;
                int runEnd = -1;
                for (int pos = 0; pos < indices.Length; pos++)
                {
                    int index = indices[pos];
                    if ((uint)index >= (uint)cache.Count)
                    {
                        result.TerminalBounceIndex = index;
                        return result;
                    }

                    bool isNop = cache[index].Index == global::PX86.R3000A.OpIndexes.ASM_SLL && cache[index].u32 == 0;
                    // A target must not execute the COUNT credit of what precedes it.
                    if (jumpTargets.Contains(index))
                        X86BlockEmitter.EmitFlushCount(x, p);

                    if (!consumedDelays.Contains(index))
                        labels[index] = x.Position;

                    ref ICacheEntry op = ref cache[index];
                    op.iIndex = index;

                    // Preserve exact constants only across a straight-line emission
                    // span. Any retained branch target/gap is a possible merge point,
                    // so start that instruction with no predecessor assumptions.
                    bool constMergePoint =
                        pos == 0 ||
                        (jumpTargets.Contains(index) && index != startIndex) ||
                        (pos > 0 && indices[pos - 1] + 1 != index);
                    if (constMergePoint)
                    {
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                    }

                    // The first access of a straight run tests isolated cache mode for all of them.
                    if (pos > runEnd && IsMemoryOp(op.Index) && !shape.IsInlineReturnDelay(index))
                    {
                        runEnd = LastAccessOfRun(cache, indices, pos, jumpTargets, shape);
                        x.TestMem32Imm(p.CPrBase, X64RegPlan.CprOffset(12), 1 << 16);
                        isolatedRun = new IsolatedRun
                        {
                            Entry = x.JnzRel32Placeholder(), First = pos, Last = runEnd,
                            PendingCount = p.PendingCount, Hot = p.HotAluGpr, ConstMask = p.ConstGprMask,
                            Consts = p.ConstGprMask != 0 && runEnd != pos ? (uint[])p.ConstGprVal.Clone() : null
                        };
                        p.OmitIsolatedModeGuard = true;
                    }

                    int followed = pos + (shape.IsInlineReturnDelay(index) ? 1 : 2);
                    p.NextIndex = followed < indices.Length ? indices[followed] : -1;
                    if (shape.IsInlineBranch(index) || shape.IsElidedAlwaysTakenBranch(index))
                    {
                        if (pos + 1 >= indices.Length || indices[pos + 1] != index + 1 ||
                            !EmitControlPair(iop, x, p, set, cache, shape, retained, consumedDelays,
                                             patches, startIndex, pos, index, ref op))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount += 2;
                        pos++;
                        p.PendingCount = 0;
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                        continue;
                    }

                    if (IsRegisterJump(ref op) && shape.IsRegisterJumpDelayExit(index + 1))
                    {
                        if (pos + 1 >= indices.Length || indices[pos + 1] != index + 1 ||
                            !EmitRegisterJumpPair(x, p, set, cache, pos, index, ref op))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount += 2;
                        pos++;
                        p.PendingCount = 0;
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                        continue;
                    }

                    if (shape.IsInlineReturnDelay(index))
                    {
                        if (!EmitInlineReturnDelay(x, p, set, cache, shape, retained,
                                                   consumedDelays, patches, startIndex, pos, index))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount++;
                        p.PendingCount = 0;
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                        continue;
                    }

                    if (IsControlFlowWithDelaySlot(ref op))
                    {
                        result.TerminalBounceIndex = index;
                        return result;
                    }

                    if (isNop)
                        p.PendingCount++;
                    else if (!set.TryEmit(x, p, ref op))
                    {
                        result.TerminalBounceIndex = index;
                        return result;
                    }
                    else
                    {
                        TrackConstants(p, ref op);
                    }

                    if (pos == runEnd && p.OmitIsolatedModeGuard)
                    {
                        p.OmitIsolatedModeGuard = false;
                        isolatedRun.Resume = x.Position;
                        isolatedRun.HotAfter = p.HotAluGpr;
                        isolatedRuns.Add(isolatedRun);
                    }

                    result.NativeOpCount++;

                    bool terminalInstruction =
                        op.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL ||
                        op.Index == global::PX86.R3000A.OpIndexes.ASM_BREAK ||
                        IsUnconditionalTrap(op.Index);

                    if (terminalInstruction)
                    {
                        p.PendingCount = 0;
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                        continue;
                    }

                    bool verticalBodyEnd =
                        shape.IsVerticalBranchBlock &&
                        index >= shape.VerticalTargetIndex &&
                        index < shape.VerticalBranchIndex &&
                        index + 1 == shape.VerticalBranchIndex;

                    if (verticalBodyEnd)
                    {
                        X86BlockEmitter.EmitVerticalBlockExitBlock(x, p, index, 0);
                        p.PendingCount = 0;
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                        continue;
                    }

                    int nextIndex = pos + 1 < indices.Length ? indices[pos + 1] : -1;
                    bool gapIsElidedTerminalReturn =
                        pos + 1 < indices.Length &&
                        indices[pos + 1] == index + 2 &&
                        shape.IsInlineReturnJump(index + 1) &&
                        shape.IsInlineReturnDelay(indices[pos + 1]);

                    bool gap = nextIndex < 0 ||
                               (nextIndex != index + 1 && !gapIsElidedTerminalReturn);
                    if (gap)
                    {
                        X86BlockEmitter.EmitNormalBlockExitBlock(x, p, index, 0);
                        p.PendingCount = 0;
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                    }
                }

                for (int n = 0; n < patches.Count; n++)
                {
                    BranchPatch patch = patches[n];
                    if (!labels.TryGetValue(patch.TargetIndex, out int label))
                    {
                        result.TerminalBounceIndex = patch.TargetIndex;
                        return result;
                    }
                    x.PatchRel32(patch.Rel32, label);
                }

                x.BeginColdCode();
                if (!EmitIsolatedRuns(x, p, set, cache, indices, isolatedRuns))
                    return result;
                EmitSpecialMemoryFooter(x);
                X86BlockEmitter.EmitNativeInvalidationFooter(x, p);
                result.Emitter = x;
                result.Code = x.Code.Buffer;
                result.CodeLength = x.Code.Count;
                result.WindowsUnwindInfo = x.GetWindowsUnwindBuffer(out int unwindLength);
                result.WindowsUnwindInfoLength = unwindLength;
                result.EmittedX86InstructionCount = EnableTraceLog ? CountX86Instructions(result.Code, result.CodeLength) : 0;
                result.NativeComplete = result.CodeLength != 0 && result.NativeOpCount != 0;
                return result;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitControlPair(
                IOP iop,
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                IopDecodedOps cache,
                X86BlockShape shape,
                ArrayIndexSet retained,
                ArrayIndexSet consumedDelays,
                List<BranchPatch> patches,
                int startIndex,
                int pos,
                int branchIndex,
                ref ICacheEntry op)
            {
                int delayIndex = branchIndex + 1;
                ref ICacheEntry delay = ref cache[delayIndex];
                delay.iIndex = delayIndex;

                if (IsConditionalBranch(ref op))
                    return EmitConditionalPair(x, p, set, cache, shape, retained, consumedDelays,
                                               patches, startIndex, pos, branchIndex, delayIndex, ref op, ref delay);

                if (op.Index != global::PX86.R3000A.OpIndexes.ASM_J && op.Index != global::PX86.R3000A.OpIndexes.ASM_JAL)
                    return false;

                int target = op.iTarget;
                if (op.Index == global::PX86.R3000A.OpIndexes.ASM_JAL)
                    EmitLinkWrite(x, p, 31, op.iIndex);

                // A plain J-to-self is the IOP idle/park form. Publish the park byte
                // but still execute the architectural delay slot and return through
                // the normal terminal edge below.
                if (op.Index == global::PX86.R3000A.OpIndexes.ASM_J && target == branchIndex)
                {
                    x.MovMem8Imm8(p.IsBranchingBase, RunStateIsParked, 1);
                }

                // Preserve the existing IOP HLE jump hook exactly. It remains a control
                // emission concern; no instruction emitter is modified.
                if (op.Index == global::PX86.R3000A.OpIndexes.ASM_J)
                {
                    int hleIndex = GetJumpHleIndexOverride(ref delay);
                    long hleHook = hleIndex >= 0 ? ResolveJumpHleHookPtr(iop, branchIndex, hleIndex) : 0;
                    if (hleHook != 0)
                    {
                        // HLE handlers inspect architectural execution state. Publish
                        // the index of the J instruction before crossing into managed HLE.
                        x.MovMem32Imm32(p.IsBranchingBase, RunStateGlobalIndex, branchIndex);
                        X86BlockEmitter.EmitPublishCount(x, p);
                        x.MovReg64Imm64(X64Reg.RAX, hleHook);
                        x.CallReg(X64Reg.RAX);
                        X86BlockEmitter.EmitReloadCount(x, p);
                        x.Cmp32Imm(X64Reg.RAX, 0);
                        int declined = x.JeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RAX, 1);
                        int accepted = x.JeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RAX, 2);
                        int redirected = x.JeRel32Placeholder();
                        X86BlockEmitter.EmitExceptionEaxExitBlock(x, p, branchIndex);
                        x.PatchRel32(accepted, x.Position);
                        EmitHleAcceptedExitBlock(x, p, branchIndex);
                        x.PatchRel32(redirected, x.Position);
                        EmitHleRedirectExitBlock(x, p, branchIndex);
                        x.PatchRel32(declined, x.Position);
                    }
                }

                if (!EmitDelay(x, p, set, ref delay, out bool terminated))
                    return false;
                if (terminated)
                    return true;

                if (shape.TryGetForcedNext(delayIndex, out int forced))
                    target = forced;
                else if (shape.TryGetTerminalControlTargetAfterDelay(delayIndex, out int terminal))
                    target = terminal;

                bool verticalBlockHeadTakenEdge =
                    shape.IsVerticalBranchBlock &&
                    branchIndex == shape.VerticalBranchIndex &&
                    target == shape.VerticalTargetIndex;

                EmitEdge(x, p, retained, consumedDelays, patches, startIndex,
                         target, branchIndex, terminalBranch: true,
                         allowBackwardNative: verticalBlockHeadTakenEdge);
                return true;
            }

            // A jump to what this block already holds would loop without testing the cycles left.
            private static bool Emitted(int index) => _labels.TryGetValue(index, out _);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitConditionalPair(
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                IopDecodedOps cache,
                X86BlockShape shape,
                ArrayIndexSet retained,
                ArrayIndexSet consumedDelays,
                List<BranchPatch> patches,
                int startIndex,
                int pos,
                int branchIndex,
                int delayIndex,
                ref ICacheEntry op,
                ref ICacheEntry delay)
            {
                int target = op.bTarget;
                int fallthrough = branchIndex + 2;

                // Exact EE Up-Branch Two-Stage authority.
                // A retained index only has a native label when it is not a delay slot
                // consumed by paired control emission.
                bool targetRetained = retained.Contains(target) && !consumedDelays.Contains(target) && !Emitted(target);
                bool fallthroughRetained = retained.Contains(fallthrough) && !consumedDelays.Contains(fallthrough) && !Emitted(fallthrough);

                // Only a block whose HEAD is the scanner-classified up-branch may jump
                // natively into its retained vertical body. The body returns through the
                // vertical exit (isBranching=4). Every other up/self taken edge is terminal.
                bool verticalHeadTakenEdge =
                    shape != null &&
                    shape.IsVerticalBranchBlock &&
                    branchIndex == shape.VerticalBranchIndex &&
                    target == shape.VerticalTargetIndex &&
                    targetRetained &&
                    target != startIndex;

                bool terminalTaken = !verticalHeadTakenEdge && (!targetRetained || target <= branchIndex);

                // Never patch a fallthrough edge back to the native block head. That would
                // bypass RunBlocks, interrupt handling, and cycle accounting.
                bool terminalFallthrough = !fallthroughRetained || fallthrough == startIndex;

                bool likely = IsLikelyBranch(ref op);
                bool link = IsLinkBranch(ref op);
                bool spins = !link && target == branchIndex && branchIndex == startIndex && delay.u32 == 0;
                if (link)
                {
                    EmitLinkWrite(x, p, 31, op.iIndex);
                }
                p.HotIn = link ? 0 : p.HotAluGpr;
                int takenRel = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);
                int pendingCount = p.PendingCount;
                if (!constKnown && takenRel < 0)
                    return false;

                if (constKnown)
                {
                    if (constTaken)
                    {

                        if (target == branchIndex)
                        {
                            x.MovMem8Imm8(p.IsBranchingBase, RunStateSystemHault, 1);
                        }

                        if (!EmitDelay(x, p, set, ref delay, out bool delayTerminated))
                            return false;
                        if (!delayTerminated)
                        {
                            if (terminalTaken)
                                X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target, spins);
                            else
                                patches.Add(new BranchPatch { Rel32 = EmitJump(x, p), TargetIndex = target });
                        }
                    }
                    else
                    {
                        if (!likely)
                        {
                            if (!EmitDelay(x, p, set, ref delay, out bool delayTerminated))
                                return false;
                            if (delayTerminated)
                                return true;
                        }

                        if (terminalFallthrough)
                            X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0);
                        else
                            patches.Add(new BranchPatch { Rel32 = EmitJump(x, p), TargetIndex = fallthrough });
                    }
                    return true;
                }

                // EE order: emit the not-taken host path first. A branch-likely skips
                // its delay slot when not taken.
                if (!likely)
                {
                    if (!EmitDelay(x, p, set, ref delay, out bool delayTerminated))
                        return false;
                    if (delayTerminated)
                    {
                        x.PatchRel32(takenRel, x.Position);
                        p.PendingCount = pendingCount;
                        if (!EmitDelay(x, p, set, ref delay, out delayTerminated))
                            return false;
                        if (!delayTerminated)
                        {
                            if (terminalTaken)
                                X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                            else
                                patches.Add(new BranchPatch { Rel32 = EmitJump(x, p), TargetIndex = target });
                        }
                        return true;
                    }
                }

                if (terminalFallthrough)
                    X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0);
                else
                    patches.Add(new BranchPatch { Rel32 = EmitJump(x, p), TargetIndex = fallthrough });

                x.PatchRel32(takenRel, x.Position);
                p.PendingCount = pendingCount;
                if (!EmitDelay(x, p, set, ref delay, out bool takenDelayTerminated))
                    return false;
                if (!takenDelayTerminated)
                {
                    if (terminalTaken)
                        X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target, spins);
                    else
                        EmitLastJump(x, p, patches, target);
                }
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitInlineReturnDelay(
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                IopDecodedOps cache,
                X86BlockShape shape,
                ArrayIndexSet retained,
                ArrayIndexSet consumedDelays,
                List<BranchPatch> patches,
                int startIndex,
                int delayPos,
                int delayIndex)
            {
                if (!shape.TryGetForcedNext(delayIndex, out int forcedNext))
                    return false;

                int jumpIndex = delayIndex - 1;
                if ((uint)jumpIndex >= (uint)cache.Count)
                    return false;

                x.Mov32(p.T1, p.IsBranchingBase, RunStateBaseAddress);
                x.Or32Imm(p.T1, forcedNext << 2);
                x.Mov32(p.T0, p.GPrBase, X64RegPlan.GprOffset(31));
                x.Cmp32RegReg(p.T0, p.T1);
                int raMatches = x.JeRel32Placeholder();
                int pendingCount = p.PendingCount;

                // Redirected RA: capture the real runtime JR target, execute the delay,
                // then perform the standard register-jump handoff.
                x.Mov32(X64Reg.RCX, p.GPrBase, X64RegPlan.GprOffset(31));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, jumpIndex);
                ref ICacheEntry redirectedDelay = ref cache[delayIndex];
                redirectedDelay.iIndex = delayIndex;
                if (!EmitDelay(x, p, set, ref redirectedDelay, out bool redirectedTerminated))
                    return false;
                if (!redirectedTerminated)
                    X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);

                // Expected RA: execute the same architectural delay slot and resume at
                // the scanner-owned continuation label.
                x.PatchRel32(raMatches, x.Position);
                p.PendingCount = pendingCount;
                ref ICacheEntry inlineDelay = ref cache[delayIndex];
                inlineDelay.iIndex = delayIndex;
                if (!EmitDelay(x, p, set, ref inlineDelay, out bool inlineTerminated))
                    return false;
                if (!inlineTerminated)
                    EmitEdge(x, p, retained, consumedDelays, patches, startIndex,
                             forcedNext, jumpIndex, terminalBranch: true, allowBackwardNative: true);
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitRegisterJumpPair(
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                IopDecodedOps cache,
                int pos,
                int jumpIndex,
                ref ICacheEntry op)
            {
                int delayIndex = jumpIndex + 1;
                ref ICacheEntry delay = ref cache[delayIndex];
                delay.iIndex = delayIndex;

                // Capture the runtime target before JALR writes its link register.
                x.Mov32(X64Reg.RCX, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, jumpIndex);

                if (op.Index == global::PX86.R3000A.OpIndexes.ASM_JALR && op.Rd != 0)
                    EmitLinkWrite(x, p, op.Rd, op.iIndex);

                if (!EmitDelay(x, p, set, ref delay, out bool terminated))
                    return false;
                if (!terminated)
                    X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitDelay(
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                ref ICacheEntry delay,
                out bool terminated)
            {
                // All IOP control pairs execute a delay slot. The branch/jump has
                // succeeded before entering it; a fault in the slot retires only this.
                p.PendingCount++;
                p.HotAluGpr = 0;
                p.ClearAllConstGpr();
                p.EmittingDelaySlot = true;
                bool emitted = set.TryEmit(x, p, ref delay);
                p.EmittingDelaySlot = false;
                if (!emitted)
                {
                    terminated = false;
                    return false;
                }

                terminated =
                    delay.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL ||
                    delay.Index == global::PX86.R3000A.OpIndexes.ASM_BREAK ||
                    IsControlFlow(delay.Index) ||
                    IsUnconditionalTrap(delay.Index);
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitEdge(
                X64Emitter x,
                X64RegPlan p,
                ArrayIndexSet retained,
                ArrayIndexSet consumedDelays,
                List<BranchPatch> patches,
                int startIndex,
                int target,
                int sourceIndex,
                bool terminalBranch,
                bool allowBackwardNative)
            {
                // EE branch authority: retained forward targets may stay native.
                // Up/self targets are terminal, except an explicitly classified
                // two-stage vertical-head edge or scanner-expanded JR-RA continuation.
                bool nativeTarget =
                    retained.Contains(target) && !Emitted(target) &&
                    !consumedDelays.Contains(target) &&
                    target != startIndex &&
                    (target > sourceIndex || allowBackwardNative);
                if (nativeTarget)
                {
                    EmitLastJump(x, p, patches, target);
                    return;
                }

                if (terminalBranch)
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                else
                    X86BlockEmitter.EmitNormalBlockExitBlock(x, p, sourceIndex + 1, 0);
            }

            // The last access of the straight run starting at an access: nothing in it can change
            // CP0 Status bit 16 (only MTC0 does) or be entered from outside, so one test covers it.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int LastAccessOfRun(IopDecodedOps cache, int[] indices, int pos,
                ArrayIndexSet jumpTargets, X86BlockShape shape)
            {
                int last = pos;
                for (int k = pos; k < indices.Length; k++)
                {
                    int index = indices[k];
                    if ((uint)index >= (uint)cache.Count || index != indices[pos] + (k - pos))
                        break;
                    if (k != pos && jumpTargets.Contains(index))
                        break;
                    if (shape.IsInlineReturnDelay(index) || shape.IsInlineBranch(index) ||
                        shape.IsElidedAlwaysTakenBranch(index))
                        break;
                    ref ICacheEntry op = ref cache[index];
                    if (op.Index < 0 || IsControlFlow(op.Index) || op.Index == global::PX86.R3000A.OpIndexes.ASM_MTC0 ||
                        IsTerminalSystemControl(op.Index))
                        break;
                    if (IsMemoryOp(op.Index))
                        last = k;
                    if (shape.IsVerticalBranchBlock &&
                        index >= shape.VerticalTargetIndex &&
                        index < shape.VerticalBranchIndex &&
                        index + 1 == shape.VerticalBranchIndex)
                        break;
                }
                return last;
            }

            private struct IsolatedRun
            {
                public int Entry, Resume, First, Last, PendingCount, Hot, HotAfter;
                public uint ConstMask;
                public uint[] Consts;
            }
            [ThreadStatic] private static List<IsolatedRun> _isolatedRuns;

            // Isolated cache mode's way through the runs above: the same instructions with the
            // accesses left out, back to the end of the run.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitIsolatedRuns(X64Emitter x, X64RegPlan p, X86InstructionSet set,
                IopDecodedOps cache, int[] indices, List<IsolatedRun> runs)
            {
                p.IsolatedCopy = true;
                p.EmittingDelaySlot = false;
                bool complete = true;
                foreach (IsolatedRun run in runs)
                {
                    x.PatchRel32(run.Entry, x.Position);
                    p.PendingCount = run.PendingCount;
                    p.HotAluGpr = run.Hot;
                    p.ConstGprMask = run.ConstMask;
                    if (run.Consts != null)
                        Array.Copy(run.Consts, p.ConstGprVal, run.Consts.Length);
                    for (int k = run.First; k <= run.Last && complete; k++)
                    {
                        ref ICacheEntry op = ref cache[indices[k]];
                        op.iIndex = indices[k];
                        if (op.u32 == 0)
                            p.PendingCount++;
                        else
                            complete = set.TryEmit(x, p, ref op);
                        TrackConstants(p, ref op);
                    }
                    if (run.HotAfter != 0)
                        x.Mov32(p.T0, p.GPrBase, X64RegPlan.GprOffset(run.HotAfter));
                    x.PatchRel32(x.JmpRel32Placeholder(), run.Resume);
                }
                p.IsolatedCopy = false;
                return complete;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool IsMemoryOp(int op)
            {
                return op == global::PX86.R3000A.OpIndexes.ASM_LB || op == global::PX86.R3000A.OpIndexes.ASM_LBU ||
                       op == global::PX86.R3000A.OpIndexes.ASM_LH || op == global::PX86.R3000A.OpIndexes.ASM_LHU ||
                       op == global::PX86.R3000A.OpIndexes.ASM_LW || op == global::PX86.R3000A.OpIndexes.ASM_LWL || op == global::PX86.R3000A.OpIndexes.ASM_LWR ||
                       op == global::PX86.R3000A.OpIndexes.ASM_SB || op == global::PX86.R3000A.OpIndexes.ASM_SH ||
                       op == global::PX86.R3000A.OpIndexes.ASM_SW || op == global::PX86.R3000A.OpIndexes.ASM_SWL || op == global::PX86.R3000A.OpIndexes.ASM_SWR;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void ChooseMapBase(IopDecodedOps cache, int[] indices, X64RegPlan p)
            {
                // Chain mode owns RBP as the permanent TLB-map base; standalone blocks load it.
                p.UseTlbMapBase = false;
                for (int i = 0; i < indices.Length; i++)
                    if ((uint)indices[i] < (uint)cache.Count && IsMemoryOp(cache[indices[i]].Index))
                        p.UseTlbMapBase = true;
            }

            // The last jump of a pair: nothing when its target is what is emitted next.
            private static void EmitLastJump(X64Emitter x, X64RegPlan p, List<BranchPatch> patches, int target)
            {
                X86BlockEmitter.EmitPendingCount(x, p);
                if (target != p.NextIndex)
                    patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = target });
            }

            private static int EmitJump(X64Emitter x, X64RegPlan p)
            {
                X86BlockEmitter.EmitPendingCount(x, p);
                return x.JmpRel32Placeholder();
            }

            private static bool IsLikelyBranch(ref ICacheEntry op) => false;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool IsLinkBranch(ref ICacheEntry op)
            {
                return op.Index == global::PX86.R3000A.OpIndexes.ASM_BGEZAL ||
                       op.Index == global::PX86.R3000A.OpIndexes.ASM_BLTZAL;
            }
        }
    }
}
