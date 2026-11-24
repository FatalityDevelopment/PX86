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
        private static int[] compileOffsets = new int[2048];
        private static readonly List<(int PatchAt, int Index)> compileJumps = new();
        private static readonly List<int> compileDynamicJumps = new();
        private static readonly List<(int First, int Last)> compileSections = new();
        private static readonly Dictionary<int, (bool, bool, bool, uint, bool)> compileProofs = new();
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
            // XER.SO can change inside a block only through MTSPR XER.
            bool writesXer = false;
            for (int i = 0; i < span; i++)
                if (scan.Instructions[i].Index == Assembly.OpIndexes.ASM_MTSPR && scan.Instructions[i].SPR == Gekko.XER)
                    writesXer = true;
            emitter.SoAssumed = JITx86_Gekko.SoAssumedClear && !writesXer;
            int[] codeOffsets = compileOffsets;
            Array.Fill(codeOffsets, -1, 0, span);
            var jumps = compileJumps;
            jumps.Clear();
            var dynamicBranchJumps = compileDynamicJumps;
            dynamicBranchJumps.Clear();
            var backedges = compileBackedges;
            backedges.Clear();
            int[]? instructionNative = EnableTraceLog ? new int[span] : null;
            int[]? instructionBytes = EnableTraceLog ? new int[span] : null;
            int compiled = 0;

            bool IsLocal(uint pc)
            {
                return scan.IndexOf(pc) >= 0;
            }
            void Link(uint pc, int from)
            {
                if (IsLocal(pc))
                {
                    int index = scan.IndexOf(pc);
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
            }
            foreach (uint continuation in scan.InlineReturnTargets)
            {
                int target = scan.IndexOf(continuation);
                if (target >= 0) jumpTarget[target] = true;
            }
            // Proofs at the end of each emitted section, by its last index.
            var proofsAtEnd = compileProofs;
            proofsAtEnd.Clear();
            for (int sectionNo = 0; sectionNo < sections.Count; sectionNo++)
            {
                var (first, last) = sections[(sectionNo + firstSection) % sections.Count];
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
                for (int i = first; i <= last; i++)
                {
                    Assembly.ICacheEntry op = scan.Instructions[i];
                    uint pc = scan.Addresses[i];
                    int before = emitter.Length;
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
                // An FP run never crosses a section boundary. (A section that
                // ends in a branch closed it before the branch.)
                emitter.EndFpRun();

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
                        Link(X86ControlFlowRules.DirectTarget(lastPC, in tail), last);
                    }
                    else
                    {
                        var notTaken = emitter.BranchFails;
                        if (tail.Index == Assembly.OpIndexes.ASM_BC)
                            Link(X86ControlFlowRules.DirectTarget(lastPC, in tail), last);
                        else
                        {
                            // Every indirect branch enters one shared native
                            // return-target table (EAX = target, R8D = source PC);
                            // the table performs local-edge scheduling only when
                            // the actual guest target goes backwards.
                            dynamicBranchJumps.Add(emitter.EmitCfgDynamicRedirect(lastPC));
                        }
                        if (notTaken.Count != 0)
                        {
                            foreach (int patch in notTaken) emitter.PatchCfgJump(patch, emitter.Length);
                            Link(fallthrough, last);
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
                        Link(fallthrough, last);
                    }
                }
                else
                {
                    emitter.EmitCfgRetire(inSection);
                    Link(fallthrough, last);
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
                // Membership first: an LR/CTR value outside the compiled
                // CFG must exit without receiving in-CFG backedge TB/DEC
                // service. Every JE below enters the SAME local handler.
                List<int> localTargetJumps = new();
                foreach (uint continuation in scan.InlineReturnTargets)
                {
                    if (scan.IndexOf(continuation) < 0) continue;
                    localTargetJumps.Add(emitter.EmitCfgTargetEqualTest(continuation));
                }
                emitter.EmitCfgDynamicExit();
                if (localTargetJumps.Count != 0)
                {
                    int localTarget = emitter.Length;
                    foreach (int patch in localTargetJumps)
                        emitter.PatchCfgJump(patch, localTarget);
                    // EAX holds the exact PPC target; R8D holds the source
                    // PC. All matched targets share one unsigned backward-
                    // edge decision, independent of which continuation hit.
                    int forward = emitter.EmitCfgDynamicForwardTest();
                    int backedgeDone = emitter.EmitCfgBackedgeDynamic(cpu);
                    int dispatch = emitter.Length;
                    emitter.PatchCfgJump(forward, dispatch);
                    emitter.PatchCfgJump(backedgeDone, dispatch);
                    // The backedge restores EAX from its preserved target.
                    // One exact-address table serves both forward and backward
                    // local returns instead of two copies of that table.
                    if (localTargetJumps.Count == 1)
                    {
                        // Membership was already established above. There is
                        // exactly one reachable local continuation, so a second
                        // compare and dynamic-exit case cannot be taken.
                        foreach (uint continuation in scan.InlineReturnTargets)
                        {
                            int index = scan.IndexOf(continuation);
                            if (index >= 0)
                            {
                                jumps.Add((emitter.EmitCfgJump(), index));
                                break;
                            }
                        }
                    }
                    else
                    {
                        foreach (uint continuation in scan.InlineReturnTargets)
                        {
                            int index = scan.IndexOf(continuation);
                            if (index < 0) continue;
                            int notThisTarget = emitter.EmitCfgNotTargetTest(continuation);
                            jumps.Add((emitter.EmitCfgJump(), index));
                            emitter.PatchCfgJump(notThisTarget, emitter.Length);
                        }
                        emitter.EmitCfgDynamicExit();
                    }
                }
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
