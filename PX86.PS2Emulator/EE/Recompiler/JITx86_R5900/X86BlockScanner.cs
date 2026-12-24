using PX86;
using System;
using System.Runtime.CompilerServices;

using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        internal static class X86BlockScanner
        {
            private const int MaxInlineJalDepth = 8;
            private const int WaitMaxLoopDistance = 12;

            private sealed class ReusableIntBuffer
            {
                private int[] _items;
                private int _count;

                internal ReusableIntBuffer(int capacity)
                {
                    _items = new int[8192];
                }

                internal int Count => _count;

                internal int this[int index]
                {
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    get => _items[index];
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal void Clear() => _count = 0;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal void Add(int value)
                {
                    if (_count == _items.Length)
                        throw new InvalidOperationException("EE JIT fixed scanner buffer exhausted.");
                    _items[_count++] = value;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                internal void Insert(int index, int value)
                {
                    if (_count == _items.Length)
                        throw new InvalidOperationException("EE JIT fixed scanner buffer exhausted.");
                    if (index < _count)
                        Array.Copy(_items, index, _items, index + 1, _count - index);
                    _items[index] = value;
                    _count++;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                internal void RemoveAt(int index)
                {
                    _count--;
                    if (index < _count)
                        Array.Copy(_items, index + 1, _items, index, _count - index);
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal bool Contains(int value)
                {
                    for (int i = 0; i < _count; i++)
                    {
                        if (_items[i] == value)
                            return true;
                    }
                    return false;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                internal bool RemoveValue(int value)
                {
                    for (int i = _count - 1; i >= 0; i--)
                    {
                        if (_items[i] != value)
                            continue;
                        RemoveAt(i);
                        return true;
                    }
                    return false;
                }

                internal void Sort() => Array.Sort(_items, 0, _count);
            }

            private sealed class ScannerWorkspace
            {
                internal readonly X86BlockShape Shape = new X86BlockShape();
                internal readonly ReusableIntBuffer Trace = new ReusableIntBuffer(64);
                internal readonly ReusableIntBuffer MainPendingTargets = new ReusableIntBuffer(8);
                internal readonly ReusableIntBuffer FallbackPendingTargets = new ReusableIntBuffer(8);
                internal readonly ReusableIntBuffer IncludedSnapshot = new ReusableIntBuffer(64);
                internal readonly ReusableIntBuffer[] InlineTrace = CreateBuffers(MaxInlineJalDepth + 1, 32);
                internal readonly ReusableIntBuffer[] InlinePendingTargets = CreateBuffers(MaxInlineJalDepth + 1, 8);
                internal readonly ReusableIntBuffer InlineCallStack = new ReusableIntBuffer(MaxInlineJalDepth + 1);
                internal readonly InlineRaWorkspace[] Ra = CreateRaWorkspaces();
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static InlineRaWorkspace[] CreateRaWorkspaces()
                {
                    InlineRaWorkspace[] result = new InlineRaWorkspace[MaxInlineJalDepth + 1];
                    for (int i = 0; i < result.Length; i++) result[i] = new InlineRaWorkspace();
                    return result;
                }
                internal IndexSet MainIncluded = new IndexSet(4);
                internal IndexSet MainScanned = new IndexSet(4);
                internal IndexSet MainOwned = new IndexSet(4);
                internal IndexSet MainInlineBranches = new IndexSet(4);
                internal IndexSet MainElided = new IndexSet(4);
                internal IndexSet MainRegisterExits = new IndexSet(4);
                internal IndexSet MainReturnJumps = new IndexSet(4);
                internal IndexSet MainReturnDelays = new IndexSet(4);
                internal IndexMap MainForcedNext = new IndexMap(4);
                internal IndexMap MainTerminalTargets = new IndexMap(4);
                internal readonly IndexSet[] InlineIncluded = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexSet[] InlineScanned = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexSet[] InlineOwned = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexSet[] InlineBranches = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexSet[] InlineElided = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexSet[] InlineRegisterExits = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexSet[] InlineReturnJumps = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexSet[] InlineReturnDelays = new IndexSet[MaxInlineJalDepth + 1];
                internal readonly IndexMap[] InlineForcedNext = new IndexMap[MaxInlineJalDepth + 1];
                internal readonly IndexMap[] InlineTerminalTargets = new IndexMap[MaxInlineJalDepth + 1];

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                internal IndexSet ResetSet(IndexSet[] slots, int depth, int capacity, int min, int max)
                {
                    IndexSet set = slots[depth] ??= new IndexSet(capacity, min, max);
                    set.Reset(capacity, min, max);
                    return set;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                internal IndexMap ResetMap(IndexMap[] slots, int depth, int capacity, int min, int max)
                {
                    IndexMap map = slots[depth] ??= new IndexMap(capacity, min, max);
                    map.Reset(capacity, min, max);
                    return map;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static ReusableIntBuffer[] CreateBuffers(int count, int capacity)
                {
                    ReusableIntBuffer[] buffers = new ReusableIntBuffer[count];
                    for (int i = 0; i < buffers.Length; i++)
                        buffers[i] = new ReusableIntBuffer(capacity);
                    return buffers;
                }
            }

            [ThreadStatic]
            private static ScannerWorkspace _workspace;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ScannerWorkspace AcquireWorkspace()
            {
                return _workspace ??= new ScannerWorkspace();
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static X86BlockShape Build(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int start, int maxInstructions, X86InstructionSet instructionSet, bool traceEnabled)
            {

                int blockLimit = maxInstructions > 0 ? maxInstructions : DefaultLinearScanLimit;
                int setCapacity = blockLimit > 4 ? blockLimit : 4;
                int markMin = start - blockLimit - 2;
                int markMax = start + blockLimit + 2;

                ScannerWorkspace workspace = AcquireWorkspace();
                IndexSet included = workspace.MainIncluded;
                IndexSet scanned = workspace.MainScanned;
                IndexSet owned = workspace.MainOwned;
                IndexSet inlineBranches = workspace.MainInlineBranches;
                IndexSet elidedAlwaysTakenBranches = workspace.MainElided;
                IndexSet registerJumpDelayExits = workspace.MainRegisterExits;
                IndexSet inlineReturnJumps = workspace.MainReturnJumps;
                IndexSet inlineReturnDelays = workspace.MainReturnDelays;
                IndexMap forcedNextByIndex = workspace.MainForcedNext;
                IndexMap terminalControlTargetByDelay = workspace.MainTerminalTargets;

                included.Reset(setCapacity, markMin, markMax);
                scanned.Reset(setCapacity, markMin, markMax);
                owned.Reset(setCapacity, markMin, markMax);
                inlineBranches.Reset(4, markMin, markMax);
                elidedAlwaysTakenBranches.Reset(4, markMin, markMax);
                registerJumpDelayExits.Reset(4, markMin, markMax);
                inlineReturnJumps.Reset(4, markMin, markMax);
                inlineReturnDelays.Reset(4, markMin, markMax);
                forcedNextByIndex.Reset(4, markMin, markMax);
                terminalControlTargetByDelay.Reset(4, markMin, markMax);
                ReusableIntBuffer traceEvents = workspace.Trace;
                traceEvents.Clear();
                pollCalleeIndices.Clear();

                int maxIndex = start - 1;
                bool isVerticalBranchBlock = false;
                int verticalBranchIndex = start;
                int verticalTargetIndex = -1;
                int stopIndex = -1;
                X86StopReason stopReason = X86StopReason.None;

                if ((uint)start < (uint)cache.Count && EnsureDecoded(ee, cache, start))
                {
                    ref R5900.ICacheEntry startOp = ref cache[start];
                    if (!CanRetainDecoded(instructionSet, ref startOp))
                        return EmptyShape(start);

                    if (IsConditionalBranch(ref startOp) && IsJumpInDelaySlot(ee, cache, start + 1, instructionSet))
                    {
                        // A block of its own: the jump in the slot ends the taken side, and the
                        // not-taken side goes on at the jump as an ordinary instruction.
                        MarkScanned(cache, scanned, start);
                        MarkScanned(cache, scanned, start + 1);
                        TraceRecordIndex(traceEvents, start);
                        included.Add(start);
                        owned.Add(start);
                        owned.Add(start + 1);
                        inlineBranches.Add(start);
                        maxIndex = start;
                        SetStop(ref stopIndex, ref stopReason, start, X86StopReason.TerminalBranch);
                    }
                    else if (IsConditionalBranch(ref startOp))
                    {
                        int startTarget = GetBranchTargetIndexForBlock(ref startOp, start);
                        if (startTarget < start && (uint)startTarget < (uint)cache.Count)
                        {
                            int delayIndex = start + 1;
                            int fallthrough = start + 2;

                            bool inlineDelay = CanInlineBranchDelaySlot(ee, cache, delayIndex, instructionSet);

                            MarkScanned(cache, scanned, start);

                            if (inlineDelay)
                            {
                                MarkScanned(cache, scanned, delayIndex);
                                included.Add(start);
                                included.Add(delayIndex);
                                owned.Add(start);
                                owned.Add(delayIndex);
                                if (delayIndex > maxIndex) maxIndex = delayIndex;

                                bool alwaysTaken = IsAlwaysTakenConditionalBranch(ref startOp);

                                ScanLinearSection(ee, cache, startTarget, start - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, false, start, instructionSet, ref stopIndex, ref stopReason);
                                TraceRecordIndex(traceEvents, start);
                                TraceRecordIndex(traceEvents, delayIndex);

                                bool targetBodyInline = included.Contains(startTarget);
                                if (targetBodyInline && alwaysTaken)
                                    ScanForwardTargetsFromRetainedRange(ee, cache, startTarget, start - 1, start + blockLimit - 1, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, start, instructionSet, ref stopIndex, ref stopReason);

                                if (targetBodyInline)
                                {
                                    isVerticalBranchBlock = true;
                                    verticalTargetIndex = startTarget;
                                    verticalBranchIndex = start;
                                    TryMarkPollingLoop(ee, cache, startTarget, start, delayIndex);

                                    if (alwaysTaken)
                                    {
                                        elidedAlwaysTakenBranches.Add(start);
                                        forcedNextByIndex.Set(delayIndex, startTarget);
                                    }
                                    else
                                    {
                                        inlineBranches.Add(start);
                                    }
                                }
                                else
                                {
                                    inlineBranches.Add(start);
                                }

                                if (!alwaysTaken)
                                {
                                    TraceRecordSkip(traceEvents, fallthrough);
                                    ScanLinearSection(ee, cache, fallthrough, start + blockLimit - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, false, start, instructionSet, ref stopIndex, ref stopReason);
                                }
                            }
                            else
                            {
                                TraceRecordIndex(traceEvents, start);
                                if ((uint)delayIndex < (uint)cache.Count)
                                {
                                    EnsureDecoded(ee, cache, delayIndex);
                                    MarkScanned(cache, scanned, delayIndex);
                                    TraceRecordIndex(traceEvents, delayIndex);
                                }

                                MarkBounceWithDelaySlot(ee, cache, start);
                            }
                        }
                        else
                        {
                            ScanLinearSection(ee, cache, start, start + blockLimit - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, true, start, instructionSet, ref stopIndex, ref stopReason);
                        }
                    }
                    else
                    {
                        ScanLinearSection(ee, cache, start, start + blockLimit - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, true, start, instructionSet, ref stopIndex, ref stopReason);
                    }
                }

                TrimTrailingTraceSkips(traceEvents);

                X86BlockShape shape = workspace.Shape;
                shape.Reset();
                shape.MaxIndex = maxIndex;
                if (isVerticalBranchBlock && verticalTargetIndex >= 0)
                    BuildVerticalBranchOrder(included, start, verticalTargetIndex, shape.OrderedIndices, workspace.IncludedSnapshot);
                else
                    shape.OrderedIndices.CopyFrom(included);
                if (traceEnabled) shape.ScannedIndices.CopyFrom(scanned, true);
                if (traceEnabled) CopyTraceBuffer(traceEvents, shape.TraceEvents);
                CopyTraceBuffer(traceEvents, shape.InlineDepthEvents);
                shape.OwnedIndices.CopyFrom(owned, true);
                shape.PollCalleeIndices.CopyFrom(pollCalleeIndices);
                shape.InlineBranches.CopyFrom(inlineBranches, true);
                shape.ElidedAlwaysTakenBranches.CopyFrom(elidedAlwaysTakenBranches, true);
                shape.RegisterJumpDelayExits.CopyFrom(registerJumpDelayExits, true);
                shape.InlineReturnJumps.CopyFrom(inlineReturnJumps, true);
                shape.InlineReturnDelays.CopyFrom(inlineReturnDelays, true);
                CopyIndexMap(forcedNextByIndex, shape.ForcedNextKeys, shape.ForcedNextValues);
                CopyIndexMap(terminalControlTargetByDelay, shape.TerminalControlTargetKeys, shape.TerminalControlTargetValues);
                shape.IsVerticalBranchBlock = isVerticalBranchBlock;
                shape.VerticalBranchIndex = verticalBranchIndex;
                shape.VerticalTargetIndex = verticalTargetIndex;
                shape.StopIndex = stopIndex;
                shape.StopReason = stopReason;
                return shape;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void ScanLinearSection(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int sectionStart, int sectionEnd, int blockLimit, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, ReusableIntBuffer traceEvents, ref int maxIndex, bool allowImmediateJumpAtSectionStart, int blockStart, X86InstructionSet instructionSet, ref int stopIndex, ref X86StopReason stopReason)
            {
                int cursor = sectionStart;
                int hardEnd = Math.Min(sectionEnd, sectionStart + blockLimit - 1);
                ReusableIntBuffer pendingForwardTargets = AcquireWorkspace().MainPendingTargets;
                pendingForwardTargets.Clear();

                while (true)
                {
                    if ((uint)cursor >= (uint)cache.Count)
                    {
                        int stopAt = cursor;
                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.CacheEnd);
                        TraceRecordAbandon(traceEvents, stopAt, SkipReasonCacheEnd);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        TraceRecordStop(traceEvents, stopAt, SkipReasonCacheEnd);
                        break;
                    }

                    if (cursor > hardEnd)
                    {
                        int stopAt = cursor;
                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.ScanLimit);
                        TraceRecordAbandon(traceEvents, stopAt, SkipReasonScanLimit);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        TraceRecordStop(traceEvents, stopAt, SkipReasonScanLimit);
                        break;
                    }

                    if (included.Contains(cursor))
                    {
                        int stopAt = cursor;
                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.PathJoin);
                        TraceRecordAbandon(traceEvents, stopAt, SkipReasonPathJoin);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        TraceRecordStop(traceEvents, stopAt, SkipReasonPathJoin);
                        break;
                    }

                    if (!EnsureDecoded(ee, cache, cursor))
                    {
                        int stopAt = cursor;
                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.DecodeFailed);
                        TraceRecordAbandon(traceEvents, stopAt, SkipReasonDecodeFailed);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        TraceRecordStop(traceEvents, stopAt, SkipReasonDecodeFailed);
                        break;
                    }

                    ref R5900.ICacheEntry op = ref cache[cursor];
                    MarkScanned(cache, scanned, cursor);
                    TraceRecordIndex(traceEvents, cursor);

                    if (!CanRetainDecoded(instructionSet, ref op))
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.CannotJit);
                        MarkBounce(cache, cursor);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (IsConditionalBranch(ref op))
                    {
                        int target = GetBranchTargetIndexForBlock(ref op, cursor);
                        int delayIndex = cursor + 1;
                        int fallthrough = cursor + 2;

                        if (target == cursor + 1)
                        {
                            SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.BranchTargetsDelaySlot);
                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                                continue;
                            break;
                        }

                        if (!CanInlineBranchDelaySlot(ee, cache, delayIndex, instructionSet))
                        {
                            if ((uint)delayIndex < (uint)cache.Count)
                            {
                                EnsureDecoded(ee, cache, delayIndex);
                                MarkScanned(cache, scanned, delayIndex);
                                TraceRecordIndex(traceEvents, delayIndex);
                            }

                            SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.DelaySlotCannotJit);
                            MarkBounceWithDelaySlot(ee, cache, cursor);
                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                                continue;
                            break;
                        }

                        bool alwaysTaken = IsAlwaysTakenConditionalBranch(ref op);
                        bool terminalUpTakenEdge = target <= cursor;
                        bool targetIsExistingBlockHead = IsExistingCompiledBlockHeadTarget(cache, target, blockStart) ||
                                                         ((uint)target < (uint)cache.Count && EnsureDecoded(ee, cache, target) && IsUpBranchInstruction(cache, target));

                        MarkScanned(cache, scanned, delayIndex);
                        TraceRecordIndex(traceEvents, delayIndex);
                        included.Add(cursor);
                        included.Add(delayIndex);
                        owned.Add(cursor);
                        owned.Add(delayIndex);
                        inlineBranches.Add(cursor);
                        if (delayIndex > maxIndex) maxIndex = delayIndex;
                        if (terminalUpTakenEdge)
                            TryMarkPollingLoop(ee, cache, target, cursor, delayIndex);

                        if (!terminalUpTakenEdge && !targetIsExistingBlockHead)
                            AddPendingForwardTarget(ref pendingForwardTargets, target, delayIndex + 1, hardEnd, cache.Count);

                        if (alwaysTaken)
                        {
                            inlineBranches.Remove(cursor);
                            elidedAlwaysTakenBranches.Add(cursor);

                            if (!terminalUpTakenEdge && !targetIsExistingBlockHead && target > delayIndex && target <= hardEnd && (uint)target < (uint)cache.Count)
                            {
                                forcedNextByIndex.Set(delayIndex, target);
                                TraceRecordSkip(traceEvents, target);
                                cursor = target;
                                continue;
                            }

                            terminalControlTargetByDelay.Set(delayIndex, target);

                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                                continue;
                            SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.TerminalBranch);
                            break;
                        }

                        cursor = fallthrough;
                        continue;
                    }

                    if (IsDirectJal(ref op) || (allowImmediateJumpAtSectionStart || cursor != sectionStart) && IsImmediateJumpBlockHead(ref op))
                    {
                        int delayIndex = cursor + 1;
                        int returnIndex = cursor + 2;
                        int target = op.iTarget;
                        bool directJal = IsDirectJal(ref op);
                        // J only: if the target has already been visited by this scanner
                        // shape, this is a loop/re-entry edge. Do not retain it as an
                        // internal native jump; terminate back to the dispatcher instead.
                        // JAL behavior is intentionally unchanged.
                        bool jumpTargetAlreadyScanned = !directJal && scanned.Contains(target);
                        bool targetIsExistingBlockHead = !directJal &&
                                                         (jumpTargetAlreadyScanned || IsExistingCompiledBlockHeadTarget(cache, target, blockStart));

                        bool inlineDelay = (uint)delayIndex < (uint)cache.Count && CanInlineBranchDelaySlot(ee, cache, delayIndex, instructionSet);
                        if (inlineDelay)
                        {
                            MarkScanned(cache, scanned, delayIndex);
                            TraceRecordIndex(traceEvents, delayIndex);
                            included.Add(cursor);
                            included.Add(delayIndex);
                            owned.Add(cursor);
                            owned.Add(delayIndex);
                            elidedAlwaysTakenBranches.Add(cursor);
                            if (delayIndex > maxIndex) maxIndex = delayIndex;

                            if (MaxJalInlineDepth >= 1 && directJal && (uint)target < (uint)cache.Count)
                            {
                                // A leaf callee may already have been retained by an earlier
                                // JAL in this same shape. Do not turn later calls into terminal
                                // dispatcher exits merely because the emitted callee body already
                                // exists. Re-enter the shared native body; its JR-RA guard will
                                // return directly to the original continuation when RA matches,
                                // or honor the actual RA through the normal register-jump exit.
                                bool reusedRetainedInlineLeaf =
                                    included.Contains(target) &&
                                    IsReusableRetainedInlineLeaf(cache, target, hardEnd, included, inlineReturnJumps, inlineReturnDelays);

                                if (reusedRetainedInlineLeaf ||
                                    TryInlineFullJalCall(ee, cache, target, returnIndex, blockLimit, hardEnd, included, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, blockStart, instructionSet, 1))
                                {
                                    forcedNextByIndex.Set(delayIndex, target);
                                    cursor = returnIndex;
                                    continue;
                                }
                            }

                            if (!directJal && target <= hardEnd && (uint)target < (uint)cache.Count)
                            {
                                // A tail J may enter a leaf body already retained by an
                                // earlier inline JAL in this same block.  That is not an
                                // internal loop: the shared leaf's guarded JR RA honors
                                // the live RA value after executing the body.  Continue
                                // rejecting arbitrary targets inside the retained caller.
                                // A shared JAL footer requires a native return frame.
                                // A plain guest J has no caller continuation, so it must
                                // never enter an already-retained footer label directly.
                                // Keep the ordinary terminal/direct-J handling below.

                                if (!included.Contains(target))
                                {
                                    forcedNextByIndex.Set(delayIndex, target);
                                    TraceRecordSkip(traceEvents, target);
                                    cursor = target;
                                    continue;
                                }

                                // The target may already be retained as a callable JAL footer.
                                // A plain J must not enter that CALL-only footer entry, but it may
                                // still use the same proven straight leaf as a normal tail-inline
                                // copy. Record the edge for the builder; the builder emits a second
                                // linear copy whose JR ra remains an ordinary terminal jump.
                                if (IsReusableRetainedInlineLeaf(cache, target, hardEnd, included, inlineReturnJumps, inlineReturnDelays) &&
                                    IsStraightRetainedInlineLeaf(cache, target, hardEnd, included, inlineReturnJumps, inlineReturnDelays))
                                {
                                    forcedNextByIndex.Set(delayIndex, target);
                                    if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                                        continue;
                                    SetStop(ref stopIndex, ref stopReason, delayIndex, X86StopReason.TerminalJump);
                                    break;
                                }
                            }

                            terminalControlTargetByDelay.Set(delayIndex, target);
                        }
                        else
                        {
                            if ((uint)delayIndex < (uint)cache.Count)
                            {
                                EnsureDecoded(ee, cache, delayIndex);
                                MarkScanned(cache, scanned, delayIndex);
                                TraceRecordIndex(traceEvents, delayIndex);
                            }

                            SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.DelaySlotCannotJit);
                            MarkBounceWithDelaySlot(ee, cache, cursor);
                        }

                        SetStop(ref stopIndex, ref stopReason, cursor, directJal ? X86StopReason.TerminalJal : X86StopReason.TerminalJump);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (IsTerminalSystemControl(op.Index))
                    {
                        // SYSCALL/ERET/BREAK are path terminals, not whole-scan stops.
                        // Branch paths queued before the terminal continue scanning.
                        included.Add(cursor);
                        owned.Add(cursor);
                        if (cursor > maxIndex) maxIndex = cursor;
                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.TerminalSystem);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (IsRegisterJump(ref op))
                    {
                        int delayIndex = cursor + 1;
                        if ((uint)delayIndex < (uint)cache.Count && CanInlineBranchDelaySlot(ee, cache, delayIndex, instructionSet))
                        {
                            MarkScanned(cache, scanned, delayIndex);
                            TraceRecordIndex(traceEvents, delayIndex);
                            included.Add(cursor);
                            included.Add(delayIndex);
                            owned.Add(cursor);
                            owned.Add(delayIndex);
                            registerJumpDelayExits.Add(delayIndex);
                            if (delayIndex > maxIndex) maxIndex = delayIndex;
                        }
                        else
                        {
                            if ((uint)delayIndex < (uint)cache.Count)
                            {
                                EnsureDecoded(ee, cache, delayIndex);
                                MarkScanned(cache, scanned, delayIndex);
                                TraceRecordIndex(traceEvents, delayIndex);
                            }

                            SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.DelaySlotCannotJit);
                            MarkBounceWithDelaySlot(ee, cache, cursor);
                        }

                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.TerminalRegisterJump);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (IsControlFlowWithDelaySlot(ref op) || IsTerminalSystemControl(op.Index) || !CanEmitMiddleInstruction(instructionSet, ref op))
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, X86StopReason.NotRetained);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Count, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    included.Add(cursor);
                    owned.Add(cursor);
                    if (cursor > maxIndex) maxIndex = cursor;
                    cursor++;
                }
            }


            // RA tracking is scan-local scratch; never allocate a new dictionary or snapshot
            // for each inlined JAL or queued branch. Each recursion depth owns its own state.
            private sealed class FixedRaSlots
            {
                private const int Capacity = 64;
                private readonly long[] keys = new long[Capacity];
                private readonly bool[] goods = new bool[Capacity];
                private int count;

                public void Clear() => count = 0;
                public bool this[long key]
                {
                    set
                    {
                        for (int i = 0; i < count; i++)
                            if (keys[i] == key) { goods[i] = value; return; }
                        if (count == Capacity) throw new InvalidOperationException("EE inline RA slot capacity exhausted.");
                        keys[count] = key;
                        goods[count++] = value;
                    }
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public bool TryGetValue(long key, out bool good)
                {
                    for (int i = 0; i < count; i++)
                        if (keys[i] == key) { good = goods[i]; return true; }
                    good = false;
                    return false;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public void CopyFrom(FixedRaSlots other)
                {
                    count = other.count;
                    Array.Copy(other.keys, keys, count);
                    Array.Copy(other.goods, goods, count);
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public void MergeWith(FixedRaSlots other)
                {
                    for (int i = 0; i < count; i++)
                    {
                        bool matched = other.TryGetValue(keys[i], out bool good);
                        goods[i] = goods[i] && matched && good;
                    }
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public void RemoveBase(int baseReg)
                {
                    int dst = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if ((int)(keys[i] >> 32) == baseReg) continue;
                        keys[dst] = keys[i];
                        goods[dst++] = goods[i];
                    }
                    count = dst;
                }
            }

            private sealed class InlineRaState
            {
                public bool Intact;
                public int SpDelta;
                public bool SpKnown;
                public readonly FixedRaSlots Slots = new FixedRaSlots();
            }

            private sealed class InlineRaWorkspace
            {
                private const int MaxTargets = 512;
                internal readonly FixedRaSlots Slots = new FixedRaSlots();
                internal readonly System.Collections.Generic.Dictionary<int, InlineRaState> Targets =
                    new System.Collections.Generic.Dictionary<int, InlineRaState>(MaxTargets);
                private readonly InlineRaState[] states = new InlineRaState[MaxTargets];
                private int used;
                internal InlineRaWorkspace()
                {
                    for (int i = 0; i < states.Length; i++) states[i] = new InlineRaState();
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                internal void Reset()
                {
                    Slots.Clear(); Targets.Clear(); used = 0;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                internal InlineRaState Take()
                {
                    if (used == states.Length)
                        throw new InvalidOperationException("EE inline RA snapshot capacity exhausted.");
                    return states[used++];
                }
            }

            // Converging forks keep only the RA provenance valid on every path.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void MergeInlineRaSnapshot(
                InlineRaWorkspace workspace,
                int target, bool intact, int spDelta, bool spKnown, FixedRaSlots slots)
            {
                var snapshots = workspace.Targets;
                if (!snapshots.TryGetValue(target, out InlineRaState existing))
                {
                    existing = workspace.Take();
                    existing.Intact = intact;
                    existing.SpDelta = spDelta;
                    existing.SpKnown = spKnown;
                    existing.Slots.CopyFrom(slots);
                    snapshots.Add(target, existing);
                    return;
                }
                existing.Intact &= intact;
                if (existing.SpDelta != spDelta || !spKnown)
                    existing.SpKnown = false;
                existing.Slots.MergeWith(slots);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void RestoreInlineRaSnapshot(
                System.Collections.Generic.Dictionary<int, InlineRaState> snapshots,
                int target, ref bool intact, ref int spDelta, ref bool spKnown, FixedRaSlots slots)
            {
                slots.Clear();
                if (!snapshots.TryGetValue(target, out InlineRaState saved))
                {
                    intact = false;
                    spKnown = false;
                    return;
                }
                intact = saved.Intact;
                spDelta = saved.SpDelta;
                spKnown = saved.SpKnown;
                slots.CopyFrom(saved.Slots);
            }

            // Slot identity. SP-relative slots are normalised to a BODY-ENTRY-relative
            // offset using this path's running displacement, so "sp-0x10 ... sp+0x10" only
            // matches when the save and the reload sit at the same frame depth. Without
            // this, sd ra,0x10(sp) / addiu sp,sp,-0x20 / ld ra,0x10(sp) keys identically
            // while addressing two different words.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static long RaSlotKey(int baseReg, int imm16, int spDelta)
            {
                int off = (short)imm16;
                if (baseReg == 29)
                    off += spDelta;
                return ((long)baseReg << 32) | (uint)off;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void InvalidateRaSlotsForBase(FixedRaSlots raSlots, int baseReg)
            {
                raSlots.RemoveBase(baseReg);
            }

            // Which GPR an instruction writes, or 0 for none. Used only to keep slot
            // identities honest -- it never decides RA intactness by itself.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int GprWriteTarget(int op, int fn, int rt, int rd)
            {
                switch (op)
                {
                    case 0x00: return (fn == 0x08 || fn == 0x0C || fn == 0x0D || fn == 0x11 || fn == 0x13) ? 0 : rd;
                    case 0x01: return (rt >= 0x10 && rt <= 0x13) ? 31 : 0;
                    case 0x03: return 31;
                    case 0x1C: return rd;
                    case 0x02:
                    case 0x04: case 0x05: case 0x06: case 0x07:
                    case 0x14: case 0x15: case 0x16: case 0x17:
                    case 0x28: case 0x29: case 0x2A: case 0x2B: case 0x2C:
                    case 0x2D: case 0x2E: case 0x2F: case 0x1F:
                    case 0x38: case 0x39: case 0x3A: case 0x3C: case 0x3E: case 0x3F:
                        return 0;
                    default: return rt;
                }
            }

            // One instruction's effect on RA provenance, applied on the scanner's real walk.
            //
            // RA intactness is determined by PRESERVATION ONLY: a reload matching an earlier
            // save of RA to the SAME slot at the SAME frame depth keeps it intact; a reload
            // with no such save marks it modified. A nested JAL's own link write and return
            // are that level's concern, not this one. All state here is per path -- it is
            // snapshotted at forks, restored on resume, and merged conservatively.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void UpdateInlineRaState(ref R5900.ICacheEntry entry,
                FixedRaSlots raSlots, ref bool raIntact,
                ref int spDelta, ref bool spKnown)
            {
                uint w = entry.u32;
                int op = (int)(w >> 26);
                int rs = (int)((w >> 21) & 31);
                int rt = (int)((w >> 16) & 31);
                int rd = (int)((w >> 11) & 31);
                int fn = (int)(w & 63);
                int imm = (int)(w & 0xFFFF);

                if (rt == 31)
                {
                    // sw/sd/sq ra, off(base)
                    if (op == 0x2B || op == 0x3F || op == 0x1F)
                    {
                        if (rs == 29 && !spKnown)
                            return;                       // frame depth unknown: record nothing
                        raSlots[RaSlotKey(rs, imm, spDelta)] = raIntact;
                        return;
                    }

                    // lw/ld/lq ra, off(base)
                    if (op == 0x23 || op == 0x37 || op == 0x1E)
                    {
                        raIntact = (rs != 29 || spKnown) &&
                                   raSlots.TryGetValue(RaSlotKey(rs, imm, spDelta), out bool good) && good;
                        return;
                    }
                }

                int written = GprWriteTarget(op, fn, rt, rd);

                // Any other write to RA replaces the link (a reload from an untracked slot,
                // a move, arithmetic). Only a call's own link write (JAL, JALR, the REGIMM
                // link branches) is left to that call's level, per the rule above.
                if (written == 31 && op != 0x03 && op != 0x01 && !(op == 0x00 && fn == 0x09))
                {
                    raIntact = false;
                    InvalidateRaSlotsForBase(raSlots, 31);
                    return;
                }

                if (written == 29)
                {
                    // Track the frame only through immediate adjustments of SP by itself.
                    if ((op == 0x09 || op == 0x19) && rs == 29)
                        spDelta += (short)imm;
                    else
                        spKnown = false;
                    return;
                }

                if (written != 0)
                    InvalidateRaSlotsForBase(raSlots, written);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool IsReusableRetainedInlineLeaf(DecodedOps cache, int target, int hardEnd, IndexSet included, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays)
            {
                int cursor = target;
                int guard = 0;
                while ((uint)cursor < (uint)cache.Count && cursor <= hardEnd && guard++ < 64)
                {
                    if (!included.Contains(cursor))
                        return false;

                    ref R5900.ICacheEntry op = ref cache[cursor];
                    if (inlineReturnJumps.Contains(cursor) && IsJrRa(ref op))
                    {
                        int delayIndex = cursor + 1;
                        return (uint)delayIndex < (uint)cache.Count &&
                               included.Contains(delayIndex) &&
                               inlineReturnDelays.Contains(delayIndex);
                    }

                    // Reuse only a straight-line leaf body. Complex retained callees need
                    // per-call return routing and are intentionally left to the full scanner.
                    if (IsConditionalBranch(ref op) || IsControlFlowWithDelaySlot(ref op) || IsTerminalSystemControl(op.Index))
                        return false;

                    cursor++;
                }

                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool IsStraightRetainedInlineLeaf(DecodedOps cache, int target, int hardEnd, IndexSet included, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays)
            {
                int cursor = target;
                while ((uint)cursor < (uint)cache.Count && cursor <= hardEnd && included.Contains(cursor))
                {
                    ref R5900.ICacheEntry op = ref cache[cursor];
                    if (IsConditionalBranch(ref op) || IsDirectJal(ref op) || IsImmediateJumpBlockHead(ref op) || IsTerminalSystemControl(op.Index))
                        return false;

                    if (IsRegisterJump(ref op))
                    {
                        int delay = cursor + 1;
                        return IsJrRa(ref op) && inlineReturnJumps.Contains(cursor) &&
                               (uint)delay < (uint)cache.Count && included.Contains(delay) && inlineReturnDelays.Contains(delay);
                    }
                    cursor++;
                }
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool TryInlineFullJalCall(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int target, int returnIndex, int blockLimit, int hardEnd, IndexSet blockIncluded, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, ReusableIntBuffer traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, int inlineDepth)
            {
                ReusableIntBuffer inlineCallStack = AcquireWorkspace().InlineCallStack;
                inlineCallStack.Clear();
                return TryInlineFullJalCall(ee, cache, target, returnIndex, blockLimit, hardEnd, blockIncluded, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, blockStart, instructionSet, inlineDepth, inlineCallStack);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool TryInlineFullJalCall(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int target, int returnIndex, int blockLimit, int hardEnd, IndexSet blockIncluded, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, ReusableIntBuffer traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, int inlineDepth, ReusableIntBuffer inlineCallStack)
            {
                // A callee body may be emitted only once per block. The block-global
                // included set must be consulted in addition to the enclosing inline
                // body's local set: a callee already inlined from another call site
                // shares one emitted copy, and per-index return maps (forcedNext of
                // its jr-ra delay) would be overwritten by a second inline, sending
                // the first call site's return to the wrong continuation.
                // MaxInlineJalDepth is the structural cap (one footer return slot per
                // depth); MaxJalInlineDepth is the tunable cap. Depth 1 is the leaf call
                // from the main body; anything higher is a call made from inside an
                // already-inlined callee.
                if (inlineDepth > MaxInlineJalDepth || inlineDepth > MaxJalInlineDepth ||
                    included.Contains(target) ||
                    (blockIncluded != included && blockIncluded.Contains(target)) ||
                    inlineCallStack.Contains(target))
                    return false;

                inlineCallStack.Add(target);
                bool result = InlineFullJalCallBody(ee, cache, target, returnIndex, blockLimit, hardEnd, blockIncluded, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, blockStart, instructionSet, inlineDepth, inlineCallStack);
                inlineCallStack.RemoveValue(target);
                return result;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool InlineFullJalCallBody(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int target, int returnIndex, int blockLimit, int hardEnd, IndexSet blockIncluded, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, ReusableIntBuffer traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, int inlineDepth, ReusableIntBuffer inlineCallStack)
            {
                int localLimit = blockLimit > 4 ? blockLimit : 4;
                int localHardEnd = Math.Min(cache.Count - 1, target + localLimit - 1);
                int markMin = target - localLimit - 2;
                int markMax = target + localLimit + 2;
                ScannerWorkspace workspace = AcquireWorkspace();
                int workspaceDepth = inlineDepth <= MaxInlineJalDepth ? inlineDepth : MaxInlineJalDepth;
                IndexSet localIncluded = workspace.ResetSet(workspace.InlineIncluded, workspaceDepth, localLimit, markMin, markMax);
                IndexSet localScanned = workspace.ResetSet(workspace.InlineScanned, workspaceDepth, localLimit, markMin, markMax);
                IndexSet localOwned = workspace.ResetSet(workspace.InlineOwned, workspaceDepth, localLimit, markMin, markMax);
                IndexSet localInlineBranches = workspace.ResetSet(workspace.InlineBranches, workspaceDepth, 4, markMin, markMax);
                IndexSet localElidedAlwaysTakenBranches = workspace.ResetSet(workspace.InlineElided, workspaceDepth, 4, markMin, markMax);
                IndexSet localRegisterJumpDelayExits = workspace.ResetSet(workspace.InlineRegisterExits, workspaceDepth, 4, markMin, markMax);
                IndexSet localInlineReturnJumps = workspace.ResetSet(workspace.InlineReturnJumps, workspaceDepth, 4, markMin, markMax);
                IndexSet localInlineReturnDelays = workspace.ResetSet(workspace.InlineReturnDelays, workspaceDepth, 4, markMin, markMax);
                IndexMap localForcedNextByIndex = workspace.ResetMap(workspace.InlineForcedNext, workspaceDepth, 4, markMin, markMax);
                IndexMap localTerminalControlTargetByDelay = workspace.ResetMap(workspace.InlineTerminalTargets, workspaceDepth, 4, markMin, markMax);
                ReusableIntBuffer localTraceEvents = traceEvents != null ? workspace.InlineTrace[workspaceDepth] : null;
                if (localTraceEvents != null) localTraceEvents.Clear();
                ReusableIntBuffer pendingForwardTargets = workspace.InlinePendingTargets[workspaceDepth];
                pendingForwardTargets.Clear();

                int cursor = target;
                int localMaxIndex = target - 1;

                // RA provenance for this callee body. An inlined JR RA is emitted as a host
                // RET to the caller's continuation, which is only legal while RA still holds
                // the value the JAL linked. raSlots records base+offset slots this body saved
                // an intact RA into; a reload from such a slot restores intactness, a reload
                // from anywhere else (the tail-call idiom) does not, and any other write to
                // RA clears it. raPathLinear drops as soon as the walk stops being straight
                // line, because then the accumulated state no longer describes this path.
                InlineRaWorkspace raWorkspace = workspace.Ra[workspaceDepth];
                raWorkspace.Reset();
                FixedRaSlots raSlots = raWorkspace.Slots;
                bool raIntact = true;
                int raSpDelta = 0;
                bool raSpKnown = true;
                // RA provenance captured at each queued forward target, so a path resumed
                // from the queue continues with the state its fork had rather than the
                // state the previously walked path happened to leave behind. A target
                // reachable from several forks merges conservatively.
                var raAtTarget = raWorkspace.Targets;

                while (true)
                {
                    if ((uint)cursor >= (uint)cache.Count || cursor > localHardEnd)
                        return false;

                    // Reject overlap with anything already retained anywhere in the
                    // block (or by an enclosing inline body): each index is emitted
                    // once, so a second shape over the same index corrupts its
                    // control maps.
                    if (localIncluded.Contains(cursor) || included.Contains(cursor) ||
                        (blockIncluded != included && blockIncluded.Contains(cursor)))
                        return false;

                    if (!EnsureDecoded(ee, cache, cursor))
                        return false;


                    ref R5900.ICacheEntry op = ref cache[cursor];
                    MarkScanned(cache, localScanned, cursor);
                    TraceRecordIndexDepth(localTraceEvents, cursor, inlineDepth);

                    // RA tracking, on the path the scanner actually walks. Every visited
                    // instruction passes through here exactly once, before any dispatch.
                    UpdateInlineRaState(ref op, raSlots, ref raIntact, ref raSpDelta, ref raSpKnown);

                    if (!CanRetainDecoded(instructionSet, ref op))
                        return false;

                    if (IsConditionalBranch(ref op))
                    {
                        int branchTarget = GetBranchTargetIndexForBlock(ref op, cursor);
                        if (branchTarget <= cursor + 1)
                            return false;

                        int delayIndex = cursor + 1;
                        int fallthrough = cursor + 2;
                        if ((uint)delayIndex >= (uint)cache.Count || !CanInlineBranchDelaySlot(ee, cache, delayIndex, instructionSet))
                            return false;

                        MarkScanned(cache, localScanned, delayIndex);
                        TraceRecordIndexDepth(localTraceEvents, delayIndex, inlineDepth);
                        localIncluded.Add(cursor);
                        localIncluded.Add(delayIndex);
                        localOwned.Add(cursor);
                        localOwned.Add(delayIndex);
                        localInlineBranches.Add(cursor);
                        if (delayIndex > localMaxIndex) localMaxIndex = delayIndex;

                        bool alwaysTaken = IsAlwaysTakenConditionalBranch(ref op);
                        bool targetIsExistingBlockHead = IsExistingCompiledBlockHeadTarget(cache, branchTarget, blockStart) ||
                                                         ((uint)branchTarget < (uint)cache.Count && EnsureDecoded(ee, cache, branchTarget) && IsUpBranchInstruction(cache, branchTarget));
                        if (!targetIsExistingBlockHead)
                            AddPendingForwardTarget(ref pendingForwardTargets, branchTarget, delayIndex + 1, localHardEnd, cache.Count);
                            MergeInlineRaSnapshot(raWorkspace, branchTarget, raIntact, raSpDelta, raSpKnown, raSlots);

                        if (alwaysTaken)
                        {
                            localInlineBranches.Remove(cursor);
                            localElidedAlwaysTakenBranches.Add(cursor);
                            localForcedNextByIndex.Set(delayIndex, branchTarget);
                            if (!targetIsExistingBlockHead && branchTarget > delayIndex && branchTarget <= localHardEnd && (uint)branchTarget < (uint)cache.Count)
                            {
                                TraceRecordSkip(localTraceEvents, branchTarget);
                                cursor = branchTarget;
                                continue;
                            }
                            return false;
                        }

                        cursor = fallthrough;
                        continue;
                    }

                    if (IsDirectJal(ref op))
                    {
                        int delayIndex = cursor + 1;
                        int nestedReturnIndex = cursor + 2;
                        int nestedTarget = op.iTarget;
                        if (localIncluded.Contains(nestedTarget))
                            return false;

                        if ((uint)delayIndex >= (uint)cache.Count || !CanInlineBranchDelaySlot(ee, cache, delayIndex, instructionSet))
                            return false;

                        MarkScanned(cache, localScanned, delayIndex);
                        TraceRecordIndexDepth(localTraceEvents, delayIndex, inlineDepth);
                        localIncluded.Add(cursor);
                        localIncluded.Add(delayIndex);
                        localOwned.Add(cursor);
                        localOwned.Add(delayIndex);
                        localElidedAlwaysTakenBranches.Add(cursor);
                        if (delayIndex > localMaxIndex) localMaxIndex = delayIndex;

                        bool reusedNestedInlineLeaf =
                            (localIncluded.Contains(nestedTarget) || blockIncluded.Contains(nestedTarget)) &&
                            IsReusableRetainedInlineLeaf(
                                cache,
                                nestedTarget,
                                localHardEnd,
                                localIncluded.Contains(nestedTarget) ? localIncluded : blockIncluded,
                                localIncluded.Contains(nestedTarget) ? localInlineReturnJumps : inlineReturnJumps,
                                localIncluded.Contains(nestedTarget) ? localInlineReturnDelays : inlineReturnDelays);

                        if (!reusedNestedInlineLeaf &&
                            !TryInlineFullJalCall(ee, cache, nestedTarget, nestedReturnIndex, blockLimit, localHardEnd, blockIncluded, localIncluded, localScanned, localOwned, localInlineBranches, localElidedAlwaysTakenBranches, localRegisterJumpDelayExits, localInlineReturnJumps, localInlineReturnDelays, localForcedNextByIndex, localTerminalControlTargetByDelay, localTraceEvents, ref localMaxIndex, blockStart, instructionSet, inlineDepth + 1, inlineCallStack))
                            return false;

                        localForcedNextByIndex.Set(delayIndex, nestedTarget);
                        cursor = nestedReturnIndex;
                        continue;
                    }

                    // A direct J inside an inlined callee is just a continuation, exactly
                    // like an always-taken branch: retain the J and its delay slot, record
                    // the edge on the delay slot, and keep scanning at the target. RA state
                    // carries through unchanged because this is the same path, not a fork.
                    if (IsImmediateJumpBlockHead(ref op))
                    {
                        int jDelayIndex = cursor + 1;
                        if ((uint)jDelayIndex >= (uint)cache.Count ||
                            !CanInlineBranchDelaySlot(ee, cache, jDelayIndex, instructionSet))
                            return false;

                        int jTarget = op.iTarget;

                        MarkScanned(cache, localScanned, jDelayIndex);
                        TraceRecordIndexDepth(localTraceEvents, jDelayIndex, inlineDepth);
                        localIncluded.Add(cursor);
                        localOwned.Add(cursor);
                        localIncluded.Add(jDelayIndex);
                        localOwned.Add(jDelayIndex);
                        localElidedAlwaysTakenBranches.Add(cursor);
                        if (jDelayIndex > localMaxIndex) localMaxIndex = jDelayIndex;

                        // Switch OFF: the callee stays inlined up to here, then this path
                        // terminates. No forcedNext, so the builder emits the delay slot
                        // followed by EmitTerminalBranchExitBlock at the J target.
                        if (!RetainInlinedJumpsInJalBodies)
                        {
                            localTerminalControlTargetByDelay.Set(jDelayIndex, jTarget);

                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, localIncluded, localScanned, localHardEnd, cache.Count, localTraceEvents, out cursor))
                            {
                                RestoreInlineRaSnapshot(raAtTarget, cursor, ref raIntact, ref raSpDelta, ref raSpKnown, raSlots);
                                continue;
                            }

                            break;
                        }

                        if ((uint)jTarget >= (uint)cache.Count || jTarget > localHardEnd)
                            return false;

                        // J only: a target already visited by either this inline scanner
                        // or its enclosing scanner is a loop/re-entry target. End this path
                        // at the J instead of creating a native backedge inside the delegate.
                        // JAL handling above is deliberately unaffected.
                        bool jTargetAlreadyScanned = localScanned.Contains(jTarget) || scanned.Contains(jTarget);
                        if (jTargetAlreadyScanned)
                        {
                            localTerminalControlTargetByDelay.Set(jDelayIndex, jTarget);

                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, localIncluded, localScanned, localHardEnd, cache.Count, localTraceEvents, out cursor))
                            {
                                RestoreInlineRaSnapshot(raAtTarget, cursor, ref raIntact, ref raSpDelta, ref raSpKnown, raSlots);
                                continue;
                            }

                            break;
                        }

                        localForcedNextByIndex.Set(jDelayIndex, jTarget);

                        // Target already retained: the label exists, so the edge resolves;
                        // this path simply joins there instead of re-walking it.
                        if (localIncluded.Contains(jTarget) || included.Contains(jTarget) ||
                            (blockIncluded != included && blockIncluded.Contains(jTarget)))
                        {
                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, localIncluded, localScanned, localHardEnd, cache.Count, localTraceEvents, out cursor))
                            {
                                RestoreInlineRaSnapshot(raAtTarget, cursor, ref raIntact, ref raSpDelta, ref raSpKnown, raSlots);
                                continue;
                            }

                            break;
                        }

                        TraceRecordSkip(localTraceEvents, jTarget);
                        cursor = jTarget;
                        continue;
                    }

                    if (op.Index == R5900.OpIndexes.ASM_SYSCALL)
                    {
                        // SYSCALL is a valid terminal for an inlined JAL path just like
                        // JR RA. The emitted syscall exits the native block itself, so
                        // there is no synthetic return edge to the caller continuation.
                        localIncluded.Add(cursor);
                        localOwned.Add(cursor);
                        if (cursor > localMaxIndex) localMaxIndex = cursor;

                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, localIncluded, localScanned, localHardEnd, cache.Count, localTraceEvents, out cursor))
                        {
                            RestoreInlineRaSnapshot(raAtTarget, cursor, ref raIntact, ref raSpDelta, ref raSpKnown, raSlots);
                            continue;
                        }

                        break;
                    }

                    if (IsTerminalSystemControl(op.Index))
                        return false;

                    if (IsRegisterJump(ref op))
                    {
                        if (!IsJrRa(ref op))
                            return false;

                        // Only an RA still holding the linked value may become a host RET.
                        // A reload with no matching save, an unrestored clobber, or a body
                        // whose walk was not straight line all leave the JR terminal.
                        int delayIndex = cursor + 1;
                        if ((uint)delayIndex >= (uint)cache.Count || !CanInlineBranchDelaySlot(ee, cache, delayIndex, instructionSet))
                            return false;

                        MarkScanned(cache, localScanned, delayIndex);
                        TraceRecordIndexDepth(localTraceEvents, delayIndex, inlineDepth);
                        // JR RA is retained emitted control just like its delay slot.
                        // It must be present in Included so later JALs to this already-
                        // retained leaf can recognize and reuse the complete body.
                        // Previously only ownership/return metadata was recorded, which
                        // made IsReusableRetainedInlineLeaf() reject the body at JR RA.
                        localIncluded.Add(cursor);
                        localOwned.Add(cursor);
                        localIncluded.Add(delayIndex);
                        localOwned.Add(delayIndex);
                        if (delayIndex > localMaxIndex) localMaxIndex = delayIndex;

                        // The body is inlined either way; only this JR's emission differs.
                        // RA still holding the linked value returns to the caller's
                        // continuation as a host RET through the footer slot. A modified RA
                        // becomes an ordinary terminal register jump that honors whatever RA
                        // actually points at, exactly like a non-inlined JR RA.
                        if (raIntact)
                        {
                            localInlineReturnJumps.Add(cursor);
                            localInlineReturnDelays.Add(delayIndex);
                            localForcedNextByIndex.Set(delayIndex, returnIndex);
                        }
                        else
                        {
                            localRegisterJumpDelayExits.Add(delayIndex);
                        }

                        if (pendingForwardTargets != null)
                        {
                            while (pendingForwardTargets.Count > 0)
                            {
                                int next = pendingForwardTargets[0];
                                pendingForwardTargets.RemoveAt(0);
                                if (localIncluded.Contains(next) || localScanned.Contains(next))
                                    continue;
                                return false;
                            }
                        }

                        break;
                    }

                    if (!CanEmitMiddleInstruction(instructionSet, ref op))
                        return false;

                    localIncluded.Add(cursor);
                    localOwned.Add(cursor);
                    if (cursor > localMaxIndex) localMaxIndex = cursor;
                    cursor++;
                }

                MergeIndexSet(localIncluded, included);
                MergeIndexSet(localScanned, scanned);
                MergeIndexSet(localOwned, owned);
                MergeIndexSet(localInlineBranches, inlineBranches);
                MergeIndexSet(localElidedAlwaysTakenBranches, elidedAlwaysTakenBranches);
                MergeIndexSet(localRegisterJumpDelayExits, registerJumpDelayExits);
                MergeIndexSet(localInlineReturnJumps, inlineReturnJumps);
                MergeIndexSet(localInlineReturnDelays, inlineReturnDelays);
                MergeIndexMap(localForcedNextByIndex, forcedNextByIndex);
                MergeIndexMap(localTerminalControlTargetByDelay, terminalControlTargetByDelay);

                if (traceEvents != null && localTraceEvents != null)
                {
                    for (int i = 0; i < localTraceEvents.Count; i++)
                        traceEvents.Add(localTraceEvents[i]);
                }

                if (localMaxIndex > maxIndex)
                    maxIndex = localMaxIndex;

                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool IsJrRa(ref R5900.ICacheEntry op)
            {
                return op.Index == R5900.OpIndexes.ASM_JR && (op.Rs & 31) == 31;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void MergeIndexSet(IndexSet source, IndexSet destination)
            {
                if (source == null || destination == null)
                    return;

                for (int i = 0; i < source.Count; i++)
                    destination.Add(source[i]);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void MergeIndexMap(IndexMap source, IndexMap destination)
            {
                if (source == null || destination == null)
                    return;

                for (int i = 0; i < source.Count; i++)
                    destination.Set(source.GetKeyAt(i), source.GetValueAt(i));
            }

            // A J or JAL in a branch's delay slot.
            private static bool IsJumpInDelaySlot(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int delayIndex, X86InstructionSet instructionSet)
            {
                if ((uint)delayIndex >= (uint)cache.Count || !EnsureDecoded(ee, cache, delayIndex))
                    return false;

                ref R5900.ICacheEntry delay = ref cache[delayIndex];
                return CanRetainDecoded(instructionSet, ref delay) && (IsDirectJal(ref delay) || IsImmediateJumpBlockHead(ref delay));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool CanInlineBranchDelaySlot(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int delayIndex, X86InstructionSet instructionSet)
            {
                if ((uint)delayIndex >= (uint)cache.Count || !EnsureDecoded(ee, cache, delayIndex))
                    return false;

                ref R5900.ICacheEntry delay = ref cache[delayIndex];
                if (!CanRetainDecoded(instructionSet, ref delay))
                    return false;

                if (IsConditionalBranch(ref delay) || IsControlFlowWithDelaySlot(ref delay))
                    return false;

                if (IsTerminalSystemControl(delay.Index))
                    return true;

                return CanEmitMiddleInstruction(instructionSet, ref delay);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void MarkScanned(DecodedOps cache, IndexSet scanned, int index)
            {
                scanned.Add(index);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TryMarkPollingLoop(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int targetIndex, int branchIndex, int delayIndex)
            {
                if (ee == null || cache == null ||
                    (uint)targetIndex >= (uint)cache.Count ||
                    (uint)branchIndex >= (uint)cache.Count ||
                    (uint)delayIndex >= (uint)cache.Count)
                    return;

                if (targetIndex >= branchIndex)
                    return;

                int distance = branchIndex - targetIndex;
                if (distance <= 0 || distance > WaitMaxLoopDistance)
                    return;

                bool extended = false;
                System.Collections.Generic.Dictionary<int, PollCallee> calls = null;

                for (int i = targetIndex; i <= delayIndex; i++)
                {
                    cache.Jit[i].isPolling = false;

                    if (!EnsureDecoded(ee, cache, i))
                        return;

                    if (i == branchIndex)
                        continue;

                    ref R5900.ICacheEntry e = ref cache[i];
                    if (e.u32 == 0)
                        continue;

                    // A conditional branch that leaves the loop (a vsync/flag wait's exit
                    // test) changes no state: the loop is still a pure poll. Its delay slot
                    // is checked as an ordinary member below.
                    if (IsConditionalBranch(ref e) &&
                        e.Index != R5900.OpIndexes.ASM_BGEZAL && e.Index != R5900.OpIndexes.ASM_BGEZALL &&
                        e.Index != R5900.OpIndexes.ASM_BLTZAL && e.Index != R5900.OpIndexes.ASM_BLTZALL)
                    {
                        int exitTarget = GetBranchTargetIndexForBlock(ref e, i);
                        if (exitTarget < targetIndex || exitTarget > delayIndex)
                            continue;
                        return;
                    }

                    // A call to a routine proven to be a pure leaf (PollCalleeEffects): the loop
                    // still only reads. Its delay slot is checked as an ordinary member next.
                    if (e.Index == R5900.OpIndexes.ASM_JAL)
                    {
                        if (i + 1 >= branchIndex || !PollCalleeEffects(ee, cache, e.iTarget, out PollCallee callee))
                            return;
                        (calls ??= new System.Collections.Generic.Dictionary<int, PollCallee>())[i] = callee;
                        extended = true;
                        continue;
                    }

                    switch (e.Index)
                    {
                        // Register arithmetic: a pure function of its inputs, so the loop stays a
                        // poll as long as none of them is carried from one iteration to the next
                        // (PollIterationCarriesState).
                        case R5900.OpIndexes.ASM_ADDIU:
                        case R5900.OpIndexes.ASM_DADDIU:
                        case R5900.OpIndexes.ASM_ADDU:
                        case R5900.OpIndexes.ASM_DADDU:
                        case R5900.OpIndexes.ASM_SUBU:
                        case R5900.OpIndexes.ASM_DSUBU:
                        case R5900.OpIndexes.ASM_SLL:
                        case R5900.OpIndexes.ASM_SRL:
                        case R5900.OpIndexes.ASM_SRA:
                        case R5900.OpIndexes.ASM_DSLL:
                        case R5900.OpIndexes.ASM_DSRL:
                        case R5900.OpIndexes.ASM_DSRA:
                        case R5900.OpIndexes.ASM_DSLL32:
                        case R5900.OpIndexes.ASM_DSRL32:
                        case R5900.OpIndexes.ASM_DSRA32:
                            extended = true;
                            break;
                        case R5900.OpIndexes.ASM_NOP:
                        case R5900.OpIndexes.ASM_LB:
                        case R5900.OpIndexes.ASM_LBU:
                        case R5900.OpIndexes.ASM_LH:
                        case R5900.OpIndexes.ASM_LHU:
                        case R5900.OpIndexes.ASM_LW:
                        case R5900.OpIndexes.ASM_LWU:
                        case R5900.OpIndexes.ASM_LWL:
                        case R5900.OpIndexes.ASM_LWR:
                        case R5900.OpIndexes.ASM_LD:
                        case R5900.OpIndexes.ASM_LDL:
                        case R5900.OpIndexes.ASM_LDR:
                        case R5900.OpIndexes.ASM_LQ:
                        case R5900.OpIndexes.ASM_LUI:
                        case R5900.OpIndexes.ASM_AND:
                        case R5900.OpIndexes.ASM_ANDI:
                        case R5900.OpIndexes.ASM_OR:
                        case R5900.OpIndexes.ASM_ORI:
                        case R5900.OpIndexes.ASM_XOR:
                        case R5900.OpIndexes.ASM_XORI:
                        case R5900.OpIndexes.ASM_NOR:
                        case R5900.OpIndexes.ASM_SLT:
                        case R5900.OpIndexes.ASM_SLTI:
                        case R5900.OpIndexes.ASM_SLTU:
                        case R5900.OpIndexes.ASM_SLTIU:
                        case R5900.OpIndexes.ASM_SYNC:
                        case R5900.OpIndexes.ASM_SYNC_P:
                        case R5900.OpIndexes.ASM_PREF:
                        case R5900.OpIndexes.ASM_CACHE:
                            break;

                        default:
                            return;
                    }
                }

                // Loops of the original form keep their original test; the forms added above
                // (calls, register arithmetic) take the iteration-order test.
                if (extended
                        ? PollIterationCarriesState(cache, targetIndex, branchIndex, delayIndex, calls)
                        : PollingLoopCarriesGprState(cache, targetIndex, branchIndex, delayIndex))
                    return;
                if (calls != null)
                    foreach (PollCallee callee in calls.Values)
                    {
                        pollCalleeIndices.AddRange(callee.Words);
                        // Entering the routine keeps the loop's polling mode (MarkPollCallee).
                        foreach (int w in callee.Words)
                            cache.Jit[w].MarkPollCallee();
                    }

                //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"TryMarkPolling Success {cache[targetIndex].iAddress:X8}->{cache[delayIndex].iAddress:X8}");
                for (int i = targetIndex; i <= delayIndex; i++)
                {
                    cache.Jit[i].isPolling = true;
                }

            }

            private static bool PollingLoopCarriesGprState(DecodedOps cache, int start, int branch, int end)
            {
                uint* words = stackalloc uint[WaitMaxLoopDistance + 2];
                for (int i = start; i <= end; i++)
                    words[i - start] = cache[i].u32;
                return global::PX86.PS2Emulator.EE.EE.PollingLoopCarriesGprState(new System.ReadOnlySpan<uint>(words, end - start + 1), branch - start);
            }

            // Routine words of the through-call polling loops this scan marked.
            private static readonly System.Collections.Generic.List<int> pollCalleeIndices = new();

            // What a routine called from a polling loop does to the GPRs: read before it
            // writes them (on any path), writes (any path), and defines on every path. Words:
            // every instruction a path through it executes.
            private sealed class PollCallee
            {
                internal uint ReadFirst, Written, Defined;
                internal readonly System.Collections.Generic.List<int> Words = new();
            }

            private const int PollCalleeLimit = 48, PollCalleePaths = 16;

            // The GPR reads and writes of one instruction a polling loop may contain, from its
            // word: false for anything else. constant: its write is the same value every time
            // (LUI). JAL and JR are the caller's and the routine's own business.
            private static bool PollRegisterUse(uint word, out uint reads, out uint writes, out bool constant)
            {
                uint rs = 1u << (int)((word >> 21) & 31);
                uint rt = 1u << (int)((word >> 16) & 31);
                uint rd = 1u << (int)((word >> 11) & 31);
                reads = writes = 0;
                constant = false;
                if (word == 0)
                    return true;
                switch (word >> 26)
                {
                    case 0:
                        switch (word & 63)
                        {
                            case 0x0F: return true;                                   // SYNC
                            case 0x00: case 0x02: case 0x03:                          // SLL/SRL/SRA
                            case 0x38: case 0x3A: case 0x3B: case 0x3C: case 0x3E: case 0x3F: // DSLL/DSRL/DSRA(32)
                                reads = rt; writes = rd; return true;
                            case 0x21: case 0x23: case 0x2D: case 0x2F:               // ADDU/SUBU/DADDU/DSUBU
                            case 0x24: case 0x25: case 0x26: case 0x27:               // AND/OR/XOR/NOR
                            case 0x2A: case 0x2B:                                     // SLT/SLTU
                                reads = rs | rt; writes = rd; return true;
                            default: return false;
                        }
                    case 0x0F: writes = rt; constant = true; return true;               // LUI
                    case 0x09: case 0x19:                                               // ADDIU/DADDIU
                    case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E:              // SLTI/SLTIU/ANDI/ORI/XORI
                    case 0x1E: case 0x20: case 0x21: case 0x23: case 0x24: case 0x25: case 0x27: case 0x37: // loads
                        reads = rs; writes = rt; return true;
                    case 0x1A: case 0x1B: case 0x22: case 0x26:                         // LDL/LDR/LWL/LWR merge old Rt
                        reads = rs | rt; writes = rt; return true;
                    case 0x04: case 0x05: case 0x14: case 0x15:                         // BEQ/BNE(L)
                        reads = rs | rt; return true;
                    case 0x06: case 0x07: case 0x16: case 0x17:                         // BLEZ/BGTZ(L)
                        reads = rs; return true;
                    case 0x01:
                        if ((word & 0x00100000) != 0) return false;                      // link writes RA
                        reads = rs; return true;
                    case 0x10: case 0x11: case 0x12:
                        return ((word >> 21) & 31) == 8;                                 // coprocessor condition branch
                    case 0x2F: case 0x33:                                               // CACHE/PREF
                        reads = rs; return true;
                    default: return false;
                }
            }

            private static bool IsLikelyBranchWord(uint word)
            {
                uint op = word >> 26;
                return (op >= 0x14 && op <= 0x17) ||
                       (op == 1 && ((word >> 16) & 2) != 0) ||
                       (op >= 0x10 && op <= 0x12 && ((word >> 21) & 31) == 8 && ((word >> 16) & 2) != 0);
            }

            private static bool IsConditionalBranchWord(uint word)
            {
                uint op = word >> 26;
                return (op >= 0x04 && op <= 0x07) || (op >= 0x14 && op <= 0x17) ||
                       (op == 1 && ((word >> 16) & 0x1C) == 0) ||
                       (op >= 0x10 && op <= 0x12 && ((word >> 21) & 31) == 8);
            }

            // A routine a polling loop calls is a pure leaf: every path from its entry runs
            // only what PollRegisterUse accepts (no store, no call, no system or coprocessor
            // operation), branches only forward inside it, and ends in JR RA. Each call then
            // repeats unchanged while memory holds still. Its register effects, for the loop's
            // iteration test.
            private static bool PollCalleeEffects(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int entry, out PollCallee callee)
            {
                callee = new PollCallee { Defined = uint.MaxValue };
                if ((uint)entry >= (uint)cache.Count)
                    return false;
                var seen = new System.Collections.Generic.HashSet<int>();
                var work = new System.Collections.Generic.Stack<(int At, uint Defined, uint ReadFirst)>();
                work.Push((entry, 1u, 0u));
                int paths = 0;
                while (work.Count != 0)
                {
                    if (++paths > PollCalleePaths)
                        return false;
                    (int at, uint defined, uint readFirst) = work.Pop();
                    for (int steps = 0; ; steps++)
                    {
                        if (steps > PollCalleeLimit || at < entry || at > entry + PollCalleeLimit ||
                            (uint)at >= (uint)cache.Count || !EnsureDecoded(ee, cache, at))
                            return false;
                        uint word = cache[at].u32;
                        if (seen.Add(at)) callee.Words.Add(at);
                        if ((word >> 26) == 0 && (word & 63) == 0x08)                  // JR
                        {
                            if (((word >> 21) & 31) != 31)
                                return false;
                            readFirst |= (1u << 31) & ~defined;
                            int slot = at + 1;
                            if ((uint)slot >= (uint)cache.Count || !EnsureDecoded(ee, cache, slot))
                                return false;
                            uint slotWord = cache[slot].u32;
                            if (IsConditionalBranchWord(slotWord) || !PollRegisterUse(slotWord, out uint sr, out uint sw, out _))
                                return false;
                            if (seen.Add(slot)) callee.Words.Add(slot);
                            readFirst |= sr & ~defined;
                            callee.Written |= sw & ~1u;
                            defined |= sw;
                            callee.ReadFirst |= readFirst;
                            callee.Defined &= defined;
                            break;
                        }
                        if (!PollRegisterUse(word, out uint reads, out uint writes, out _))
                            return false;
                        readFirst |= reads & ~defined;
                        callee.Written |= writes & ~1u;
                        defined |= writes;
                        if (!IsConditionalBranchWord(word))
                        {
                            at++;
                            continue;
                        }
                        int target = GetBranchTargetIndexForBlock(ref cache[at], at);
                        int delay = at + 1;
                        if (target <= delay || (uint)delay >= (uint)cache.Count || !EnsureDecoded(ee, cache, delay))
                            return false;
                        uint delayWord = cache[delay].u32;
                        if (IsConditionalBranchWord(delayWord) || ((delayWord >> 26) == 0 && (delayWord & 63) == 0x08) ||
                            !PollRegisterUse(delayWord, out uint dr, out uint dw, out _))
                            return false;
                        if (seen.Add(delay)) callee.Words.Add(delay);
                        uint takenRead = readFirst | (dr & ~defined);
                        uint takenDefined = defined | dw;
                        callee.Written |= dw & ~1u;
                        work.Push((target, takenDefined, takenRead));
                        if (IsLikelyBranchWord(word))
                            at = delay + 1;                                             // annulled on fall-through
                        else
                        {
                            readFirst = takenRead;
                            defined = takenDefined;
                            at = delay + 1;
                        }
                    }
                }
                return true;
            }

            // The loop's iteration as it repeats: from the back edge's delay slot (which runs
            // on every way round), then the head to the back edge, a call's delay slot before
            // the routine's effects. A register read before this iteration writes it, and
            // written by it with a value that can differ (not a constant: LUI, the RA a call
            // writes), is state carried between iterations: not a poll.
            private static bool PollIterationCarriesState(DecodedOps cache, int start, int branch, int delaySlot,
                System.Collections.Generic.Dictionary<int, PollCallee> calls)
            {
                uint defined = 1, readFirst = 0, written = 0;
                bool Step(uint word, bool annulled)
                {
                    if (!PollRegisterUse(word, out uint reads, out uint writes, out bool constant))
                        return false;
                    readFirst |= reads & ~defined;
                    if (!constant) written |= writes & ~1u;
                    if (!annulled) defined |= writes;
                    return true;
                }
                if (!Step(cache[delaySlot].u32, false))
                    return true;
                for (int i = start; i <= branch; i++)
                {
                    if (calls != null && calls.TryGetValue(i, out PollCallee callee))
                    {
                        if (!Step(cache[i + 1].u32, false))
                            return true;
                        defined |= 1u << 31;                                            // RA: the same return address each time
                        readFirst |= callee.ReadFirst & ~defined;
                        written |= callee.Written;
                        defined |= callee.Defined;
                        i++;
                        continue;
                    }
                    // A likely exit branch annuls its delay slot on the way round.
                    uint previous = i > start ? cache[i - 1].u32 : 0;
                    bool annulled = i - 1 != branch && i > start && IsConditionalBranchWord(previous) && IsLikelyBranchWord(previous);
                    if (!Step(cache[i].u32, annulled))
                        return true;
                }
                return (readFirst & written) != 0;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool CanEmitMiddleInstruction(X86InstructionSet instructionSet, ref R5900.ICacheEntry op)
            {
                if (!CanRetainDecoded(instructionSet, ref op))
                    return false;

                if (IsConditionalBranch(ref op) || IsControlFlowWithDelaySlot(ref op) || IsTerminalSystemControl(op.Index))
                    return false;

                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool CanRetainDecoded(X86InstructionSet instructionSet, ref R5900.ICacheEntry op)
            {
                if (_ops.HasBreakpoint(op.iIndex))
                    return false;

                if (op.Index == -2)
                    return op.MacroIndex >= 0;

                return CanJit(op.Index);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static X86BlockShape EmptyShape(int start)
            {
                X86BlockShape shape = AcquireWorkspace().Shape;
                shape.Reset();
                shape.MaxIndex = start - 1;
                shape.VerticalBranchIndex = start;
                return shape;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void ScanForwardTargetsFromRetainedRange(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int rangeStart, int rangeEnd, int sectionEnd, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, ReusableIntBuffer traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, ref int stopIndex, ref X86StopReason stopReason)
            {
                if (sectionEnd < rangeStart)
                    return;

                bool changed;
                int guard = 0;

                do
                {
                    changed = false;
                    int beforeCount = included.Count;
                    ReusableIntBuffer snapshot = AcquireWorkspace().IncludedSnapshot;
                    snapshot.Clear();
                    for (int i = 0; i < included.Count; i++)
                        snapshot.Add(included[i]);

                    for (int n = 0; n < snapshot.Count; n++)
                    {
                        int index = snapshot[n];
                        if (index < rangeStart || index > rangeEnd || (uint)index >= (uint)cache.Count)
                            continue;

                        if (!EnsureDecoded(ee, cache, index))
                            continue;

                        ref R5900.ICacheEntry op = ref cache[index];
                        if (!IsConditionalBranch(ref op))
                            continue;

                        int target = GetBranchTargetIndexForBlock(ref op, index);
                        if (target <= index + 1 || target > sectionEnd || (uint)target >= (uint)cache.Count)
                            continue;

                        if (IsExistingCompiledBlockHeadTarget(cache, target, blockStart) || included.Contains(target))
                            continue;

                        int oldCount = included.Count;
                        TraceRecordSkip(traceEvents, target);
                        ScanLinearSection(ee, cache, target, sectionEnd, sectionEnd - target + 1, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, false, blockStart, instructionSet, ref stopIndex, ref stopReason);
                        if (included.Count != oldCount)
                            changed = true;
                    }

                    guard++;
                    if (guard > 64)
                        break;

                    if (included.Count != beforeCount)
                        changed = true;
                }
                while (changed);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void AddPendingForwardTarget(ref ReusableIntBuffer pendingForwardTargets, int target, int minTarget, int hardEnd, int cacheLength)
            {
                if (target < minTarget || target > hardEnd || (uint)target >= (uint)cacheLength)
                    return;

                if (pendingForwardTargets == null)
                {
                    pendingForwardTargets = AcquireWorkspace().FallbackPendingTargets;
                    pendingForwardTargets.Clear();
                }

                int insert = 0;
                while (insert < pendingForwardTargets.Count && pendingForwardTargets[insert] < target)
                    insert++;

                if (insert < pendingForwardTargets.Count && pendingForwardTargets[insert] == target)
                    return;

                pendingForwardTargets.Insert(insert, target);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool TryPopNextPendingForwardTarget(ReusableIntBuffer pendingForwardTargets, IndexSet included, IndexSet scanned, int hardEnd, int cacheLength, ReusableIntBuffer traceEvents, out int target, int abandonReason = SkipReasonNone)
            {
                if (pendingForwardTargets != null)
                {
                    while (pendingForwardTargets.Count > 0)
                    {
                        int next = pendingForwardTargets[0];
                        pendingForwardTargets.RemoveAt(0);

                        if (next > hardEnd || (uint)next >= (uint)cacheLength)
                            continue;

                        if ((included != null && included.Contains(next)) || (scanned != null && scanned.Contains(next)))
                            continue;

                        TraceRecordSkip(traceEvents, next, abandonReason);
                        target = next;
                        return true;
                    }
                }

                target = 0;
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void CopyIndexMap(IndexMap source, IndexBuffer keys, IndexBuffer values)
            {
                keys.SetLength(source.Count);
                values.SetLength(source.Count);
                for (int i = 0; i < source.Count; i++)
                {
                    keys[i] = source.GetKeyAt(i);
                    values[i] = source.GetValueAt(i);
                }
                keys.SortWith(values);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void CopyTraceBuffer(ReusableIntBuffer source, IndexBuffer result)
            {
                result.SetLength(source.Count);
                for (int i = 0; i < source.Count; i++) result[i] = source[i];
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void BuildVerticalBranchOrder(IndexSet included, int branchIndex,
                int targetIndex, IndexBuffer ordered, ReusableIntBuffer temp)
            {
                ordered.SetLength(included.Count);
                int count = 0;
                AddOrderedIfIncluded(ordered, ref count, included, branchIndex);
                AddOrderedIfIncluded(ordered, ref count, included, branchIndex + 1);
                for (int i = targetIndex; i < branchIndex; i++)
                    AddOrderedIfIncluded(ordered, ref count, included, i);
                temp.Clear();
                for (int i = 0; i < included.Count; i++) temp.Add(included[i]);
                // Sort the temporary backing without allocating a new ordered array.
                temp.Sort();
                for (int i = 0; i < temp.Count; i++)
                    AddOrderedIfIncluded(ordered, ref count, included, temp[i]);
                if (count != ordered.Length)
                    throw new InvalidOperationException("EE JIT vertical block ordering lost entries.");
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void AddOrderedIfIncluded(IndexBuffer ordered, ref int count, IndexSet included, int index)
            {
                if (!included.Contains(index)) return;
                for (int i = 0; i < count; i++)
                    if (ordered[i] == index) return;
                ordered[count++] = index;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void SetStop(ref int stopIndex, ref X86StopReason stopReason, int index, X86StopReason reason)
            {
                if (stopIndex >= 0)
                    return;

                stopIndex = index;
                stopReason = reason;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordIndex(ReusableIntBuffer traceEvents, int index)
            {
                TraceRecordIndexDepth(traceEvents, index, 0);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordIndexDepth(ReusableIntBuffer traceEvents, int index, int depth)
            {
                if (traceEvents == null)
                    return;

                int encoded = EncodeTraceIndex(index, depth);
                int count = traceEvents.Count;
                if (count > 0 && traceEvents[count - 1] == encoded)
                    return;

                traceEvents.Add(encoded);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int EncodeTraceIndex(int index, int depth)
            {
                if (depth <= 0)
                    return index;
                if (depth > 127)
                    depth = 127;
                return (depth << 24) | (index & 0x00FFFFFF);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int TraceEventIndex(int encoded)
            {
                return encoded & 0x00FFFFFF;
            }

            // Abandon reasons carried alongside a skip marker so the trace says WHY the
            // scanner left a target instead of silently showing two consecutive skips.
            internal const int SkipReasonNone = 0;
            internal const int SkipReasonCacheEnd = 1;
            internal const int SkipReasonScanLimit = 2;
            internal const int SkipReasonPathJoin = 3;
            internal const int SkipReasonDecodeFailed = 4;
            // 8..11 mark where a walk ENDED rather than where it jumped, so a block that
            // simply drained its queue is distinguishable from one that hit a real rule.
            internal const int SkipReasonStopBase = 8;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordAbandon(ReusableIntBuffer traceEvents, int index, int reason)
            {
                if (traceEvents == null)
                    return;
                traceEvents.Add(~(index | (reason << 24)));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordStop(ReusableIntBuffer traceEvents, int index, int reason)
            {
                if (traceEvents == null)
                    return;
                traceEvents.Add(~(index | ((reason + SkipReasonStopBase) << 24)));
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordSkip(ReusableIntBuffer traceEvents, int target, int reason = SkipReasonNone)
            {
                if (traceEvents == null)
                    return;

                int marker = ~(target | (reason << 24));
                int count = traceEvents.Count;
                if (count > 0)
                {
                    int last = traceEvents[count - 1];
                    if (last == marker)
                        return;
                    if (last >= 0 && target == TraceEventIndex(last) + 1)
                        return;
                }

                traceEvents.Add(marker);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TrimTrailingTraceSkips(ReusableIntBuffer traceEvents)
            {
                if (traceEvents == null)
                    return;

                while (traceEvents.Count > 0 && traceEvents[traceEvents.Count - 1] < 0)
                    traceEvents.RemoveAt(traceEvents.Count - 1);
            }
        }
    }
}
