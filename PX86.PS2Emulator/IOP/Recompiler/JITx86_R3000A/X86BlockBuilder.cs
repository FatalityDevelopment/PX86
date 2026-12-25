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
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void FlushNopCount(X64Emitter x, X64RegPlan p, ref int pendingNops)
            {
                if (pendingNops == 0)
                    return;
                if (p.CompileMode == X86CompileMode.Chain)
                {
                    x.Add32Imm(p.Count, pendingNops);
                }
                else if (pendingNops <= sbyte.MaxValue)
                {
                    x.AddMem32Imm8(p.CPrBase, X64RegPlan.CprOffset(9), (sbyte)pendingNops);
                }
                else
                {
                    x.AddMem32Imm32(p.CPrBase, X64RegPlan.CprOffset(9), pendingNops);
                }
                pendingNops = 0;
            }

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
                p.AllowHotAluReuse = true;
                p.OmitIsolatedModeGuard = false;
                p.DeferDirectLoadCount = false;
                ConfigureMemoryReuse(cache, indices, p);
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

                int pendingNops = 0;
                for (int pos = 0; pos < indices.Length; pos++)
                {
                    int index = indices[pos];
                    if ((uint)index >= (uint)cache.Count)
                    {
                        result.TerminalBounceIndex = index;
                        return result;
                    }

                    bool isNop = cache[index].Index == global::PX86.R3000A.OpIndexes.ASM_SLL && cache[index].u32 == 0;
                    // A target must not execute the COUNT credit for NOPs preceding it.
                    if (!isNop || jumpTargets.Contains(index) || shape.IsInlineReturnDelay(index))
                        FlushNopCount(x, p, ref pendingNops);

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

                    // Only the five non-trapping RRR ALU emitters explicitly keep
                    // their write-through result in T0. All other emitters may
                    // overwrite T0, even when their architectural destination is
                    // unrelated to the cached guest register.
                    if (!isNop && op.Index != global::PX86.R3000A.OpIndexes.ASM_ADDU &&
                        op.Index != global::PX86.R3000A.OpIndexes.ASM_SUBU &&
                        op.Index != global::PX86.R3000A.OpIndexes.ASM_AND &&
                        op.Index != global::PX86.R3000A.OpIndexes.ASM_OR &&
                        op.Index != global::PX86.R3000A.OpIndexes.ASM_XOR)
                        p.HotAluGpr = 0;

                    // For two or more consecutive compile-time-addressed ordinary
                    // RAM loads, neither CP0 Status nor COUNT is observable between
                    // accesses: no MTC0/RFE, MMIO, fault, branch target or callback.
                    // Test IsC once and retire N cycles once at the shared exit.
                    int directLoadRun = CountDirectRamLoadRun(iop, cache, indices,
                                                              pos, jumpTargets, shape, p);
                    if (directLoadRun >= 2)
                    {
                        x.TestMem32Imm(p.CPrBase, X64RegPlan.CprOffset(12), 1 << 16);
                        int isolatedRun = x.JnzRel32Placeholder();
                        p.OmitIsolatedModeGuard = true;
                        p.DeferDirectLoadCount = true;
                        p.HotAluGpr = 0;
                        for (int k = 0; k < directLoadRun; k++)
                        {
                            ref ICacheEntry runOp = ref cache[indices[pos + k]];
                            runOp.iIndex = indices[pos + k];
                            if (!set.TryEmit(x, p, ref runOp))
                            {
                                p.OmitIsolatedModeGuard = false;
                                p.DeferDirectLoadCount = false;
                                result.TerminalBounceIndex = runOp.iIndex;
                                return result;
                            }
                            TrackConstants(p, ref runOp);
                            result.NativeOpCount++;
                        }
                        p.OmitIsolatedModeGuard = false;
                        p.DeferDirectLoadCount = false;
                        // There are no runtime error exits or callbacks in this
                        // region. Both isolated and ordinary paths retire exactly
                        // the same N instructions at their common continuation.
                        x.PatchRel32(isolatedRun, x.Position);
                        if (p.CompileMode == X86CompileMode.Chain)
                            x.Add32Imm(p.Count, directLoadRun);
                        else if (directLoadRun <= sbyte.MaxValue)
                            x.AddMem32Imm8(p.CPrBase, X64RegPlan.CprOffset(9), (sbyte)directLoadRun);
                        else
                            x.AddMem32Imm32(p.CPrBase, X64RegPlan.CprOffset(9), directLoadRun);

                        // Keep the ordinary builder's end-of-span exit. Skipping
                        // this would fall through into the late memory footers when
                        // a grouped load ends at a block boundary.
                        int lastRunPos = pos + directLoadRun - 1;
                        int lastRunIndex = indices[lastRunPos];
                        int afterRunIndex = lastRunPos + 1 < indices.Length
                            ? indices[lastRunPos + 1] : -1;
                        bool elidedReturnGap =
                            lastRunPos + 1 < indices.Length &&
                            afterRunIndex == lastRunIndex + 2 &&
                            shape.IsInlineReturnJump(lastRunIndex + 1) &&
                            shape.IsInlineReturnDelay(afterRunIndex);
                        if (afterRunIndex < 0 ||
                            (afterRunIndex != lastRunIndex + 1 && !elidedReturnGap))
                        {
                            X86BlockEmitter.EmitNormalBlockExitBlock(x, p, lastRunIndex, 0);
                            p.ClearAllConstGpr();
                            p.HotAluGpr = 0;
                        }
                        pos = lastRunPos;
                        continue;
                    }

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
                        pendingNops++;
                    else if (!set.TryEmit(x, p, ref op))
                    {
                        result.TerminalBounceIndex = index;
                        return result;
                    }
                    else
                    {
                        InvalidateResolvedMemoryBaseAfterWrite(x, p, ref op);
                        TrackConstants(p, ref op);
                    }

                    result.NativeOpCount++;

                    bool terminalInstruction =
                        op.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL ||
                        op.Index == global::PX86.R3000A.OpIndexes.ASM_BREAK ||
                        IsUnconditionalTrap(op.Index);

                    if (terminalInstruction)
                    {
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
                        FlushNopCount(x, p, ref pendingNops);
                        X86BlockEmitter.EmitVerticalBlockExitBlock(x, p, index, 0);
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
                        FlushNopCount(x, p, ref pendingNops);
                        X86BlockEmitter.EmitNormalBlockExitBlock(x, p, index, 0);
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
                    EmitLinkWrite(x, p, 31, op.iIndex); InvalidateResolvedMemoryLinkRegister(x, p, 31);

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
                bool targetRetained = retained.Contains(target) && !consumedDelays.Contains(target);
                bool fallthroughRetained = retained.Contains(fallthrough) && !consumedDelays.Contains(fallthrough);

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
                if (link)
                {
                    EmitLinkWrite(x, p, 31, op.iIndex);
                    InvalidateResolvedMemoryLinkRegister(x, p, 31);
                }
                int takenRel = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);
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
                                X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                            else
                                patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = target });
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
                            patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = fallthrough });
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
                        if (!EmitDelay(x, p, set, ref delay, out delayTerminated))
                            return false;
                        if (!delayTerminated)
                        {
                            if (terminalTaken)
                                X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                            else
                                patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = target });
                        }
                        return true;
                    }
                }

                if (terminalFallthrough)
                    X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0);
                else
                    patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = fallthrough });

                x.PatchRel32(takenRel, x.Position);
                if (!EmitDelay(x, p, set, ref delay, out bool takenDelayTerminated))
                    return false;
                if (!takenDelayTerminated)
                {
                    if (terminalTaken)
                        X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                    else
                        patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = target });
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
                    EmitLinkWrite(x, p, op.Rd, op.iIndex); InvalidateResolvedMemoryLinkRegister(x, p, op.Rd);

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
                X86BlockEmitter.EmitRetireCount(x, p);
                p.ClearAllConstGpr();
                p.EmittingDelaySlot = true;
                bool emitted = set.TryEmit(x, p, ref delay);
                p.EmittingDelaySlot = false;
                if (!emitted)
                {
                    terminated = false;
                    return false;
                }
                InvalidateResolvedMemoryBaseAfterWrite(x, p, ref delay);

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
                    retained.Contains(target) &&
                    !consumedDelays.Contains(target) &&
                    target != startIndex &&
                    (target > sourceIndex || allowBackwardNative);
                if (nativeTarget)
                {
                    patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = target });
                    return;
                }

                if (terminalBranch)
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                else
                    X86BlockEmitter.EmitNormalBlockExitBlock(x, p, sourceIndex + 1, 0);
            }

            // Guard sharing is deliberately restricted to statically mapped RAM
            // *loads*. Any potential MMIO, write invalidation, misalignment, changing
            // base, branch entry or mapping fault uses the existing per-access check.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int CountDirectRamLoadRun(IOP iop, IopDecodedOps cache,
                int[] indices, int pos, ArrayIndexSet jumpTargets, X86BlockShape shape, X64RegPlan p)
            {
                int firstIndex = indices[pos];
                ref ICacheEntry first = ref cache[firstIndex];
                int baseReg = first.Rs & 31;
                if (!p.TryGetConstGpr(baseReg, out uint baseValue))
                    return 0;
                int count = 0;
                for (int k = pos; k < indices.Length && count < 32; k++)
                {
                    int index = indices[k];
                    if (index != firstIndex + count || (count != 0 && jumpTargets.Contains(index)))
                        break;
                    if ((uint)index >= (uint)cache.Count)
                        break;
                    // These positions carry extra block-builder semantics even
                    // when the guest instruction itself is an ordinary load.
                    if (shape.IsInlineReturnDelay(index) ||
                        (shape.IsVerticalBranchBlock &&
                         index >= shape.VerticalTargetIndex &&
                         index < shape.VerticalBranchIndex &&
                         index + 1 == shape.VerticalBranchIndex))
                        break;
                    ref ICacheEntry op = ref cache[index];
                    if (op.Rs != baseReg || op.Rt == baseReg)
                        break;
                    if (op.Index != global::PX86.R3000A.OpIndexes.ASM_LB && op.Index != global::PX86.R3000A.OpIndexes.ASM_LBU &&
                        op.Index != global::PX86.R3000A.OpIndexes.ASM_LH && op.Index != global::PX86.R3000A.OpIndexes.ASM_LHU &&
                        op.Index != global::PX86.R3000A.OpIndexes.ASM_LW)
                        break;
                    uint ea = unchecked(baseValue + (uint)(int)op.Imm);
                    if ((op.Index == global::PX86.R3000A.OpIndexes.ASM_LW && (ea & 3) != 0) ||
                        ((op.Index == global::PX86.R3000A.OpIndexes.ASM_LH || op.Index == global::PX86.R3000A.OpIndexes.ASM_LHU) && (ea & 1) != 0))
                        break;
                    ref PX86.PS2Emulator.Memory.TLB.MapEntry entry = ref iop.tlb.table[ea >> 12];
                    if (entry.mem32 == null || entry.ramType > PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED)
                        break;
                    count++;
                }
                return count;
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
            private static void ConfigureMemoryReuse(IopDecodedOps cache, int[] indices, X64RegPlan p)
            {
                Array.Clear(p.MemoryBaseUses, 0, p.MemoryBaseUses.Length);
                p.MemoryResolveCacheMask = 0;
                p.MemoryBaseCompileSeenMask = 0;
                int dynamicMemoryOps = 0;
                for (int i = 0; i < indices.Length; i++)
                {
                    int index = indices[i];
                    if ((uint)index >= (uint)cache.Count) continue;
                    ref ICacheEntry op = ref cache[index];
                    if (!IsMemoryOp(op.Index)) continue;
                    if (op.Rs != 0) p.MemoryBaseUses[op.Rs & 31]++;
                    dynamicMemoryOps++;
                }
                // No base reuse: a reused MapEntry's range check spans its whole region, so an
                // access could reach a debugger-watched page (Debugger.MemoryWatches) unseen;
                // every access resolves its own page.

                // Chain mode already owns RBP as the permanent TLB-map base, so every
                // dynamic memory op should use it. Standalone blocks still require enough
                // traffic to amortize their push/load/pop setup cost.
                p.UseTlbMapBase = p.CompileMode == X86CompileMode.Chain
                    ? dynamicMemoryOps != 0
                    : dynamicMemoryOps >= 4;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int WrittenGpr(ref ICacheEntry op)
            {
                switch (op.Index)
                {
                    case global::PX86.R3000A.OpIndexes.ASM_ADDI: case global::PX86.R3000A.OpIndexes.ASM_ADDIU:
                    case global::PX86.R3000A.OpIndexes.ASM_SLTI: case global::PX86.R3000A.OpIndexes.ASM_SLTIU:
                    case global::PX86.R3000A.OpIndexes.ASM_ANDI: case global::PX86.R3000A.OpIndexes.ASM_ORI: case global::PX86.R3000A.OpIndexes.ASM_XORI:
                    case global::PX86.R3000A.OpIndexes.ASM_LUI:
                    case global::PX86.R3000A.OpIndexes.ASM_LB: case global::PX86.R3000A.OpIndexes.ASM_LBU: case global::PX86.R3000A.OpIndexes.ASM_LH:
                    case global::PX86.R3000A.OpIndexes.ASM_LHU: case global::PX86.R3000A.OpIndexes.ASM_LW: case global::PX86.R3000A.OpIndexes.ASM_LWL:
                    case global::PX86.R3000A.OpIndexes.ASM_LWR: case global::PX86.R3000A.OpIndexes.ASM_MFC0:
                        return op.Rt & 31;

                    case global::PX86.R3000A.OpIndexes.ASM_ADD: case global::PX86.R3000A.OpIndexes.ASM_ADDU:
                    case global::PX86.R3000A.OpIndexes.ASM_SUB: case global::PX86.R3000A.OpIndexes.ASM_SUBU:
                    case global::PX86.R3000A.OpIndexes.ASM_AND: case global::PX86.R3000A.OpIndexes.ASM_OR: case global::PX86.R3000A.OpIndexes.ASM_XOR:
                    case global::PX86.R3000A.OpIndexes.ASM_NOR: case global::PX86.R3000A.OpIndexes.ASM_SLT: case global::PX86.R3000A.OpIndexes.ASM_SLTU:
                    case global::PX86.R3000A.OpIndexes.ASM_SLL: case global::PX86.R3000A.OpIndexes.ASM_SRL: case global::PX86.R3000A.OpIndexes.ASM_SRA:
                    case global::PX86.R3000A.OpIndexes.ASM_SLLV: case global::PX86.R3000A.OpIndexes.ASM_SRLV: case global::PX86.R3000A.OpIndexes.ASM_SRAV:
                    case global::PX86.R3000A.OpIndexes.ASM_MFHI: case global::PX86.R3000A.OpIndexes.ASM_MFLO:
                        return op.Rd & 31;
                }
                return 0;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void InvalidateResolvedMemoryBaseAfterWrite(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
            {
                // Resolved slots cache a validated mapping RANGE rather than a guest
                // register value. A GPR write does not invalidate that mapping: the next
                // access recomputes EA and accepts the slot only when EA-vBase < size.
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void InvalidateResolvedMemoryLinkRegister(X64Emitter x, X64RegPlan p, int reg)
            {
                // Same rule as ordinary GPR writes; range validation makes explicit
                // slot clearing unnecessary even for JAL/JALR link-register updates.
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
