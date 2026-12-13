using System;
using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public static unsafe partial class JITx86_Gekko
    {
        // Single compilation owner, as in EE. The published code is copied to
        // the executable arena; emission bytes and patch lists are reused.
        private static readonly X64Emitter chainEmitter = new(4 * 1024 * 1024);
        // The compiler consumes one scan at a time. These CFG tables live only
        // through publication; physical instruction entries retain ownership.
        private static bool[] compileLeaders = new bool[2048], compileTargets = new bool[2048];
        private static int[] compileOffsets = new int[2048], compileWalked = new int[2048];
        private static readonly Stack<int> compileWalk = new();
        private static readonly Dictionary<int, (int First, int Second)> compileReturns = new();
        private static readonly List<(int PatchAt, int Index)> compileBackwardReturns = new();
        private static readonly List<(int PatchAt, int Index)> compileJumps = new();
        private static readonly List<uint> localTargets = new();
        private static readonly List<int> compileDynamicJumps = new();
        private static readonly List<(int First, int Last)> compileSections = new();
        private static readonly Dictionary<int, (bool, bool, bool, uint, bool)> compileProofs = new();
        // Members of the section's current slot group (X64Emitter.PlanSlotGroup).
        private static readonly List<int> slotMembers = new(X64Emitter.MaxMemoryGroup);
        private static readonly Dictionary<(int Target, int Watch), int> compileBackedges = new();
        // The EE-style build path retains every reachable edge in the owned
        // CFG. Straight-line regions retire at their CFG exits, not after each
        // PowerPC instruction. An external edge returns to the native chain.
        private static int CompileChainBlock(Gekko cpu, X86BlockScanner.Block scan, out NativeBlock? block)
        {
            block = null;
            int span = scan.RetainedCount;
            if (compileLeaders.Length < span)
            {
                Array.Resize(ref compileLeaders, span);
                Array.Resize(ref compileTargets, span);
                Array.Resize(ref compileOffsets, span);
                Array.Resize(ref compileWalked, span);
            }
            bool[] leader = compileLeaders;
            Array.Clear(leader, 0, span);
            leader[0] = true;
            for (int i = 0; i < span; i++)
            {
                if (!scan.Retained[i]) continue;
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[i];
                uint pc = scan.Addresses[i];
                if (X86ControlFlowRules.IsBranch(op.Index))
                {
                    if (i + 1 < span && scan.Retained[i + 1]) leader[i + 1] = true;
                    if (op.Index is Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC)
                    {
                        uint target = X86ControlFlowRules.DirectTarget(pc, in op);
                        int targetIndex = scan.IndexOf(target);
                        if (targetIndex >= 0) leader[targetIndex] = true;
                    }
                }
                if (i + 1 < span && scan.Retained[i + 1] &&
                    X86ControlFlowRules.IsTerminalForCFG(in op, pc))
                    leader[i + 1] = true;
                if (i + 1 < span && scan.Addresses[i + 1] != unchecked(pc + 4))
                    leader[i + 1] = true;
            }

            X64Emitter emitter = chainEmitter;
            emitter.BeginChain();
            emitter.RelativeChainLink = true;
            emitter.LinkPage = scan.Address >> 12;
            // The linked entry precedes the head entry (see EmitLinkedEntry).
            emitter.EmitLinkedEntries(compileLink);
            for (int gqr = 0; gqr < 8; gqr++) emitter.GqrValues[gqr] = cpu.SPr[912 + gqr];
            // XER.SO can change inside a block only through MTSPR XER.
            bool writesXer = false;
            for (int i = 0; i < span; i++)
                if (scan.Instructions[i].Index == Assembly.OpIndexes.ASM_MTSPR && scan.Instructions[i].SPR == Gekko.XER)
                    writesXer = true;
            emitter.SoAssumed = JITx86_Gekko.SoAssumedClear && !writesXer;
            emitter.CachedGpr = ChooseCachedGpr(scan, span);
            uint cachedBit = emitter.CachedGpr >= 0 ? 1u << emitter.CachedGpr : 0;
            int[] codeOffsets = compileOffsets;
            Array.Fill(codeOffsets, -1, 0, span);
            var jumps = compileJumps;
            jumps.Clear();
            var dynamicBranchJumps = compileDynamicJumps;
            dynamicBranchJumps.Clear();
            var backwardReturns = compileBackwardReturns;
            backwardReturns.Clear();
            var backedges = compileBackedges;
            backedges.Clear();
            int[]? instructionNative = EnableTraceLog ? new int[span] : null;
            int[]? instructionBytes = EnableTraceLog ? new int[span] : null;
            int compiled = 0;
            int nextSectionIndex = -1;

            bool IsLocal(uint pc)
            {
                return scan.IndexOf(pc) >= 0;
            }
            void Link(uint pc, int from, bool sectionEnd = false)
            {
                if (IsLocal(pc))
                {
                    int index = scan.IndexOf(pc);
                    // The next emitted section is already the successor.
                    // Backedges still require the existing scheduler checks.
                    if (sectionEnd && index > from && index == nextSectionIndex) return;
                    if (index <= from)
                    {
                        var key = (index, scan.PollingWatchRegisters[from]);
                        // Taken edges to the same target retire the same
                        // runtime path counter and perform identical scheduler
                        // checks. Reuse that existing CFG tail in this block.
                        if (backedges.TryGetValue(key, out int tail))
                        {
                            emitter.PatchCfgJump(emitter.EmitCfgJump(), tail);
                            return;
                        }
                        backedges.Add(key, emitter.Length);
                    }
                    int patch = index <= from
                        ? emitter.EmitCfgBackedge(pc, cpu, scan.PollingWatchRegisters[from])
                        : emitter.EmitCfgJump();
                    jumps.Add((patch, index));
                }
                else
                    emitter.EmitCfgExit(pc);
            }

            // Emit the entry section first even if a backward B introduces
            // instructions at addresses numerically below the block head.
            // No entry trampoline is necessary: the native head directly owns
            // the first byte of the executable allocation.
            int entryIndex = scan.IndexOf(scan.Address);
            leader[entryIndex] = true;
            var sections = compileSections;
            sections.Clear();
            for (int at = 0; at < span;)
            {
                int end = at;
                while (end + 1 < span && !leader[end + 1] &&
                    scan.Addresses[end + 1] == unchecked(scan.Addresses[end] + 4) &&
                    !X86ControlFlowRules.IsBranch(scan.Instructions[end].Index) &&
                    !X86ControlFlowRules.IsTerminalForCFG(in scan.Instructions[end], scan.Addresses[end])) end++;
                sections.Add((at, end));
                at = end + 1;
            }
            int firstSection = sections.FindIndex(section => section.First == entryIndex);
            if (firstSection < 0) return Gekko.HardwareUnavailable;
            // Instructions entered other than by falling through: the head,
            // local branch targets and local return targets.
            bool[] jumpTarget = compileTargets;
            Array.Clear(jumpTarget, 0, span);
            jumpTarget[entryIndex] = true;
            for (int i = 0; i < span; i++)
            {
                if (!scan.Retained[i]) continue;
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[i];
                if (op.Index is Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC)
                {
                    int target = scan.IndexOf(X86ControlFlowRules.DirectTarget(scan.Addresses[i], in op));
                    if (target >= 0) jumpTarget[target] = true;
                }
                // A call's continuation is entered by the return: no proofs
                // from the call site, so it can also take an entry stub.
                if ((op.Index is Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC or
                    Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR) && op.LK != 0)
                {
                    int continuation = scan.IndexOf(unchecked(scan.Addresses[i] + 4));
                    if (continuation >= 0) jumpTarget[continuation] = true;
                }
            }
            foreach (uint continuation in scan.InlineReturnTargets)
            {
                int target = scan.IndexOf(continuation);
                if (target >= 0) jumpTarget[target] = true;
            }
            // Return prediction: the local call continuations each BCLR can
            // return to, found by walking every local callee over the block's
            // own edges (a nested call resumes at its continuation). At most
            // two per site are compared there; any other target takes the
            // site's exit cell and the block's local-target table.
            var predictedReturns = compileReturns;
            predictedReturns.Clear();
            int[] walked = compileWalked;
            Array.Clear(walked, 0, span);
            int walkId = 0;
            for (int call = 0; call < span; call++)
            {
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[call];
                if (op.Index != Assembly.OpIndexes.ASM_B || op.LK == 0) continue;
                int continuation = scan.IndexOf(unchecked(scan.Addresses[call] + 4));
                int callee = scan.IndexOf(X86ControlFlowRules.DirectTarget(scan.Addresses[call], in op));
                if (continuation < 0 || callee < 0) continue;
                walkId++;
                var pending = compileWalk;
                pending.Clear();
                pending.Push(callee);
                for (int steps = 0; pending.Count != 0 && steps < 1024; steps++)
                {
                    int j = pending.Pop();
                    if (walked[j] == walkId) continue;
                    walked[j] = walkId;
                    ref readonly Assembly.ICacheEntry at = ref scan.Instructions[j];
                    uint pc = scan.Addresses[j];
                    int next = j + 1 < span && scan.Addresses[j + 1] == unchecked(pc + 4) ? j + 1 : -1;
                    if (at.Index is Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC)
                    {
                        if (at.Index == Assembly.OpIndexes.ASM_B && at.LK != 0) { if (next >= 0) pending.Push(next); continue; }
                        int target = scan.IndexOf(X86ControlFlowRules.DirectTarget(pc, in at));
                        if (target >= 0) pending.Push(target);
                        if (at.Index == Assembly.OpIndexes.ASM_BC && (at.BO & 20) != 20 && next >= 0) pending.Push(next);
                        continue;
                    }
                    if (at.Index is Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR)
                    {
                        if (at.Index == Assembly.OpIndexes.ASM_BCLR && at.LK == 0)
                        {
                            if (!predictedReturns.TryGetValue(j, out var known)) predictedReturns[j] = (continuation, -1);
                            else if (known.First != continuation && known.Second < 0) predictedReturns[j] = (known.First, continuation);
                        }
                        if ((at.LK != 0 || (at.BO & 20) != 20) && next >= 0) pending.Push(next);
                        continue;
                    }
                    if (next >= 0 && !X86ControlFlowRules.IsTerminalForCFG(in at, pc)) pending.Push(next);
                }
            }
            // Proofs at the end of each emitted section, by its last index.
            var proofsAtEnd = compileProofs;
            proofsAtEnd.Clear();
            for (int sectionNo = 0; sectionNo < sections.Count; sectionNo++)
            {
                var (first, last) = sections[(sectionNo + firstSection) % sections.Count];
                nextSectionIndex = sectionNo + 1 < sections.Count
                    ? sections[(sectionNo + firstSection + 1) % sections.Count].First : -1;
                // The head loads the cached GPR; local jumps to the entry
                // section land after the load (EBP is already current).
                if (sectionNo == 0) emitter.LoadCachedGpr();
                codeOffsets[first] = emitter.Length;
                emitter.BeginCfgSection();
                // Entered only by the fall-through of an already emitted section.
                if (!jumpTarget[first])
                {
                    int predecessor = scan.IndexOf(unchecked(scan.Addresses[first] - 4));
                    if (predecessor >= 0 && proofsAtEnd.TryGetValue(predecessor, out var proofs))
                        emitter.InheritSectionProofs(proofs);
                }
                // The block head is the only external entry: one SO guard.
                if (sectionNo == 0) emitter.EmitSoGuard(scan.Address);
                int inSection = 0;
                bool aborted = false;
                slotMembers.Clear();
                int slotNext = 0, slotFloor = 0;
                for (int i = first; i <= last; i++)
                {
                    Assembly.ICacheEntry op = scan.Instructions[i];
                    uint pc = scan.Addresses[i];
                    int before = emitter.Length;
                    // Same-base accesses across register-only instructions:
                    // one translation in the first, a slot test in each.
                    if (slotNext >= slotMembers.Count &&
                        emitter.PlanSlotGroup(scan.Instructions, i, last, slotMembers,
                            out slotFloor, out int slotSpan, out bool slotStores))
                    {
                        slotNext = 0;
                        emitter.EmitSlotGroupHeader(scan.Instructions, scan.Addresses, slotMembers, slotFloor, slotSpan,
                            slotStores, inSection);
                    }
                    if (slotNext < slotMembers.Count && slotMembers[slotNext] == i)
                    {
                        slotNext++;
                        emitter.EmitSlotMember(scan.Instructions, scan.Addresses, i, slotFloor, inSection);
                        if ((GprWrites(in op) & cachedBit) != 0) emitter.LoadCachedGpr();
                        scan.Emitted[i] = true;
                        if (instructionNative != null && instructionBytes != null)
                        {
                            int count = emitter.Length - before;
                            instructionBytes[i] = count;
                            instructionNative[i] = X64InstructionDecoder.CountInstructions(
                                emitter.Code.Slice(before, count), count);
                        }
                        compiled++;
                        inSection++;
                        continue;
                    }
                    int group = emitter.MemoryGroupLength(scan.Instructions, i, last);
                    if (group != 0)
                    {
                        // One shared translation for adjacent same-base accesses.
                        emitter.EmitMemoryGroup(scan.Instructions, scan.Addresses, i, group, inSection);
                        ReadOnlySpan<int> moves = emitter.GroupOffsets(group);
                        for (int k = 0; k < group; k++)
                        {
                            scan.Emitted[i + k] = true;
                            if (instructionNative != null && instructionBytes != null)
                            {
                                int count = moves[k + 1] - moves[k];
                                instructionBytes[i + k] = count;
                                instructionNative[i + k] = X64InstructionDecoder.CountInstructions(
                                    emitter.Code.Slice(moves[k], count), count);
                            }
                        }
                        compiled += group;
                        inSection += group;
                        uint groupWrites = 0;
                        for (int k = 0; k < group; k++) groupWrites |= GprWrites(in scan.Instructions[i + k]);
                        if ((groupWrites & cachedBit) != 0) emitter.LoadCachedGpr();
                        i += group - 1;
                        continue;
                    }
                    // Reuse a paired arithmetic result's single bits for its
                    // following store. Bound the compile-time lookahead and stop
                    // before anything that can clobber XMM4 or transfer control.
                    emitter.ForwardPairedStorePc = uint.MaxValue;
                    if ((op.Raw32 >> 26) == 4 && op.Record == 0)
                    {
                        for (int next = i + 1; next <= last && next <= i + 8; next++)
                        {
                            ref readonly Assembly.ICacheEntry following = ref scan.Instructions[next];
                            if (following.Index == Assembly.OpIndexes.ASM_PSQ_ST && following.W == 0 &&
                                following.Rd == op.Rd && (emitter.GqrValues[following.GQR] & 7) == 0)
                            {
                                emitter.ForwardPairedStorePc = scan.Addresses[next];
                                break;
                            }
                            if (!X64Emitter.WritesGprThroughCache(in following)) break;
                        }
                    }
                    if (!emitter.EmitChain(ref op, pc, inSection))
                    {
                        emitter.Truncate(before);
                        if (compiled == 0)
                        {
                            cpu.LastError = $"Gekko JIT hardware unavailable (-2) at 0x{pc:X8}: 0x{op.Raw32:X8}, opcode {op.Index}.";
                            return Gekko.HardwareUnavailable;
                        }
                        // Compile a native exit at this PC; the independent
                        // head reports -2 if the guest ever follows this edge.
                        emitter.EndFpRun();
                        emitter.EmitCfgRetire(inSection);
                        emitter.EmitCfgExit(pc, direct: false);
                        aborted = true;
                        break;
                    }
                    // Integer ALU ops write the cached GPR through EBP; any
                    // other write (memory, slow handler, host callback) is
                    // followed by a reload from the bank.
                    if ((GprWrites(in op) & cachedBit) != 0 && !X64Emitter.WritesGprThroughCache(in op) &&
                        !emitter.CachedGprSynced)
                        emitter.LoadCachedGpr();
                    scan.Emitted[i] = true;
                    // Only collected when the existing compile-time trace is on.
                    // Branch-link/retirement code appended by the CFG builder
                    // is reported separately, never falsely assigned to a PPC op.
                    if (instructionNative != null && instructionBytes != null)
                    {
                        int count = emitter.Length - before;
                        instructionBytes[i] = count;
                        instructionNative[i] = X64InstructionDecoder.CountInstructions(
                            emitter.Code.Slice(before, count), count);
                    }
                    compiled++;
                    inSection++;
                }
                if (aborted) continue;
                proofsAtEnd[last] = emitter.SectionProofs;
                // An open FP run stays open across the section's branch and
                // links (the next section starts with it unknown); the chain
                // link closes it before any host code runs.

                ref readonly Assembly.ICacheEntry tail = ref scan.Instructions[last];
                uint lastPC = scan.Addresses[last];
                uint fallthrough = unchecked(lastPC + 4);
                if (tail.Index is Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC or
                    Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR)
                {
                    // The branch body retired the section and emitted its tests.
                    if (emitter.BranchTerminal) { }
                    else if (tail.Index == Assembly.OpIndexes.ASM_B)
                    {
                        Link(X86ControlFlowRules.DirectTarget(lastPC, in tail), last, sectionEnd: true);
                    }
                    else
                    {
                        var notTaken = emitter.BranchFails;
                        if (tail.Index == Assembly.OpIndexes.ASM_BC)
                        {
                            int jumpAt = emitter.Length, jumpCount = jumps.Count;
                            Link(X86ControlFlowRules.DirectTarget(lastPC, in tail), last, sectionEnd: notTaken.Count == 0);
                            // "jcc not-taken; jmp target; not-taken:" -> "j!cc target".
                            if (notTaken.Count == 1 && jumps.Count == jumpCount + 1 && jumps[^1].PatchAt == jumpAt + 1 &&
                                emitter.InvertBranchOverJump(notTaken[0], jumpAt))
                            {
                                jumps[^1] = (notTaken[0], jumps[^1].Index);
                                notTaken.Clear();
                                Link(fallthrough, last, sectionEnd: true);
                            }
                        }
                        else
                        {
                            // An indirect branch (EAX = target) compares its
                            // predicted local returns, then (without any) its
                            // exit cell, then enters the block's shared
                            // local-target table (R8D = source PC, R10 = cell).
                            // A backward local target takes its scheduler check.
                            bool predicted = predictedReturns.TryGetValue(last, out var returns);
                            if (predicted)
                            {
                                PredictReturn(returns.First);
                                if (returns.Second >= 0) PredictReturn(returns.Second);
                            }
                            dynamicBranchJumps.Add(emitter.EmitCfgDynamicSite(lastPC, checkCell: !predicted));
                            void PredictReturn(int target)
                            {
                                int patch = emitter.EmitCfgTargetEqualTest(scan.Addresses[target]);
                                if (target > last) jumps.Add((patch, target));
                                else backwardReturns.Add((patch, target));
                            }
                        }
                        if (notTaken.Count != 0)
                        {
                            foreach (int patch in notTaken) emitter.PatchCfgJump(patch, emitter.Length);
                            Link(fallthrough, last, sectionEnd: true);
                        }
                    }
                }
                else if (X86ControlFlowRules.IsTerminalForCFG(in tail, lastPC))
                {
                    // The opcode's hardware/exception emitter already links
                    // with its own exact retirement count, if it must exit.
                    // A non-trapping TW/TWI or a pure ordering instruction
                    // takes its ordinary fallthrough edge.
                    if (tail.Index == Assembly.OpIndexes.ASM_ISYNC)
                    {
                        emitter.EmitCfgRetire(inSection);
                        Link(fallthrough, last, sectionEnd: true);
                    }
                }
                else
                {
                    emitter.EmitCfgRetire(inSection);
                    Link(fallthrough, last, sectionEnd: true);
                }
            }
            // Place the table after every CFG section. All indirect branches
            // jump here with EAX = architectural successor and R8D = source PC.
            // A local return is linked directly, with no managed dispatcher.
            // A non-local target retains the existing CPU-owned native chain.
            if (dynamicBranchJumps.Count != 0)
            {
                int dynamicStart = emitter.Length;
                foreach (int patch in dynamicBranchJumps) emitter.PatchCfgJump(patch, dynamicStart);
                // One binary search over the sorted local continuations
                // (unsigned PCs). A match enters that target's leaf, which
                // makes the backward-edge decision for it alone (R8D = source
                // PC): forward goes straight to the target, backward through
                // the shared scheduler section, which resumes at the target.
                // No match: the dynamic exit (an LR/CTR value outside the
                // compiled CFG gets no in-CFG backedge service).
                localTargets.Clear();
                foreach (uint continuation in scan.InlineReturnTargets)
                    if (scan.IndexOf(continuation) >= 0) localTargets.Add(continuation);
                localTargets.Sort();
                for (int t = localTargets.Count - 1; t > 0; t--)
                    if (localTargets[t] == localTargets[t - 1]) localTargets.RemoveAt(t);
                List<(int PatchAt, uint Target)> leaves = new();
                void Search(int lo, int hi)
                {
                    while (hi - lo > 3)
                    {
                        int mid = (lo + hi) >> 1;
                        leaves.Add((emitter.EmitCfgTargetEqualTest(localTargets[mid]), localTargets[mid]));
                        int below = emitter.EmitCfgBelowJump();
                        Search(mid + 1, hi);
                        emitter.PatchCfgJump(below, emitter.Length);
                        hi = mid;
                    }
                    for (int t = lo; t < hi; t++)
                        leaves.Add((emitter.EmitCfgTargetEqualTest(localTargets[t]), localTargets[t]));
                    emitter.EmitCfgTableExit();
                }
                Search(0, localTargets.Count);
                foreach (var leaf in leaves)
                {
                    emitter.PatchCfgJump(leaf.PatchAt, emitter.Length);
                    int index = scan.IndexOf(leaf.Target);
                    jumps.Add((emitter.EmitCfgSourceBeforeTargetTest(leaf.Target), index)); // jb: forward
                    // Backward: this target's own inline scheduler check, the
                    // same tail a direct backedge to it uses (EAX = target).
                    if (backedges.TryGetValue((index, -1), out int tail))
                        emitter.PatchCfgJump(emitter.EmitCfgJump(), tail);
                    else
                    {
                        backedges.Add((index, -1), emitter.Length);
                        jumps.Add((emitter.EmitCfgBackedge(leaf.Target, cpu, -1), index));
                    }
                }
            }
            foreach (var (patch, target) in backwardReturns)
            {
                if (!backedges.TryGetValue((target, -1), out int tail))
                {
                    tail = emitter.Length;
                    backedges.Add((target, -1), tail);
                    jumps.Add((emitter.EmitCfgBackedge(scan.Addresses[target], cpu, -1), target));
                }
                emitter.PatchCfgJump(patch, tail);
            }
            foreach (var jump in jumps)
            {
                if (codeOffsets[jump.Index] < 0)
                {
                    cpu.LastError = $"Gekko JIT unresolved CFG edge at 0x{scan.Addresses[jump.Index]:X8}.";
                    return Gekko.HardwareUnavailable;
                }
                emitter.PatchCfgJump(jump.PatchAt, codeOffsets[jump.Index]);
            }
            // Entry-stub labels (X86EntryStubs.cs): sections entered only by
            // jumps, on the head's page.
            compileLabels.Clear();
            compileSoAssumed = emitter.SoAssumed;
            compileCachedGpr = emitter.CachedGpr;
            foreach (var (first, _) in sections)
                if (first != entryIndex && jumpTarget[first] && codeOffsets[first] >= 0 &&
                    (scan.Addresses[first] >> 12) == (scan.Address >> 12))
                    compileLabels.Add((scan.Addresses[first], codeOffsets[first]));
            emitter.FinishDeferredStubs();
            emitter.FinishColdFpTrapCode();
            int sharedOffset = emitter.Length;
            emitter.FinishColdMemoryCode();
            int sharedNative = EnableTraceLog
                ? X64InstructionDecoder.CountInstructions(emitter.Code.Slice(sharedOffset),
                    emitter.Length - sharedOffset) : 0;
            int sharedFpOffset = emitter.Length;
            emitter.FinishColdFpStatusCode();
            emitter.FinishColdFpClassification();
            int sharedFpNative = EnableTraceLog
                ? X64InstructionDecoder.CountInstructions(emitter.Code.Slice(sharedFpOffset),
                    emitter.Length - sharedFpOffset) : 0;
            int sharedLoadSingleOffset = emitter.Length;
            emitter.FinishColdLoadSingleCode();
            int sharedLoadSingleNative = EnableTraceLog
                ? X64InstructionDecoder.CountInstructions(emitter.Code.Slice(sharedLoadSingleOffset),
                    emitter.Length - sharedLoadSingleOffset) : 0;
            int sharedStoreSingleOffset = emitter.Length;
            emitter.FinishColdStoreSingleCode();
            int sharedStoreSingleNative = EnableTraceLog
                ? X64InstructionDecoder.CountInstructions(emitter.Code.Slice(sharedStoreSingleOffset),
                    emitter.Length - sharedStoreSingleOffset) : 0;
            int sharedReservationOffset = emitter.Length;
            emitter.FinishColdReservationCode();
            int sharedReservationNative = EnableTraceLog
                ? X64InstructionDecoder.CountInstructions(emitter.Code.Slice(sharedReservationOffset),
                    emitter.Length - sharedReservationOffset) : 0;
            emitter.FinishColdFpMergeCode();
            emitter.FinishColdCodeInvalidation();
            // Exit cells share the arena's lifetime: when they run out, the
            // arena is recycled exactly as when its code space runs out.
            IReadOnlyList<int> linkSites = emitter.LinkSites;
            if (linkSites.Count > LinkCellCount - linkCellsUsed || linkValidUsed == LinkValidCount)
            {
                executableArenaFull = true;
                cpu.LastError = $"Gekko JIT exit cells exhausted at 0x{scan.Address:X8}.";
                return Gekko.HardwareUnavailable;
            }
            nint code = AllocateBlockCode(emitter.FinishCode());
            if (code != 0)
            {
                foreach (var jump in emitter.HandlerJumps)
                    *(int*)(code + jump.At) = checked((int)(SlowHandlers[jump.Handler] - (code + jump.At + 4)));
                foreach (var constant in emitter.ConstantRefs)
                    *(int*)(code + constant.At) = checked((int)(QuantConstants + constant.Offset - (code + constant.At + 4)));
                byte* valid = (byte*)linkValid + linkValidUsed++;
                *valid = 0;   // set when published
                *(int*)(code + emitter.LinkedValidAt) = checked((int)((nint)valid - (code + emitter.LinkedValidAt + 5)));
                foreach (int at in linkSites)
                {
                    nint cell = linkCells + (nint)linkCellsUsed++ * LinkCellBytes;
                    *(nint*)cell = SlowHandlers[X64Emitter.HandlerChainResolve];
                    *(uint*)(cell + 8) = 0;
                    *(int*)(code + at) = checked((int)(cell - (code + at + 4)));
                }
            }
            nint entry = code == 0 ? 0 : code + X64Emitter.FarEntryBytes + X64Emitter.LinkedEntryBytes;
            if (entry == 0)
            {
                cpu.LastError = $"Gekko JIT executable allocation failed at 0x{scan.Address:X8}.";
                return Gekko.HardwareUnavailable;
            }
            if (EnableTraceLog)
                EmitBlockTrace(scan, compiled, emitter.Code,
                    instructionNative, instructionBytes, sharedNative, sharedFpNative,
                    sharedStoreSingleNative, sharedReservationNative, sharedLoadSingleNative);
            block = new NativeBlock(scan.Address, scan.SourceWords, entry,
                scan.PhysicalPage, scan.BackingIndex, pooled: true, count: scan.RetainedCount);
            return 0;
        }
    }
}
