#nullable disable
using System;
using System.Collections.Generic;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // Walks the guest code from a block head and decides what the block retains: straight
        // runs, conditional branches with their forward targets, jumps it can follow, and called
        // routines emitted once and entered by a native CALL. Every retained instruction gets a
        // node: the mode it runs in and the body (main, or an inlined routine) it belongs to.
        internal static class X86BlockScanner
        {
            private const int MaxInlineJalDepth = 8;
            private const int WaitMaxLoopDistance = 12;

            private struct InlineBody
            {
                internal int Head;
                internal uint EntryMode;
                // The mode every return leaves in, or NoReturn.
                internal uint ExitMode;
                internal bool Complete;
            }

            private const uint NoReturn = uint.MaxValue;

            private sealed class PendingTargets
            {
                internal readonly List<int> Indices = new List<int>(64);
                internal readonly List<uint> Modes = new List<uint>(64);

                internal void Clear() { Indices.Clear(); Modes.Clear(); }

                internal void Add(int target, uint mode)
                {
                    int at = 0;
                    while (at < Indices.Count && Indices[at] < target) at++;
                    if (at < Indices.Count && Indices[at] == target) return;
                    Indices.Insert(at, target);
                    Modes.Insert(at, mode);
                }

                // The lowest queued target nothing has retained yet.
                internal bool TryPop(out int target, out uint mode)
                {
                    while (Indices.Count != 0)
                    {
                        target = Indices[0];
                        mode = Modes[0];
                        Indices.RemoveAt(0);
                        Modes.RemoveAt(0);
                        if (!included.Contains(target)) return true;
                    }
                    target = 0;
                    mode = 0;
                    return false;
                }
            }

            private static readonly X86BlockShape shape = new X86BlockShape();
            private static readonly IndexSet included = new IndexSet(4);
            private static readonly IndexSet inlineBranches = new IndexSet(4);
            private static readonly IndexSet elidedAlwaysTakenBranches = new IndexSet(4);
            private static readonly IndexSet registerJumpDelayExits = new IndexSet(4);
            private static readonly IndexSet inlineReturnJumps = new IndexSet(4);
            private static readonly IndexSet inlineReturnDelays = new IndexSet(4);
            private static readonly IndexSet literals = new IndexSet(4);
            private static readonly IndexSet owned = new IndexSet(4);
            private static readonly IndexMap forcedNextByIndex = new IndexMap(4);
            private static readonly PendingTargets[] pendingForwardTargets = NewPendingTargets();
            private static readonly List<InlineBody> bodies = new List<InlineBody>();
            private static int blockStart, instructionLimit;
            private static bool needsModeGuard;

            private static PendingTargets[] NewPendingTargets()
            {
                PendingTargets[] result = new PendingTargets[MaxInlineJalDepth + 1];
                for (int i = 0; i < result.Length; i++) result[i] = new PendingTargets();
                return result;
            }

            internal static int NodeOf(uint mode, int body) => (int)(mode & ModeFlags) | body << 8;

            public static X86BlockShape Build(int start, uint mode, int maxInstructions)
            {
                shape.Reset();
                included.Reset(4, 0, 0);
                inlineBranches.Reset(4, 0, 0);
                elidedAlwaysTakenBranches.Reset(4, 0, 0);
                registerJumpDelayExits.Reset(4, 0, 0);
                inlineReturnJumps.Reset(4, 0, 0);
                inlineReturnDelays.Reset(4, 0, 0);
                literals.Reset(4, 0, 0);
                owned.Reset(4, 0, 0);
                forcedNextByIndex.Reset(4, 0, 0);
                bodies.Clear();
                bodies.Add(default);
                blockStart = start;
                instructionLimit = maxInstructions;
                needsModeGuard = false;

                ScanLinearSection(start, start + maxInstructions - 1, mode, 0, 0, out _);

                // Main body first, then each inlined routine, in the order the walk retained them.
                for (int body = 0; body < bodies.Count; body++)
                {
                    if (body != 0)
                    {
                        shape.InlineBodyHeads.SetLength(body);
                        shape.InlineBodyHeads[body - 1] = bodies[body].Head;
                    }
                    for (int i = 0; i < included.Count; i++)
                    {
                        shape.Nodes.TryGetValue(included[i], out int node);
                        if (node >> 8 != body) continue;
                        int at = shape.OrderedIndices.Length;
                        shape.OrderedIndices.SetLength(at + 1);
                        shape.OrderedIndices[at] = included[i];
                        if (included[i] > shape.MaxIndex) shape.MaxIndex = included[i];
                    }
                }
                shape.OwnedIndices.CopyFrom(owned, true);
                shape.LiteralIndices.CopyFrom(literals, true);
                shape.InlineBranches.CopyFrom(inlineBranches, true);
                shape.ElidedAlwaysTakenBranches.CopyFrom(elidedAlwaysTakenBranches, true);
                shape.RegisterJumpDelayExits.CopyFrom(registerJumpDelayExits, true);
                shape.InlineReturnJumps.CopyFrom(inlineReturnJumps, true);
                shape.InlineReturnDelays.CopyFrom(inlineReturnDelays, true);
                shape.ForcedNextKeys.SetLength(forcedNextByIndex.Count);
                shape.ForcedNextValues.SetLength(forcedNextByIndex.Count);
                for (int i = 0; i < forcedNextByIndex.Count; i++)
                {
                    shape.ForcedNextKeys[i] = forcedNextByIndex.GetKeyAt(i);
                    shape.ForcedNextValues[i] = forcedNextByIndex.GetValueAt(i);
                }
                shape.ForcedNextKeys.SortWith(shape.ForcedNextValues);
                // Until a program turns address translation on, code has one place and one mode.
                shape.NeedsModeGuard = needsModeGuard || _paged || (MapsPages || _region != TLB.REGION_MAIN_RAM) && LeavesPage(start);
                shape.ModeMask = _sh4.tlb.Translating ? DependsOnMode() : uint.MaxValue;
                return shape;
            }

            // User mode matters to privileged instructions, FD, SZ and PR to the FPU's; where the
            // code is (the base address and ModePaged), to all. A block that writes SR or FPSCR
            // compares the whole mode itself.
            private static uint DependsOnMode()
            {
                uint mask = ~(ModeUser | ModeFD | ModeSZ | ModePR);
                for (int i = 0; i < owned.Count; i++)
                {
                    ref ISA.ICacheEntry op = ref _icache[owned[i]];
                    if (op.Index == UndefinedOpcode) continue;
                    if (op.Index is ISA.OpIndexes.ASM_LDC or ISA.OpIndexes.ASM_LDC_L or ISA.OpIndexes.ASM_LDS or ISA.OpIndexes.ASM_LDS_L or ISA.OpIndexes.ASM_RTE)
                        return uint.MaxValue;
                    if ((OpcodeFlags[op.Index] & OpPrivileged) != 0) mask |= ModeUser;
                    if ((OpcodeFlags[op.Index] & OpFpu) != 0 || op.Index is ISA.OpIndexes.ASM_STS or ISA.OpIndexes.ASM_STS_L) mask |= ModeFD | ModeSZ | ModePR;
                }
                return mask;
            }

            // Inside one 4 KB page a block means the same mapped or not; anything it knows of
            // another page holds only where it was compiled for.
            private static bool LeavesPage(int start)
            {
                bool Other(int index) => index >= 0 && (index ^ start) >> 11 != 0;
                for (int i = 0; i < owned.Count; i++)
                {
                    int index = owned[i];
                    ref ISA.ICacheEntry op = ref _icache[index];
                    if (Other(index) || Other(index + 1) || Other(op.bTarget) || Other(op.iTarget) ||
                        op.Index != UndefinedOpcode && TryGetLiteralOffset(ref op, index, out int offset, out _) && Other(offset >> 1))
                        return true;
                }
                return false;
            }

            private static void Retain(int index, uint mode, int body)
            {
                included.Add(index);
                shape.Nodes.Set(index, NodeOf(mode, body));
                Own(index);
            }

            // Instructions the block's code stands for: the retained ones and the delay slots
            // their branches emit (a slot something also jumps to is retained on its own).
            private static void Own(int index)
            {
                owned.Add(index);
                ref ISA.ICacheEntry op = ref _icache[index];
                // The mode bits, PC-relative constants and links make a block specific to its mode.
                if (op.Index != UndefinedOpcode && (OpcodeFlags[op.Index] & (OpFpu | OpPrivileged)) != 0 || op.Index == ISA.OpIndexes.ASM_MOVA ||
                    op.Index is ISA.OpIndexes.ASM_LDS or ISA.OpIndexes.ASM_LDS_L or ISA.OpIndexes.ASM_STS or ISA.OpIndexes.ASM_STS_L ||
                    op.Index is ISA.OpIndexes.ASM_BSR or ISA.OpIndexes.ASM_JSR or ISA.OpIndexes.ASM_BSRF or ISA.OpIndexes.ASM_BRAF)
                    needsModeGuard = true;
                if (TryGetPageLiteral(ref op, index, out int offset, out int bytes) && IsConstantLiteral(offset, bytes))
                    for (int k = 0; k < bytes; k += 2)
                        literals.Add((offset + k) / 2);
            }

            // Walks one body from start. Conditional branches fall through and queue their
            // forward target; a path ends at a join, a limit, an instruction without a native
            // form, or a jump out, and the next queued target resumes the walk. exitMode is the
            // mode the body's returns leave in (inlined routines).
            private static void ScanLinearSection(int start, int hardEnd, uint entryMode, int body, int depth, out uint exitMode)
            {
                PendingTargets pending = pendingForwardTargets[depth];
                pending.Clear();
                exitMode = NoReturn;
                int cursor = start;
                uint mode = entryMode;
                // Guests holding a literal-pool value on this straight path: call targets.
                Span<uint> literalValue = stackalloc uint[16];
                uint literalMask = 0;

                while (true)
                {
                    if (cursor > hardEnd || OutsidePage(cursor) || included.Count >= instructionLimit || included.Contains(cursor) ||
                        !EnsureDecoded(cursor) || !_icache[cursor].canJIT || !LiteralInRegion(cursor))
                        goto NextPath;

                    ref ISA.ICacheEntry op = ref _icache[cursor];
                    // It raises in this mode: the path ends in the exception.
                    if (ModeFault(ref op, mode, inSlot: false) != 0 || op.Index is ISA.OpIndexes.ASM_TRAPA or ISA.OpIndexes.ASM_SLEEP)
                    {
                        Retain(cursor, mode, body);
                        needsModeGuard = true;
                        goto NextPath;
                    }
                    if (!IsControlFlow(ref op))
                    {
                        Retain(cursor, mode, body);
                        mode = ModeAfter(ref op, mode);
                        GetRegisterUse(ref op, out _, out uint writes);
                        literalMask &= ~writes;
                        if (op.Index == ISA.OpIndexes.ASM_MOV_L && TryGetPageLiteral(ref op, cursor, out int offset, out int bytes) &&
                            IsConstantLiteral(offset, bytes))
                        {
                            literalValue[(int)op.Reg1] = ReadLiteral(offset, bytes);
                            literalMask |= 1u << (int)op.Reg1;
                        }
                        cursor++;
                        continue;
                    }

                    bool hasSlot = HasDelaySlot(ref op);
                    int delayIndex = cursor + 1;
                    if (hasSlot && (OutsidePage(delayIndex) || !EnsureDecoded(delayIndex) || !_icache[delayIndex].canJIT || !LiteralInRegion(delayIndex)))
                        goto NextPath;
                    uint slotMode = hasSlot ? ModeAfter(ref _icache[delayIndex], mode) : mode;
                    if (hasSlot && _icache[delayIndex].Index == UndefinedOpcode) needsModeGuard = true;

                    if (IsConditionalBranch(ref op))
                    {
                        Retain(cursor, mode, body);
                        if (hasSlot) Own(delayIndex);
                        inlineBranches.Add(cursor);
                        int target = op.bTarget, next = cursor + (hasSlot ? 2 : 1);
                        if (target > cursor)
                        {
                            if (target <= hardEnd && !IsExistingCompiledBlockHeadTarget(target, blockStart))
                                pending.Add(target, slotMode);
                        }
                        else if (cursor == blockStart && target >= 0 && target < cursor && !IsExistingCompiledBlockHeadTarget(target, blockStart))
                        {
                            // The head is itself an up-branch: its loop body belongs to the block,
                            // so the loop closes inside it.
                            shape.IsVerticalBranchBlock = true;
                            pending.Add(target, slotMode);
                        }
                        else
                            TryMarkPollingLoop(target, cursor, hasSlot);
                        if (hasSlot) KillSlotWrites(delayIndex, ref literalMask);
                        cursor = next;
                        mode = slotMode;
                        continue;
                    }

                    if (op.Index == ISA.OpIndexes.ASM_BRA)
                    {
                        Retain(cursor, mode, body);
                        Own(delayIndex);
                        elidedAlwaysTakenBranches.Add(cursor);
                        int target = op.iTarget;
                        // Follow it when it leads to code this body has not retained; a target
                        // already retained is an edge the builder resolves.
                        if ((uint)target < (uint)_icacheEntries && target <= hardEnd && !OutsidePage(target) && Math.Abs((long)target - blockStart) < DefaultLinearScanLimit &&
                            !included.Contains(target) && !IsExistingCompiledBlockHeadTarget(target, blockStart))
                        {
                            KillSlotWrites(delayIndex, ref literalMask);
                            cursor = target;
                            mode = slotMode;
                            continue;
                        }
                        goto NextPath;
                    }

                    // Calls: BSR, or JSR to an address loaded from the literal pool. The routine is
                    // emitted once in this block and CALLed; anything else leaves the block.
                    bool isCall = op.Index == ISA.OpIndexes.ASM_BSR || op.Index == ISA.OpIndexes.ASM_JSR;
                    if (isCall)
                    {
                        int target = op.iTarget;
                        uint address = 0;
                        if (op.Index == ISA.OpIndexes.ASM_JSR)
                        {
                            target = -1;
                            if ((literalMask & (1u << (int)op.Reg0)) != 0)
                            {
                                address = literalValue[(int)op.Reg0];
                                uint regionOffset = address - (mode & ~ModeFlags);
                                if ((address & 1) == 0 && regionOffset < (uint)_icacheEntries * 2u)
                                    target = (int)(regionOffset >> 1);
                            }
                        }
                        Retain(cursor, mode, body);
                        Own(delayIndex);
                        if (target >= 0 && !OutsidePage(target) && TryInlineFullJalCall(target, slotMode, depth + 1, out uint returnMode))
                        {
                            elidedAlwaysTakenBranches.Add(cursor);
                            forcedNextByIndex.Set(delayIndex, target);
                            if (op.Index == ISA.OpIndexes.ASM_JSR) shape.PredictedTargets.Set(cursor, (int)address);
                            mode = mode & ~ModeFlags | returnMode;
                            // Only R8-R14 survive a call by convention (a prediction; the JSR
                            // checks its target).
                            KillSlotWrites(delayIndex, ref literalMask);
                            literalMask &= 0x7F00u;
                            cursor += 2;
                            continue;
                        }
                        if (op.Index == ISA.OpIndexes.ASM_BSR) elidedAlwaysTakenBranches.Add(cursor);
                        else registerJumpDelayExits.Add(delayIndex);
                        goto NextPath;
                    }

                    // JMP, BRAF, BSRF, RTS, RTE.
                    Retain(cursor, mode, body);
                    Own(delayIndex);
                    if (op.Index == ISA.OpIndexes.ASM_RTS && body != 0 && (exitMode == NoReturn || exitMode == (slotMode & ModeFlags)))
                    {
                        exitMode = slotMode & ModeFlags;
                        inlineReturnJumps.Add(cursor);
                        inlineReturnDelays.Add(delayIndex);
                    }
                    else
                        registerJumpDelayExits.Add(delayIndex);

                NextPath:
                    if (!pending.TryPop(out cursor, out mode))
                        return;
                    literalMask = 0;
                }
            }

            private static void KillSlotWrites(int delayIndex, ref uint literalMask)
            {
                GetRegisterUse(ref _icache[delayIndex], out _, out uint writes);
                literalMask &= ~writes;
            }

            // A literal past the region's end reads the next mirror: the interpreter does that.
            private static bool LiteralInRegion(int index) =>
                !TryGetPageLiteral(ref _icache[index], index, out int offset, out int bytes) || offset + bytes <= _icacheEntries * 2;

            // Retains a called routine as a body of its own, entered by CALL and left by RET: the
            // host pairs them, so nesting is correct by construction. Its RTS compares PR with the
            // address the call linked and leaves through the dispatcher when they differ, so no
            // assumption about the routine is needed. A routine already retained for this mode is
            // shared. Refused: recursion, a routine overlapping retained code, one that never
            // returns, or the size limits.
            private static bool TryInlineFullJalCall(int target, uint mode, int inlineDepth, out uint returnMode)
            {
                returnMode = 0;
                if (inlineDepth > MaxInlineJalDepth || inlineDepth > MaxJalInlineDepth)
                    return false;
                for (int i = 1; i < bodies.Count; i++)
                    if (bodies[i].Head == target)
                    {
                        returnMode = bodies[i].ExitMode;
                        return bodies[i].Complete && bodies[i].EntryMode == (mode & ModeFlags);
                    }
                if (included.Contains(target) || target == blockStart)
                    return false;
                int room = Math.Min(InlineInstructionLimit, instructionLimit - included.Count);
                if (room <= 0)
                    return false;

                int body = bodies.Count;
                bodies.Add(new InlineBody { Head = target, EntryMode = mode & ModeFlags });
                int ownedCount = owned.Count, includedCount = included.Count, branchCount = inlineBranches.Count, elidedCount = elidedAlwaysTakenBranches.Count;
                int exitCount = registerJumpDelayExits.Count, returnCount = inlineReturnJumps.Count, returnDelayCount = inlineReturnDelays.Count;
                int literalCount = literals.Count, forcedCount = forcedNextByIndex.Count, predictedCount = shape.PredictedTargets.Count;
                int pollCount = shape.PollingBranches.Count, outerLimit = instructionLimit;
                instructionLimit = included.Count + room;
                ScanLinearSection(target, target + room - 1, mode, body, inlineDepth, out returnMode);
                instructionLimit = outerLimit;
                if (returnMode != NoReturn && included.Contains(target))
                {
                    bodies[body] = new InlineBody { Head = target, EntryMode = mode & ModeFlags, ExitMode = returnMode, Complete = true };
                    return true;
                }

                // It never comes back here: forget everything the walk retained.
                included.TruncateTo(includedCount);
                owned.TruncateTo(ownedCount);
                shape.Nodes.TruncateTo(includedCount);
                inlineBranches.TruncateTo(branchCount);
                elidedAlwaysTakenBranches.TruncateTo(elidedCount);
                registerJumpDelayExits.TruncateTo(exitCount);
                inlineReturnJumps.TruncateTo(returnCount);
                inlineReturnDelays.TruncateTo(returnDelayCount);
                literals.TruncateTo(literalCount);
                forcedNextByIndex.TruncateTo(forcedCount);
                shape.PredictedTargets.TruncateTo(predictedCount);
                shape.PollingBranches.TruncateTo(pollCount);
                bodies.RemoveRange(body, bodies.Count - body);
                return false;
            }

            // A short loop that only reads memory and registers: every pass is the same until
            // memory changes, which only the devices do, between slices. Marked when nothing is
            // carried from one pass to the next and no other path enters it half way.
            private static void TryMarkPollingLoop(int target, int branch, bool hasSlot)
            {
                int last = hasSlot ? branch + 1 : branch;
                if (target < 0 || target >= branch || branch - target > WaitMaxLoopDistance || !included.Contains(target))
                    return;
                uint written = 0, readFirst = 0;
                bool loads = false;
                for (int i = target; i <= last; i++)
                {
                    if (i <= branch && !included.Contains(i))
                        return;
                    ref ISA.ICacheEntry op = ref _icache[i];
                    if (IsControlFlow(ref op) && i != branch || op.Index is ISA.OpIndexes.ASM_PREF or UndefinedOpcode)
                        return;
                    GetRegisterUse(ref op, out uint reads, out uint writes);
                    // UseOther in reads: GBR or an FPU/control register, constant across the loop
                    // because nothing in it writes one.
                    if ((writes & UseOther) != 0)
                        return;
                    readFirst |= reads & ~UseOther & ~written;
                    written |= writes;
                    loads |= !IsCountBatchable(ref op) && i != branch;
                }
                if (!loads || (readFirst & written) != 0)
                    return;
                for (int i = 0; i < inlineBranches.Count; i++)
                {
                    int from = inlineBranches[i], to = _icache[from].bTarget;
                    if ((from < target || from > last) && to > target && to <= last)
                        return;
                }
                for (int i = 0; i < elidedAlwaysTakenBranches.Count; i++)
                {
                    int to = _icache[elidedAlwaysTakenBranches[i]].iTarget;
                    if (to > target && to <= last)
                        return;
                }
                _icache[target].isPolling = true;
                shape.PollingBranches.Set(branch, last - target + 1);
            }
        }
    }
}
