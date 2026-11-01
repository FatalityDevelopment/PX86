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
        internal static class X86BlockScanner
        {
            private const int MaxInlineJalDepth = 8;
            private const int WaitMaxLoopDistance = 12;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static X86BlockShape Build(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int start, int maxInstructions, X86InstructionSet instructionSet, bool traceEnabled)
            {
                int blockLimit = maxInstructions > 0 ? maxInstructions : DefaultLinearScanLimit;
                int setCapacity = blockLimit > 4 ? blockLimit : 4;
                int markMin = start - blockLimit - 2;
                int markMax = start + blockLimit + 2;

                IndexSet included = new IndexSet(setCapacity, markMin, markMax);
                IndexSet scanned = new IndexSet(setCapacity, markMin, markMax);
                IndexSet owned = new IndexSet(setCapacity, markMin, markMax);
                IndexSet inlineBranches = new IndexSet(4, markMin, markMax);
                IndexSet elidedAlwaysTakenBranches = new IndexSet(4, markMin, markMax);
                IndexSet registerJumpDelayExits = new IndexSet(4, markMin, markMax);
                IndexSet inlineReturnJumps = new IndexSet(4, markMin, markMax);
                IndexSet inlineReturnDelays = new IndexSet(4, markMin, markMax);
                IndexMap forcedNextByIndex = new IndexMap(4, markMin, markMax);
                IndexMap terminalControlTargetByDelay = new IndexMap(4, markMin, markMax);
                List<int> traceEvents = traceEnabled ? new List<int>(setCapacity) : null;

                int maxIndex = start - 1;
                bool isVerticalBranchBlock = false;
                int verticalBranchIndex = start;
                int verticalTargetIndex = -1;
                int stopIndex = -1;
                string stopReason = null;

                if ((uint)start < (uint)cache.Length && EnsureDecoded(ee, cache, xcache, start))
                {
                    ref ICacheEntry startOp = ref cache[start];
                    if (!CanRetainDecoded(instructionSet, ref startOp))
                        return EmptyShape(start);

                    if (IsConditionalBranch(ref startOp))
                    {
                        int startTarget = GetBranchTargetIndexForBlock(ref startOp, start);
                        if (startTarget < start && (uint)startTarget < (uint)cache.Length)
                        {
                            int delayIndex = start + 1;
                            int fallthrough = start + 2;
                            bool inlineDelay = CanInlineBranchDelaySlot(ee, cache, xcache, delayIndex, instructionSet);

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

                                ScanLinearSection(ee, cache, xcache, startTarget, start - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, false, start, instructionSet, ref stopIndex, ref stopReason);
                                TraceRecordIndex(traceEvents, start);
                                TraceRecordIndex(traceEvents, delayIndex);

                                bool targetBodyInline = included.Contains(startTarget);
                                if (targetBodyInline && alwaysTaken)
                                    ScanForwardTargetsFromRetainedRange(ee, cache, xcache, startTarget, start - 1, start + blockLimit - 1, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, start, instructionSet, ref stopIndex, ref stopReason);

                                if (targetBodyInline)
                                {
                                    isVerticalBranchBlock = true;
                                    verticalTargetIndex = startTarget;
                                    verticalBranchIndex = start;
                                    TryMarkPollingLoop(ee, cache, xcache, startTarget, start, delayIndex);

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
                                    ScanLinearSection(ee, cache, xcache, fallthrough, start + blockLimit - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, false, start, instructionSet, ref stopIndex, ref stopReason);
                                }
                            }
                            else
                            {
                                TraceRecordIndex(traceEvents, start);
                                if ((uint)delayIndex < (uint)cache.Length)
                                {
                                    EnsureDecoded(ee, cache, xcache, delayIndex);
                                    MarkScanned(cache, scanned, delayIndex);
                                    TraceRecordIndex(traceEvents, delayIndex);
                                }

                                MarkBounceWithDelaySlot(ee, cache, xcache, start);
                            }
                        }
                        else
                        {
                            ScanLinearSection(ee, cache, xcache, start, start + blockLimit - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, true, start, instructionSet, ref stopIndex, ref stopReason);
                        }
                    }
                    else
                    {
                        ScanLinearSection(ee, cache, xcache, start, start + blockLimit - 1, blockLimit, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, true, start, instructionSet, ref stopIndex, ref stopReason);
                    }
                }

                TrimTrailingTraceSkips(traceEvents);

                return new X86BlockShape
                {
                    MaxIndex = maxIndex,
                    OrderedIndices = isVerticalBranchBlock && verticalTargetIndex >= 0
                        ? BuildVerticalBranchOrder(included, start, verticalTargetIndex)
                        : included.ToArray(),
                    ScannedIndices = traceEnabled ? scanned.ToSortedArray() : Array.Empty<int>(),
                    TraceEvents = traceEvents != null ? traceEvents.ToArray() : Array.Empty<int>(),
                    OwnedIndices = owned.ToSortedArray(),
                    InlineBranches = inlineBranches,
                    ElidedAlwaysTakenBranches = elidedAlwaysTakenBranches,
                    RegisterJumpDelayExits = registerJumpDelayExits,
                    InlineReturnJumps = inlineReturnJumps,
                    InlineReturnDelays = inlineReturnDelays,
                    ForcedNextByIndex = forcedNextByIndex,
                    TerminalControlTargetByDelay = terminalControlTargetByDelay,
                    IsVerticalBranchBlock = isVerticalBranchBlock,
                    VerticalBranchIndex = verticalBranchIndex,
                    VerticalTargetIndex = verticalTargetIndex,
                    StopIndex = stopIndex,
                    StopReason = stopReason
                };
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void ScanLinearSection(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int sectionStart, int sectionEnd, int blockLimit, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, List<int> traceEvents, ref int maxIndex, bool allowImmediateJumpAtSectionStart, int blockStart, X86InstructionSet instructionSet, ref int stopIndex, ref string stopReason)
            {
                int cursor = sectionStart;
                int hardEnd = Math.Min(sectionEnd, sectionStart + blockLimit - 1);
                List<int> pendingForwardTargets = null;

                while (true)
                {
                    if ((uint)cursor >= (uint)cache.Length)
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, "cache end");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (cursor > hardEnd)
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, "scan limit");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (included.Contains(cursor))
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, "path join");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (!EnsureDecoded(ee, cache, xcache, cursor))
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, "decode failed");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    ref ICacheEntry op = ref cache[cursor];
                    MarkScanned(cache, scanned, cursor);
                    TraceRecordIndex(traceEvents, cursor);

                    if (!CanRetainDecoded(instructionSet, ref op))
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, "cannot jit");
                        MarkBounce(cache, xcache, cursor);
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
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
                            SetStop(ref stopIndex, ref stopReason, cursor, "branch targets delay slot");
                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                                continue;
                            break;
                        }

                        if (!CanInlineBranchDelaySlot(ee, cache, xcache, delayIndex, instructionSet))
                        {
                            if ((uint)delayIndex < (uint)cache.Length)
                            {
                                EnsureDecoded(ee, cache, xcache, delayIndex);
                                MarkScanned(cache, scanned, delayIndex);
                                TraceRecordIndex(traceEvents, delayIndex);
                            }

                            SetStop(ref stopIndex, ref stopReason, cursor, "delay slot cannot jit");
                            MarkBounceWithDelaySlot(ee, cache, xcache, cursor);
                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                                continue;
                            break;
                        }

                        bool alwaysTaken = IsAlwaysTakenConditionalBranch(ref op);
                        bool terminalUpTakenEdge = target <= cursor;
                        bool targetIsExistingBlockHead = IsExistingCompiledBlockHeadTarget(cache, target, blockStart);

                        MarkScanned(cache, scanned, delayIndex);
                        TraceRecordIndex(traceEvents, delayIndex);
                        included.Add(cursor);
                        included.Add(delayIndex);
                        owned.Add(cursor);
                        owned.Add(delayIndex);
                        inlineBranches.Add(cursor);
                        if (delayIndex > maxIndex) maxIndex = delayIndex;
                        if (terminalUpTakenEdge)
                            TryMarkPollingLoop(ee, cache, xcache, target, cursor, delayIndex);

                        if (!terminalUpTakenEdge && !targetIsExistingBlockHead)
                            AddPendingForwardTarget(ref pendingForwardTargets, target, delayIndex + 1, hardEnd, cache.Length);

                        if (alwaysTaken)
                        {
                            inlineBranches.Remove(cursor);
                            elidedAlwaysTakenBranches.Add(cursor);

                            if (!terminalUpTakenEdge && !targetIsExistingBlockHead && target > delayIndex && target <= hardEnd && (uint)target < (uint)cache.Length)
                            {
                                forcedNextByIndex.Set(delayIndex, target);
                                TraceRecordSkip(traceEvents, target);
                                cursor = target;
                                continue;
                            }

                            terminalControlTargetByDelay.Set(delayIndex, target);

                            if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                                continue;
                            SetStop(ref stopIndex, ref stopReason, cursor, "terminal branch");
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
                        bool targetIsExistingBlockHead = !directJal && IsExistingCompiledBlockHeadTarget(cache, target, blockStart);

                        bool inlineDelay = (uint)delayIndex < (uint)cache.Length && CanInlineBranchDelaySlot(ee, cache, xcache, delayIndex, instructionSet);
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

                            if (directJal &&
                                (uint)target < (uint)cache.Length &&
                                TryInlineFullJalCall(ee, cache, xcache, target, returnIndex, blockLimit, hardEnd, included, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, blockStart, instructionSet, 1))
                            {
                                forcedNextByIndex.Set(delayIndex, target);
                                cursor = returnIndex;
                                continue;
                            }

                            if (!directJal && !targetIsExistingBlockHead && target > delayIndex && target <= hardEnd && (uint)target < (uint)cache.Length)
                            {
                                forcedNextByIndex.Set(delayIndex, target);
                                TraceRecordSkip(traceEvents, target);
                                cursor = target;
                                continue;
                            }

                            terminalControlTargetByDelay.Set(delayIndex, target);
                        }
                        else
                        {
                            if ((uint)delayIndex < (uint)cache.Length)
                            {
                                EnsureDecoded(ee, cache, xcache, delayIndex);
                                MarkScanned(cache, scanned, delayIndex);
                                TraceRecordIndex(traceEvents, delayIndex);
                            }

                            SetStop(ref stopIndex, ref stopReason, cursor, "delay slot cannot jit");
                            MarkBounceWithDelaySlot(ee, cache, xcache, cursor);
                        }

                        SetStop(ref stopIndex, ref stopReason, cursor, directJal ? "terminal jal" : "terminal jump");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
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
                        SetStop(ref stopIndex, ref stopReason, cursor, "terminal system");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (IsRegisterJump(ref op))
                    {
                        int delayIndex = cursor + 1;
                        if ((uint)delayIndex < (uint)cache.Length && CanInlineBranchDelaySlot(ee, cache, xcache, delayIndex, instructionSet))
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
                            if ((uint)delayIndex < (uint)cache.Length)
                            {
                                EnsureDecoded(ee, cache, xcache, delayIndex);
                                MarkScanned(cache, scanned, delayIndex);
                                TraceRecordIndex(traceEvents, delayIndex);
                            }

                            SetStop(ref stopIndex, ref stopReason, cursor, "delay slot cannot jit");
                            MarkBounceWithDelaySlot(ee, cache, xcache, cursor);
                        }

                        SetStop(ref stopIndex, ref stopReason, cursor, "terminal register jump");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    if (IsControlFlowWithDelaySlot(ref op) || IsTerminalSystemControl(op.Index) || !CanEmitMiddleInstruction(instructionSet, ref op))
                    {
                        SetStop(ref stopIndex, ref stopReason, cursor, "not retained");
                        if (TryPopNextPendingForwardTarget(pendingForwardTargets, included, scanned, hardEnd, cache.Length, traceEvents, out cursor))
                            continue;
                        break;
                    }

                    included.Add(cursor);
                    owned.Add(cursor);
                    if (cursor > maxIndex) maxIndex = cursor;
                    cursor++;
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool TryInlineFullJalCall(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int target, int returnIndex, int blockLimit, int hardEnd, IndexSet blockIncluded, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, List<int> traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, int inlineDepth)
            {
                int callMin = target - blockLimit - 2;
                int callMax = target + blockLimit + 2;
                IndexSet inlineCallStack = new IndexSet(MaxInlineJalDepth + 1, callMin, callMax);
                return TryInlineFullJalCall(ee, cache, xcache, target, returnIndex, blockLimit, hardEnd, blockIncluded, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, blockStart, instructionSet, inlineDepth, inlineCallStack);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool TryInlineFullJalCall(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int target, int returnIndex, int blockLimit, int hardEnd, IndexSet blockIncluded, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, List<int> traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, int inlineDepth, IndexSet inlineCallStack)
            {
                // A callee body may be emitted only once per block. The block-global
                // included set must be consulted in addition to the enclosing inline
                // body's local set: a callee already inlined from another call site
                // shares one emitted copy, and per-index return maps (forcedNext of
                // its jr-ra delay) would be overwritten by a second inline, sending
                // the first call site's return to the wrong continuation.
                if (inlineDepth > MaxInlineJalDepth || included.Contains(target) ||
                    (blockIncluded != included && blockIncluded.Contains(target)) ||
                    inlineCallStack.Contains(target))
                    return false;

                inlineCallStack.Add(target);
                bool result = InlineFullJalCallBody(ee, cache, xcache, target, returnIndex, blockLimit, hardEnd, blockIncluded, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, blockStart, instructionSet, inlineDepth, inlineCallStack);
                inlineCallStack.Remove(target);
                return result;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool InlineFullJalCallBody(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int target, int returnIndex, int blockLimit, int hardEnd, IndexSet blockIncluded, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, List<int> traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, int inlineDepth, IndexSet inlineCallStack)
            {
                int localLimit = blockLimit > 4 ? blockLimit : 4;
                int localHardEnd = Math.Min(cache.Length - 1, target + localLimit - 1);
                int markMin = target - localLimit - 2;
                int markMax = target + localLimit + 2;
                IndexSet localIncluded = new IndexSet(localLimit, markMin, markMax);
                IndexSet localScanned = new IndexSet(localLimit, markMin, markMax);
                IndexSet localOwned = new IndexSet(localLimit, markMin, markMax);
                IndexSet localInlineBranches = new IndexSet(4, markMin, markMax);
                IndexSet localElidedAlwaysTakenBranches = new IndexSet(4, markMin, markMax);
                IndexSet localRegisterJumpDelayExits = new IndexSet(4, markMin, markMax);
                IndexSet localInlineReturnJumps = new IndexSet(4, markMin, markMax);
                IndexSet localInlineReturnDelays = new IndexSet(4, markMin, markMax);
                IndexMap localForcedNextByIndex = new IndexMap(4, markMin, markMax);
                IndexMap localTerminalControlTargetByDelay = new IndexMap(4, markMin, markMax);
                List<int> localTraceEvents = traceEvents != null ? new List<int>(localLimit) : null;
                List<int> pendingForwardTargets = null;

                int cursor = target;
                int localMaxIndex = target - 1;

                while (true)
                {
                    if ((uint)cursor >= (uint)cache.Length || cursor > localHardEnd)
                        return false;

                    // Reject overlap with anything already retained anywhere in the
                    // block (or by an enclosing inline body): each index is emitted
                    // once, so a second shape over the same index corrupts its
                    // control maps.
                    if (localIncluded.Contains(cursor) || included.Contains(cursor) ||
                        (blockIncluded != included && blockIncluded.Contains(cursor)))
                        return false;

                    if (!EnsureDecoded(ee, cache, xcache, cursor))
                        return false;

                    ref ICacheEntry op = ref cache[cursor];
                    MarkScanned(cache, localScanned, cursor);
                    TraceRecordIndexDepth(localTraceEvents, cursor, inlineDepth);

                    if (!CanRetainDecoded(instructionSet, ref op))
                        return false;

                    if (IsConditionalBranch(ref op))
                    {
                        int branchTarget = GetBranchTargetIndexForBlock(ref op, cursor);
                        if (branchTarget <= cursor + 1)
                            return false;

                        int delayIndex = cursor + 1;
                        int fallthrough = cursor + 2;
                        if ((uint)delayIndex >= (uint)cache.Length || !CanInlineBranchDelaySlot(ee, cache, xcache, delayIndex, instructionSet))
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
                        bool targetIsExistingBlockHead = IsExistingCompiledBlockHeadTarget(cache, branchTarget, blockStart);
                        if (!targetIsExistingBlockHead)
                            AddPendingForwardTarget(ref pendingForwardTargets, branchTarget, delayIndex + 1, localHardEnd, cache.Length);

                        if (alwaysTaken)
                        {
                            localInlineBranches.Remove(cursor);
                            localElidedAlwaysTakenBranches.Add(cursor);
                            localForcedNextByIndex.Set(delayIndex, branchTarget);
                            if (!targetIsExistingBlockHead && branchTarget > delayIndex && branchTarget <= localHardEnd && (uint)branchTarget < (uint)cache.Length)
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

                        if ((uint)delayIndex >= (uint)cache.Length || !CanInlineBranchDelaySlot(ee, cache, xcache, delayIndex, instructionSet))
                            return false;

                        MarkScanned(cache, localScanned, delayIndex);
                        TraceRecordIndexDepth(localTraceEvents, delayIndex, inlineDepth);
                        localIncluded.Add(cursor);
                        localIncluded.Add(delayIndex);
                        localOwned.Add(cursor);
                        localOwned.Add(delayIndex);
                        localElidedAlwaysTakenBranches.Add(cursor);
                        if (delayIndex > localMaxIndex) localMaxIndex = delayIndex;

                        if (!TryInlineFullJalCall(ee, cache, xcache, nestedTarget, nestedReturnIndex, blockLimit, localHardEnd, blockIncluded, localIncluded, localScanned, localOwned, localInlineBranches, localElidedAlwaysTakenBranches, localRegisterJumpDelayExits, localInlineReturnJumps, localInlineReturnDelays, localForcedNextByIndex, localTerminalControlTargetByDelay, localTraceEvents, ref localMaxIndex, blockStart, instructionSet, inlineDepth + 1, inlineCallStack))
                            return false;

                        localForcedNextByIndex.Set(delayIndex, nestedTarget);
                        cursor = nestedReturnIndex;
                        continue;
                    }

                    if (IsImmediateJumpBlockHead(ref op) || IsTerminalSystemControl(op.Index))
                        return false;

                    if (IsRegisterJump(ref op))
                    {
                        if (!IsJrRa(ref op))
                            return false;

                        int delayIndex = cursor + 1;
                        if ((uint)delayIndex >= (uint)cache.Length || !CanInlineBranchDelaySlot(ee, cache, xcache, delayIndex, instructionSet))
                            return false;

                        MarkScanned(cache, localScanned, delayIndex);
                        TraceRecordIndexDepth(localTraceEvents, delayIndex, inlineDepth);
                        localInlineReturnJumps.Add(cursor);
                        // The jr-ra emits no jump but is still owned control: a write
                        // over it must invalidate this block (ownership rule).
                        localOwned.Add(cursor);
                        localIncluded.Add(delayIndex);
                        localOwned.Add(delayIndex);
                        localInlineReturnDelays.Add(delayIndex);
                        localForcedNextByIndex.Set(delayIndex, returnIndex);
                        if (delayIndex > localMaxIndex) localMaxIndex = delayIndex;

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
            private static bool IsJrRa(ref ICacheEntry op)
            {
                return op.Index == global::PX86.R3000A.OpIndexes.ASM_JR && (op.Rs & 31) == 31;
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

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool CanInlineBranchDelaySlot(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int delayIndex, X86InstructionSet instructionSet)
            {
                if ((uint)delayIndex >= (uint)cache.Length || !EnsureDecoded(ee, cache, xcache, delayIndex))
                    return false;

                ref ICacheEntry delay = ref cache[delayIndex];
                if (!CanRetainDecoded(instructionSet, ref delay))
                    return false;

                if (IsConditionalBranch(ref delay) || IsControlFlowWithDelaySlot(ref delay))
                    return true; // Retain the slot so native emission raises RI.

                if (IsTerminalSystemControl(delay.Index))
                    return true;

                return CanEmitMiddleInstruction(instructionSet, ref delay);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void MarkScanned(ICacheEntry[] cache, IndexSet scanned, int index)
            {
                scanned.Add(index);

                if (cache == null || (uint)index >= (uint)cache.Length)
                    return;
                
                cache[index].isPolling = false;
                cache[index].pollStart = 0;
                cache[index].pollEnd = 0;
                
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TryMarkPollingLoop(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int targetIndex, int branchIndex, int delayIndex)
            {
                if (ee == null || cache == null ||
                    (uint)targetIndex >= (uint)cache.Length ||
                    (uint)branchIndex >= (uint)cache.Length ||
                    (uint)delayIndex >= (uint)cache.Length)
                    return;

                if (targetIndex >= branchIndex)
                    return;

                int distance = branchIndex - targetIndex;
                if (distance <= 0 || distance > WaitMaxLoopDistance)
                    return;

                for (int i = targetIndex; i <= delayIndex; i++)
                {
                    if (!EnsureDecoded(ee, cache, xcache, i))
                        return;

                    if (i == branchIndex)
                        continue;

                    ref ICacheEntry e = ref cache[i];
                    if (e.u32 == 0)
                        continue;

                    switch (e.Index)
                    {
                        case global::PX86.R3000A.OpIndexes.ASM_LB:
                        case global::PX86.R3000A.OpIndexes.ASM_LBU:
                        case global::PX86.R3000A.OpIndexes.ASM_LH:
                        case global::PX86.R3000A.OpIndexes.ASM_LHU:
                        case global::PX86.R3000A.OpIndexes.ASM_LW:
                        case global::PX86.R3000A.OpIndexes.ASM_AND:
                        case global::PX86.R3000A.OpIndexes.ASM_ANDI:
                        case global::PX86.R3000A.OpIndexes.ASM_OR:
                        case global::PX86.R3000A.OpIndexes.ASM_ORI:
                        case global::PX86.R3000A.OpIndexes.ASM_XOR:
                        case global::PX86.R3000A.OpIndexes.ASM_XORI:
                        case global::PX86.R3000A.OpIndexes.ASM_NOR:
                        case global::PX86.R3000A.OpIndexes.ASM_SLT:
                        case global::PX86.R3000A.OpIndexes.ASM_SLTI:
                        case global::PX86.R3000A.OpIndexes.ASM_SLTU:
                        case global::PX86.R3000A.OpIndexes.ASM_SLTIU:
                        case global::PX86.R3000A.OpIndexes.ASM_CACHE:
                            break;

                        default:
                            return;
                    }
                }

                for (int i = targetIndex; i <= delayIndex; i++)
                {
                    cache[i].isPolling = true;
                    cache[i].pollStart = targetIndex;
                    cache[i].pollEnd = delayIndex;
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool CanEmitMiddleInstruction(X86InstructionSet instructionSet, ref ICacheEntry op)
            {
                if (!CanRetainDecoded(instructionSet, ref op))
                    return false;

                if (IsConditionalBranch(ref op) || IsControlFlowWithDelaySlot(ref op) || IsTerminalSystemControl(op.Index))
                    return false;

                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool CanRetainDecoded(X86InstructionSet instructionSet, ref ICacheEntry op)
            {
                return CanJitDecoded(instructionSet, ref op);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static X86BlockShape EmptyShape(int start)
            {
                return new X86BlockShape
                {
                    MaxIndex = start - 1,
                    OrderedIndices = Array.Empty<int>(),
                    ScannedIndices = Array.Empty<int>(),
                    TraceEvents = Array.Empty<int>(),
                    OwnedIndices = Array.Empty<int>(),
                    InlineBranches = new IndexSet(1, start - 1, start + 1),
                    ElidedAlwaysTakenBranches = new IndexSet(1, start - 1, start + 1),
                    RegisterJumpDelayExits = new IndexSet(1, start - 1, start + 1),
                    InlineReturnJumps = new IndexSet(1, start - 1, start + 1),
                    InlineReturnDelays = new IndexSet(1, start - 1, start + 1),
                    ForcedNextByIndex = new IndexMap(1, start - 1, start + 1),
                    TerminalControlTargetByDelay = new IndexMap(1, start - 1, start + 1),
                    IsVerticalBranchBlock = false,
                    VerticalBranchIndex = start,
                    VerticalTargetIndex = -1
                };
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void ScanForwardTargetsFromRetainedRange(PX86.PS2Emulator.IOP.IOP ee, ICacheEntry[] cache, XCacheEntry[] xcache, int rangeStart, int rangeEnd, int sectionEnd, IndexSet included, IndexSet scanned, IndexSet owned, IndexSet inlineBranches, IndexSet elidedAlwaysTakenBranches, IndexSet registerJumpDelayExits, IndexSet inlineReturnJumps, IndexSet inlineReturnDelays, IndexMap forcedNextByIndex, IndexMap terminalControlTargetByDelay, List<int> traceEvents, ref int maxIndex, int blockStart, X86InstructionSet instructionSet, ref int stopIndex, ref string stopReason)
            {
                if (sectionEnd < rangeStart)
                    return;

                bool changed;
                int guard = 0;

                do
                {
                    changed = false;
                    int beforeCount = included.Count;
                    int[] snapshot = included.ToArray();

                    for (int n = 0; n < snapshot.Length; n++)
                    {
                        int index = snapshot[n];
                        if (index < rangeStart || index > rangeEnd || (uint)index >= (uint)cache.Length)
                            continue;

                        if (!EnsureDecoded(ee, cache, xcache, index))
                            continue;

                        ref ICacheEntry op = ref cache[index];
                        if (!IsConditionalBranch(ref op))
                            continue;

                        int target = GetBranchTargetIndexForBlock(ref op, index);
                        if (target <= index + 1 || target > sectionEnd || (uint)target >= (uint)cache.Length)
                            continue;

                        if (IsExistingCompiledBlockHeadTarget(cache, target, blockStart) || included.Contains(target))
                            continue;

                        int oldCount = included.Count;
                        TraceRecordSkip(traceEvents, target);
                        ScanLinearSection(ee, cache, xcache, target, sectionEnd, sectionEnd - target + 1, included, scanned, owned, inlineBranches, elidedAlwaysTakenBranches, registerJumpDelayExits, inlineReturnJumps, inlineReturnDelays, forcedNextByIndex, terminalControlTargetByDelay, traceEvents, ref maxIndex, false, blockStart, instructionSet, ref stopIndex, ref stopReason);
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
            private static void AddPendingForwardTarget(ref List<int> pendingForwardTargets, int target, int minTarget, int hardEnd, int cacheLength)
            {
                if (target < minTarget || target > hardEnd || (uint)target >= (uint)cacheLength)
                    return;

                if (pendingForwardTargets == null)
                    pendingForwardTargets = new List<int>(4);

                int insert = 0;
                while (insert < pendingForwardTargets.Count && pendingForwardTargets[insert] < target)
                    insert++;

                if (insert < pendingForwardTargets.Count && pendingForwardTargets[insert] == target)
                    return;

                pendingForwardTargets.Insert(insert, target);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static bool TryPopNextPendingForwardTarget(List<int> pendingForwardTargets, IndexSet included, IndexSet scanned, int hardEnd, int cacheLength, List<int> traceEvents, out int target)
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

                        TraceRecordSkip(traceEvents, next);
                        target = next;
                        return true;
                    }
                }

                target = 0;
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int[] BuildVerticalBranchOrder(IndexSet included, int branchIndex, int targetIndex)
            {
                List<int> ordered = new List<int>(included.Count);
                IndexSet orderedSet = new IndexSet(included.Count, targetIndex, branchIndex + included.Count + 2);

                AddOrderedIfIncluded(ordered, orderedSet, included, branchIndex);
                AddOrderedIfIncluded(ordered, orderedSet, included, branchIndex + 1);

                for (int i = targetIndex; i < branchIndex; i++)
                    AddOrderedIfIncluded(ordered, orderedSet, included, i);

                int[] rest = included.ToSortedArray();
                for (int i = 0; i < rest.Length; i++)
                    AddOrderedIfIncluded(ordered, orderedSet, included, rest[i]);

                return ordered.ToArray();
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void AddOrderedIfIncluded(List<int> ordered, IndexSet orderedSet, IndexSet included, int index)
            {
                if (included.Contains(index) && orderedSet.Add(index))
                    ordered.Add(index);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void SetStop(ref int stopIndex, ref string stopReason, int index, string reason)
            {
                if (stopIndex >= 0)
                    return;

                stopIndex = index;
                stopReason = reason;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordIndex(List<int> traceEvents, int index)
            {
                TraceRecordIndexDepth(traceEvents, index, 0);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordIndexDepth(List<int> traceEvents, int index, int depth)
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

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void TraceRecordSkip(List<int> traceEvents, int target)
            {
                if (traceEvents == null)
                    return;

                int marker = ~target;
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
            private static void TrimTrailingTraceSkips(List<int> traceEvents)
            {
                if (traceEvents == null)
                    return;

                while (traceEvents.Count > 0 && traceEvents[traceEvents.Count - 1] < 0)
                    traceEvents.RemoveAt(traceEvents.Count - 1);
            }
        }
    }
}
