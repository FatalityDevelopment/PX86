using System;
using System.Collections.Generic;
using PX86;

namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;
    using X86BlockShape = global::PX86.N64Emulator.JITx86_VR4300.X86BlockShape;
    using IndexSet = global::PX86.N64Emulator.JITx86_VR4300.IndexSet;
    using IndexMap = global::PX86.N64Emulator.JITx86_VR4300.IndexMap;
    using JITx86ExecutableMemory = global::PX86.N64Emulator.JITx86_VR4300.JITx86ExecutableMemory;
    using OwnerStore = global::PX86.N64Emulator.JITx86_VR4300.OwnerStore;
    using OpIndexes = global::PX86.RSP.OpIndexes;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    public static unsafe partial class JITx86_RSP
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
            // A run of NOPs retires at once (the RSP has no interrupts).
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void FlushNopCount(X64Emitter x, X64RegPlan p, ref int pendingNops, int firstNop)
            {
                if (pendingNops == 0)
                    return;
                if (pendingNops == 1 && !(p.StageTracking && p.StageS0Known))
                {
                    x.Mov32(X64Reg.R8, X64Reg.R14, StateScalarStage0);
                    x.MovMem32(X64Reg.R14, StateScalarStage1, X64Reg.R8);
                }
                else
                    x.MovMem32Imm32(X64Reg.R14, StateScalarStage1, pendingNops == 1 ? unchecked((int)p.StageS0) : 0);
                x.MovMem32Imm32(X64Reg.R14, StateScalarStage0, 0);
                x.Add64Imm(p.Count, pendingNops);
                if (pendingNops == 1)
                {
                    p.StageS1Known = p.StageTracking && p.StageS0Known;
                    p.StageS1 = p.StageS0;
                }
                else
                {
                    p.StageS1Known = p.StageTracking;
                    p.StageS1 = 0;
                }
                p.StageS0Known = p.StageTracking;
                p.StageS0 = 0;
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

            private static void ConfigureReadOnlyVectorCache(X64Emitter x, ICacheView cache, int[] indices)
            {
                byte[] host = readOnlyVectorCache ??= new byte[32];
                Array.Clear(host, 0, host.Length);
                int[] reads = new int[32];
                uint modified = 0;

                // First pass: conservatively collect every architectural vector
                // destination. A transpose load can write eight registers, so a
                // block containing LTV never caches any vector source.
                foreach (int index in indices)
                {
                    if ((uint)index >= (uint)cache.Length)
                        continue;
                    ref ICacheEntry op = ref cache[index];
                    if (op.Index >= OpIndexes.ASM_VABS && op.Index <= OpIndexes.ASM_VXOR)
                    {
                        modified |= 1u << op.Vd;
                        reads[op.Vs & 31]++;
                        reads[op.Vt & 31]++;
                    }
                    else if (op.Index == OpIndexes.ASM_MTC2)
                        modified |= 1u << op.Rd;
                    else if (op.Index == OpIndexes.ASM_LTV)
                        modified = uint.MaxValue;
                    else if (IsVectorLoad(op.Index))
                        modified |= 1u << op.Rt;
                    else if (IsVectorStore(op.Index))
                        reads[op.Rt & 31]++;
                }

                // Four host XMM registers, with a full Win64 ABI save/restore in
                // the native chain. No instruction emitter uses XMM6-XMM9 as temps.
                for (byte hostReg = 6; hostReg < 10; hostReg++)
                {
                    int best = -1;
                    int score = 2; // One preload is worthwhile from three reads.
                    for (int reg = 0; reg < 32; reg++)
                    {
                        if (reads[reg] <= score || (modified & (1u << reg)) != 0)
                            continue;
                        score = reads[reg];
                        best = reg;
                    }
                    if (best < 0)
                        break;
                    host[best] = hostReg;
                    reads[best] = 0;
                    x.MovdquLoad(hostReg, X64Reg.R14, VectorLane(best, 0));
                }
            }

            private static bool IsVectorLoad(int op) => op is
                OpIndexes.ASM_LBV or OpIndexes.ASM_LDV or OpIndexes.ASM_LFV or
                OpIndexes.ASM_LHV or OpIndexes.ASM_LLV or OpIndexes.ASM_LPV or
                OpIndexes.ASM_LQV or OpIndexes.ASM_LRV or OpIndexes.ASM_LSV or
                OpIndexes.ASM_LUV or OpIndexes.ASM_LWV;

            private static bool IsVectorStore(int op) => op is
                OpIndexes.ASM_SBV or OpIndexes.ASM_SDV or OpIndexes.ASM_SFV or
                OpIndexes.ASM_SHV or OpIndexes.ASM_SLV or OpIndexes.ASM_SPV or
                OpIndexes.ASM_SQV or OpIndexes.ASM_SRV or OpIndexes.ASM_SSV or
                OpIndexes.ASM_STV or OpIndexes.ASM_SUV or OpIndexes.ASM_SWV;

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
                X86InstructionSet set = instructionSet ?? RspInstructions;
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
                // Pipeline masks are folded only along straight-line emission; every
                // merge point (where constants are cleared) forgets them.
                p.StageTracking = true;
                p.ForgetStage();

                // Choose vector sources that NO instruction in this compiled block
                // can write. Every selected source is read from architectural state
                // once, then stays resident in a preserved XMM register for the
                // block. Excluding written registers avoids dirty-state flushes,
                // branch-merge invalidation, and hidden vector-memory aliasing.
                ConfigureReadOnlyVectorCache(x, cache, indices);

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
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
                        p.HotAluGpr = 0;
                    }

                    if (!isNop && op.Index != OpIndexes.ASM_ADDU &&
                        op.Index != OpIndexes.ASM_SUBU &&
                        op.Index != OpIndexes.ASM_AND &&
                        op.Index != OpIndexes.ASM_OR &&
                        op.Index != OpIndexes.ASM_XOR &&
                        op.Index != OpIndexes.ASM_ADDIU &&
                        op.Index != OpIndexes.ASM_ANDI &&
                        op.Index != OpIndexes.ASM_ORI &&
                        op.Index != OpIndexes.ASM_XORI)
                        p.HotAluGpr = 0;

                    if (shape.IsInlineBranch(index) || shape.IsElidedAlwaysTakenBranch(index))
                    {
                        p.StageTracking = false;
                        if (!retained.Contains(index + 1) ||
                            !EmitControlPair(x, p, set, cache, shape, retained, consumedDelays,
                                             patches, startIndex, pos, index, ref op))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount += 2;
                        // A joined path may already have retained this slot earlier
                        // in emission order. It still executes here as a delay slot.
                        if (pos + 1 < indices.Length && indices[pos + 1] == index + 1)
                            pos++;
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
                        p.HotAluGpr = 0;
                        continue;
                    }

                    if (IsRegisterJump(ref op) && shape.IsRegisterJumpDelayExit(index + 1))
                    {
                        p.StageTracking = false;
                        if (!retained.Contains(index + 1) ||
                            !EmitRegisterJumpPair(x, p, set, cache, pos, index, ref op))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount += 2;
                        if (pos + 1 < indices.Length && indices[pos + 1] == index + 1)
                            pos++;
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
                        p.HotAluGpr = 0;
                        continue;
                    }

                    if (shape.IsInlineReturnDelay(index))
                    {
                        p.StageTracking = false;
                        if (!EmitInlineReturnDelay(x, p, set, cache, shape, retained,
                                                   consumedDelays, patches, startIndex, pos, index))
                        {
                            result.TerminalBounceIndex = index;
                            return result;
                        }

                        result.NativeOpCount++;
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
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
                        op.Width != 4;

                    if (terminalInstruction)
                    {
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
                        p.HotAluGpr = 0;
                        continue;
                    }

                    // An SP/DP register write (DMA into IMEM, a halt, an RDP submission):
                    // leave through the dispatcher, which settles it.
                    if (!isNop && IsBlockEndingInstruction(ref op))
                    {
                        FlushNopCount(x, p, ref pendingNops, firstNop);
                        X86BlockEmitter.EmitNormalBlockExitBlock(x, p, index, 0);
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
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
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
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
                        p.ClearAllConstGpr(); p.ForgetStage(); p.StageTracking = true;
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

                p.CurrentIndex = branchIndex;

                if (IsConditionalBranch(ref op))
                    return EmitConditionalPair(x, p, set, cache, shape, retained, consumedDelays,
                                               patches, startIndex, pos, branchIndex, delayIndex, ref op, ref delay);

                if (op.Index != OpIndexes.ASM_J && op.Index != OpIndexes.ASM_JAL)
                    return false;

                int target = GetJumpTargetIndexForBlock(cache, ref op, branchIndex);
                if (op.Index == OpIndexes.ASM_JAL)
                    EmitLinkWrite(x, p, 31, branchIndex);


                p.CurrentIndex = delayIndex;
                if (!EmitDelay(x, p, set, ref delay, out bool terminated, taken: true))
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
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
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

                // An SP/DP write or BREAK in the slot: both edges leave through the links,
                // which stop at a halt or an RDP submission.
                if (IsBlockEndingInstruction(ref delay))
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

                        if (!EmitDelay(x, p, set, ref delay, out bool delayTerminated, taken: true))
                            return false;
                        if (!delayTerminated)
                        {
                            if (terminalTaken)
                                X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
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
                        if (!EmitDelay(x, p, set, ref delay, out delayTerminated, taken: true))
                            return false;
                        if (!delayTerminated)
                        {
                            if (terminalTaken)
                                X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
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
                    X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0);
                else
                    patches.Add(new BranchPatch { Rel32 = x.JmpRel32Placeholder(), TargetIndex = fallthrough });

                x.PatchRel32(takenRel, x.Position);
                if (!EmitDelay(x, p, set, ref delay, out bool takenDelayTerminated, taken: true))
                    return false;
                if (!takenDelayTerminated)
                {
                    if (terminalTaken)
                        X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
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

                p.CurrentIndex = jumpIndex;

                // RA as the jump takes it: the low twelve bits, word aligned.
                x.Mov32(p.T0, p.GPrBase, GprOffset(31));
                x.And32Imm(p.T0, 0xffc);
                x.Cmp32Imm(p.T0, (forcedNext & 1023) << 2);
                int raMatches = x.JeRel32Placeholder();

                // Redirected RA: capture the real runtime JR target, execute the delay,
                // then perform the standard register-jump handoff.
                x.Mov32(X64Reg.RCX, p.GPrBase, GprOffset(31));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, jumpIndex);
                ref ICacheEntry redirectedDelay = ref cache[delayIndex];
                p.CurrentIndex = delayIndex;
                if (!EmitDelay(x, p, set, ref redirectedDelay, out bool redirectedTerminated, taken: true))
                    return false;
                if (!redirectedTerminated)
                    X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);

                // Expected RA: execute the same architectural delay slot and resume at
                // the scanner-owned continuation label.
                x.PatchRel32(raMatches, x.Position);
                ref ICacheEntry inlineDelay = ref cache[delayIndex];
                if (!EmitDelay(x, p, set, ref inlineDelay, out bool inlineTerminated, taken: true))
                    return false;
                if (!inlineTerminated && IsBlockEndingInstruction(ref inlineDelay))
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, forcedNext);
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

                // Capture the runtime target before JALR writes its link register.
                x.Mov32(X64Reg.RCX, p.GPrBase, GprOffset(op.Rs & 31));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, jumpIndex);

                if (op.Index == OpIndexes.ASM_JALR && op.Rd != 0)
                    EmitLinkWrite(x, p, op.Rd, jumpIndex);

                p.CurrentIndex = delayIndex;
                if (!EmitDelay(x, p, set, ref delay, out bool terminated, taken: true))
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
                out bool terminated,
                bool taken = false)
            {
                // The branch/jump has succeeded before entering its slot: it retires
                // here, and a fault in the slot retires only that.
                X86BlockEmitter.EmitRetireCount(x, p, (p.CurrentIndex - 1) & 1023);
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
                    IsControlFlow(delay.Index);
                if (taken && !terminated)
                {
                    x.Mov32(X64Reg.R8, X64Reg.R14, StateScalarStage0);
                    x.MovMem32(X64Reg.R14, StateScalarStage1, X64Reg.R8);
                    x.MovMem32Imm32(X64Reg.R14, StateScalarStage0, 0);
                    x.Add64Imm(p.Count, 1);
                }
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
                    x.Cmp64(p.Count, X64Reg.RSP, ChainCycleLimitRsp);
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
