using System;
using System.Collections.Generic;
using PX86;

namespace PX86.N64Emulator
{
    using OpIndexes = global::PX86.VR4300.OpIndexes;
    using ICacheEntry = global::PX86.VR4300.ICacheEntry;

    public static unsafe partial class JITx86_VR4300
    {
        internal sealed class X86BuildResult
        {
            // Temporary, thread-owned buffers: the caller must allocate/copy native
            // code before starting another compilation on the same thread.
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
            // A run of NOPs retires at once; its one check still lands an interrupt due
            // inside the run on its exact NOP (X86BlockEmitter.EmitNopRun).
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void FlushNopCount(X64Emitter x, X64RegPlan p, ref int pendingNops, int firstNop)
            {
                if (pendingNops == 0)
                    return;
                X86BlockEmitter.EmitNopRun(x, p, firstNop, pendingNops);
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
                ICacheView cache,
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
                if (cache == null || shape == null ||
                    shape.OrderedIndices == null || shape.OrderedIndices.Length == 0)
                    return result;

                int[] indices = shape.OrderedIndices;
                X64RegPlan p = plan ?? X64RegPlan.Default();
                X86InstructionSet set = instructionSet ?? X86InstructionDispatch.ActiveInstructionSet;
                X64Emitter x = _emitter ??= new X64Emitter();
                x.Reset();
                x.DeferredMemoryPlan = p;

                int startIndex = indices[0];
                p.ICacheBasePtr = (long)cache.Ptr;
                p.ICacheCount = cache.Length;
                p.BaseIndex = cache.BaseIndex;
                p.ClearAllConstGpr();
                p.HotAluGpr = 0;
                p.AllowHotAluReuse = true;
                p.DeferDirectLoadCount = false;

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
                    if ((uint)idx >= (uint)cache.Length)
                        continue;

                    if (shape.IsInlineBranch(idx) || shape.IsElidedAlwaysTakenBranch(idx))
                    {
                        jumpTargets.Add(idx + 2);
                        jumpTargets.Add(IsConditionalBranch(ref cache[idx])
                            ? GetBranchTargetIndexForBlock(ref cache[idx], idx)
                            : GetJumpTargetIndexForBlock(cache, ref cache[idx], idx));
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
                    else if (shape.IsInlineReturnJump(idx) && n + 1 < indices.Length && indices[n + 1] == idx + 1)
                        consumedDelays.Add(idx + 1);
                }

                int pendingNops = 0;
                int firstNop = 0;
                for (int pos = 0; pos < indices.Length; pos++)
                {
                    int index = indices[pos];
                    if ((uint)index >= (uint)cache.Length)
                    {
                        result.TerminalBounceIndex = index;
                        return result;
                    }

                    bool isNop = cache[index].Width == 4 && cache[index].Raw32 == 0;
                    // A target must not execute the COUNT credit for NOPs preceding it.
                    if (!isNop || jumpTargets.Contains(index) || shape.IsInlineReturnDelay(index))
                        FlushNopCount(x, p, ref pendingNops, firstNop);

                    if (!consumedDelays.Contains(index))
                        labels[index] = x.Position;

                    ref ICacheEntry op = ref cache[index];
                    p.CurrentIndex = index;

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

                    if (!isNop && op.Index != OpIndexes.ASM_ADDU &&
                        op.Index != OpIndexes.ASM_SUBU &&
                        op.Index != OpIndexes.ASM_DADDU &&
                        op.Index != OpIndexes.ASM_DSUBU &&
                        op.Index != OpIndexes.ASM_AND &&
                        op.Index != OpIndexes.ASM_OR &&
                        op.Index != OpIndexes.ASM_XOR &&
                        op.Index != OpIndexes.ASM_ADDIU &&
                        op.Index != OpIndexes.ASM_DADDIU &&
                        op.Index != OpIndexes.ASM_ANDI &&
                        op.Index != OpIndexes.ASM_ORI &&
                        op.Index != OpIndexes.ASM_XORI)
                        p.HotAluGpr = 0;

                    // The pair emits its delay slot itself. A slot that is also retained on its
                    // own (a jump target, emitted earlier in the order) keeps that copy and
                    // its label; the pair has one of its own.
                    if (shape.IsInlineBranch(index) || shape.IsElidedAlwaysTakenBranch(index))
                    {
                        if (!EmitControlPair(x, p, set, cache, shape, retained, consumedDelays,
                                             patches, startIndex, pos, index, ref op))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount += 2;
                        if (pos + 1 < indices.Length && indices[pos + 1] == index + 1)
                            pos++;
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                        continue;
                    }

                    if (IsRegisterJump(ref op) && shape.IsRegisterJumpDelayExit(index + 1))
                    {
                        if (!EmitRegisterJumpPair(x, p, set, cache, pos, index, ref op))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount += 2;
                        if (pos + 1 < indices.Length && indices[pos + 1] == index + 1)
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
                    {
                        p.HotAluGpr = 0;
                        if (pendingNops == 0)
                            firstNop = index;
                        pendingNops++;
                    }
                    else if (!set.TryEmit(x, p, ref op))
                    {
                        result.TerminalBounceIndex = index;
                        return result;
                    }
                    else
                    {
                        TrackConstants(p, ref op);
                    }

                    result.NativeOpCount++;

                    bool terminalInstruction =
                        op.Width != 4 ||
                        op.Index == OpIndexes.ASM_SYSCALL ||
                        op.Index == OpIndexes.ASM_BREAK ||
                        op.Index == OpIndexes.ASM_ERET;

                    if (terminalInstruction)
                    {
                        p.ClearAllConstGpr();
                        p.HotAluGpr = 0;
                        continue;
                    }

                    // A TLB change may remap the code that follows: leave through the
                    // dispatcher, which fetches the next instruction under the new map.
                    if (!isNop && IsBlockEndingInstruction(ref op))
                    {
                        FlushNopCount(x, p, ref pendingNops, firstNop);
                        X86BlockEmitter.EmitRemapExitBlock(x, p, index + 1);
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
                        FlushNopCount(x, p, ref pendingNops, firstNop);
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
                        FlushNopCount(x, p, ref pendingNops, firstNop);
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

                EmitSpecialMemoryFooter(x);
                X86BlockEmitter.EmitNativeInvalidationFooter(x, p);
                result.Code = x.Code.Buffer;
                result.CodeLength = x.Code.Count;
                result.WindowsUnwindInfo = x.GetWindowsUnwindBuffer(out int unwindLength);
                result.WindowsUnwindInfoLength = unwindLength;
                result.EmittedX86InstructionCount = 0;
                result.NativeComplete = result.CodeLength != 0 && result.NativeOpCount != 0;
                return result;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitControlPair(
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                ICacheView cache,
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

                // The branch is an instruction: an interrupt due here is taken before it.
                p.CurrentIndex = branchIndex;
                X86BlockEmitter.EmitInstructionCheck(x, p, branchIndex);

                if (IsConditionalBranch(ref op))
                    return EmitConditionalPair(x, p, set, cache, shape, retained, consumedDelays,
                                               patches, startIndex, pos, branchIndex, delayIndex, ref op, ref delay);

                if (op.Index != OpIndexes.ASM_J && op.Index != OpIndexes.ASM_JAL)
                    return false;

                int target = GetJumpTargetIndexForBlock(cache, ref op, branchIndex);
                if (op.Index == OpIndexes.ASM_JAL)
                    EmitLinkWrite(x, p, 31, branchIndex);

                // A jump to itself with no interrupt possible is the critical halt.
                if (target == branchIndex)
                    EmitSelfBranchHaltCheck(x, p, branchIndex);

                p.CurrentIndex = delayIndex;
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

                if (IsBlockEndingInstruction(ref delay))
                    X86BlockEmitter.EmitRemapExitBlock(x, p, target);
                else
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
                ICacheView cache,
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
                int target = GetBranchTargetIndexForBlock(ref op, branchIndex);
                int fallthrough = branchIndex + 2;

                // Exact EE Up-Branch Two-Stage authority.
                // A retained index only has a native label when it is not a delay slot
                // consumed by paired control emission.
                bool targetRetained = retained.Contains(target) && !consumedDelays.Contains(target);
                bool fallthroughRetained = retained.Contains(fallthrough) && !consumedDelays.Contains(fallthrough);

                // Only a block whose HEAD is the scanner-classified up-branch may jump
                // natively into its retained vertical body. Every other up/self taken
                // edge is terminal.
                bool verticalHeadTakenEdge =
                    shape != null &&
                    shape.IsVerticalBranchBlock &&
                    branchIndex == shape.VerticalBranchIndex &&
                    target == shape.VerticalTargetIndex &&
                    targetRetained &&
                    target != startIndex;

                bool terminalTaken = !verticalHeadTakenEdge && (!targetRetained || target <= branchIndex);

                // Never patch a fallthrough edge back to the native block head. That would
                // bypass the dispatcher's cycle accounting.
                bool terminalFallthrough = !fallthroughRetained || fallthrough == startIndex;

                // A TLB change in the slot: both edges leave through the generic link, so
                // the next fetch is translated under the new mapping.
                bool remap = IsBlockEndingInstruction(ref delay);
                if (remap)
                {
                    terminalTaken = true;
                    terminalFallthrough = true;
                }

                bool likely = IsLikelyBranch(ref op);
                bool link = IsLinkBranch(ref op);
                if (link)
                    EmitLinkWrite(x, p, 31, branchIndex);
                int takenRel = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);
                if (!constKnown && takenRel < 0)
                    return false;

                p.CurrentIndex = delayIndex;
                if (constKnown)
                {
                    if (constTaken)
                    {
                        if (target == branchIndex)
                            EmitSelfBranchHaltCheck(x, p, branchIndex);

                        if (!EmitDelay(x, p, set, ref delay, out bool delayTerminated))
                            return false;
                        if (!delayTerminated)
                        {
                            if (terminalTaken)
                                { if (remap) X86BlockEmitter.EmitRemapExitBlock(x, p, target); else X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target); }
                            else
                                EmitNativeEdge(x, p, patches, branchIndex, target);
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
                        else
                        {
                            // A likely branch not taken skips its slot: it retires alone.
                            X86BlockEmitter.EmitRetireCount(x, p);
                        }

                        if (terminalFallthrough)
                            { if (remap) X86BlockEmitter.EmitRemapExitBlock(x, p, delayIndex + 1); else X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0); }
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
                        if (target == branchIndex)
                            EmitSelfBranchHaltCheck(x, p, branchIndex);
                        if (!EmitDelay(x, p, set, ref delay, out delayTerminated))
                            return false;
                        if (!delayTerminated)
                        {
                            if (terminalTaken)
                                { if (remap) X86BlockEmitter.EmitRemapExitBlock(x, p, target); else X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target); }
                            else
                                EmitNativeEdge(x, p, patches, branchIndex, target);
                        }
                        return true;
                    }
                }
                else
                {
                    X86BlockEmitter.EmitRetireCount(x, p);
                }

                if (terminalFallthrough)
                    { if (remap) X86BlockEmitter.EmitRemapExitBlock(x, p, delayIndex + 1); else X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0); }
                else
                    patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = fallthrough });

                x.PatchRel32(takenRel, x.Position);
                if (target == branchIndex)
                    EmitSelfBranchHaltCheck(x, p, branchIndex);
                if (!EmitDelay(x, p, set, ref delay, out bool takenDelayTerminated))
                    return false;
                if (!takenDelayTerminated)
                {
                    if (terminalTaken)
                        { if (remap) X86BlockEmitter.EmitRemapExitBlock(x, p, target); else X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target); }
                    else
                        EmitNativeEdge(x, p, patches, branchIndex, target);
                }
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitInlineReturnDelay(
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                ICacheView cache,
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
                if ((uint)jumpIndex >= (uint)cache.Length)
                    return false;

                // The elided JR is still an instruction boundary.
                p.CurrentIndex = jumpIndex;
                X86BlockEmitter.EmitInstructionCheck(x, p, jumpIndex);

                long expected = unchecked((long)((p.BaseIndex + (ulong)(long)forcedNext) << 2));
                x.MovReg64Imm64(p.T1, expected);
                x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(31));
                x.Cmp64RegReg(p.T0, p.T1);
                int raMatches = x.JeRel32Placeholder();

                // Redirected RA: capture the real runtime JR target, execute the delay,
                // then perform the standard register-jump handoff.
                x.Mov64(X64Reg.RCX, p.GPrBase, X64RegPlan.GprOffset(31));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, jumpIndex);
                ref ICacheEntry redirectedDelay = ref cache[delayIndex];
                p.CurrentIndex = delayIndex;
                if (!EmitDelay(x, p, set, ref redirectedDelay, out bool redirectedTerminated))
                    return false;
                if (!redirectedTerminated)
                    X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);

                // Expected RA: execute the same architectural delay slot and resume at
                // the scanner-owned continuation label.
                x.PatchRel32(raMatches, x.Position);
                ref ICacheEntry inlineDelay = ref cache[delayIndex];
                if (!EmitDelay(x, p, set, ref inlineDelay, out bool inlineTerminated))
                    return false;
                if (!inlineTerminated && IsBlockEndingInstruction(ref inlineDelay))
                    X86BlockEmitter.EmitRemapExitBlock(x, p, forcedNext);
                else if (!inlineTerminated)
                    EmitEdge(x, p, retained, consumedDelays, patches, startIndex,
                             forcedNext, jumpIndex, terminalBranch: true, allowBackwardNative: true);
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool EmitRegisterJumpPair(
                X64Emitter x,
                X64RegPlan p,
                X86InstructionSet set,
                ICacheView cache,
                int pos,
                int jumpIndex,
                ref ICacheEntry op)
            {
                int delayIndex = jumpIndex + 1;
                ref ICacheEntry delay = ref cache[delayIndex];

                p.CurrentIndex = jumpIndex;
                X86BlockEmitter.EmitInstructionCheck(x, p, jumpIndex);

                // Capture the runtime target before JALR writes its link register.
                x.Mov64(X64Reg.RCX, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, jumpIndex);

                if (op.Index == OpIndexes.ASM_JALR && op.Rd != 0)
                    EmitLinkWrite(x, p, op.Rd, jumpIndex);

                p.CurrentIndex = delayIndex;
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
                // The branch/jump has succeeded before entering its slot: it retires
                // here, and a fault in the slot retires only that.
                X86BlockEmitter.EmitRetireCount(x, p);
                p.ClearAllConstGpr();
                p.HotAluGpr = 0;
                p.EmittingDelaySlot = true;
                bool emitted = set.TryEmit(x, p, ref delay);
                p.EmittingDelaySlot = false;
                if (!emitted)
                {
                    terminated = false;
                    return false;
                }

                terminated =
                    delay.Width != 4 ||
                    delay.Index == OpIndexes.ASM_SYSCALL ||
                    delay.Index == OpIndexes.ASM_BREAK ||
                    delay.Index == OpIndexes.ASM_ERET ||
                    IsControlFlow(delay.Index);
                return true;
            }

            // Inline backward edges can otherwise loop inside a compiled block without
            // visiting the native chain link, which is responsible for stopping each
            // CPU/RSP slice before the main emulator advances its hardware clocks.
            // Forward edges retain the original direct native jump.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitNativeEdge(X64Emitter x, X64RegPlan p, List<BranchPatch> patches, int sourceIndex, int target)
            {
                if (target <= sourceIndex)
                {
                    x.MovReg64Reg64(X64Reg.RDX, p.Count);
                    x.Sub64(X64Reg.RDX, X64Reg.RSP, ChainCountStartRsp);
                    x.Cmp64(X64Reg.RDX, X64Reg.RSP, ChainCycleLimitRsp);
                    int withinBudget = x.JlRel32Placeholder();
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                    x.PatchRel32(withinBudget, x.Position);
                }

                patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = target });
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
                    EmitNativeEdge(x, p, patches, sourceIndex, target);
                    return;
                }

                if (terminalBranch)
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                else
                    X86BlockEmitter.EmitNormalBlockExitBlock(x, p, sourceIndex + 1, 0);
            }
        }
    }
}
