using System;
using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public static unsafe partial class JITx86_Gekko
    {
        // Single compilation owner, as in EE. The published code is copied to
        // the executable arena; emission bytes and patch lists are reused.
        private static readonly X64Emitter chainEmitter = new(256 * 1024);
        // The compiler consumes one scan at a time. These CFG tables live only
        // through publication; physical instruction entries retain ownership.
        private static bool[] compileLeaders = new bool[2048], compileTargets = new bool[2048];
        private static int[] compileOffsets = new int[2048], compileWalked = new int[2048];
        private static readonly Stack<int> compileWalk = new();
        private static (uint Pc, int Index)[] compileBranches = new (uint, int)[2048];
        private static (int First, int Second)[] compileReturns = new (int, int)[2048];
        private static readonly List<(int PatchAt, int Index)> compileBackwardReturns = new();
        private static readonly List<(int PatchAt, int Index)> compileJumps = new();
        private static readonly List<uint> localTargets = new();
        private static readonly List<int> compileDynamicJumps = new();
        private static readonly List<(int First, int Last)> compileSections = new();
        // The slot group being planned, and per instruction its open group (X64Emitter.PlanSlotGroup).
        private static readonly List<int> slotMembers = new(X64Emitter.MaxMemoryGroup);
        private static sbyte[] compileSlots = new sbyte[2048];
        private static uint[] compileFprReads = new uint[2048];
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
                Array.Resize(ref compileSlots, span);
                Array.Resize(ref compileFprReads, span);
                Array.Resize(ref compileOffsets, span);
                Array.Resize(ref compileWalked, span);
                Array.Resize(ref compileBranches, span);
                Array.Resize(ref compileReturns, span);
            }
            // Discover section boundaries and external entries together.
            // Only a fall-through can inherit proofs from its predecessor.
            bool[] leader = compileLeaders, jumpTarget = compileTargets;
            Array.Clear(leader, 0, span);
            Array.Clear(jumpTarget, 0, span);
            int entryIndex = scan.IndexOf(scan.Address);
            leader[0] = leader[entryIndex] = jumpTarget[entryIndex] = true;
            Span<byte> weights = stackalloc byte[span];
            weights.Fill(1);
            bool writesXer = false;
            for (int i = 0; i < span; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[i];
                uint pc = scan.Addresses[i];
                if (op.Index == Assembly.OpIndexes.ASM_MTSPR && op.SPR == Gekko.XER)
                    writesXer = true;
                if (op.Index is Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC)
                {
                    // The return walk and the native link use this same CFG edge.
                    uint targetPc = X86ControlFlowRules.DirectTarget(pc, in op);
                    int target = scan.IndexOf(targetPc);
                    compileBranches[i] = (targetPc, target);
                    if (target >= 0)
                    {
                        leader[target] = jumpTarget[target] = true;
                        // The local backedge already identifies the loop for GPR scoring.
                        if (target <= i) weights.Slice(target, i - target + 1).Fill(4);
                    }
                }
                if (op.Index is Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR)
                    compileReturns[i] = (-1, -1);
                if (i + 1 == span) continue;
                bool sequential = scan.Addresses[i + 1] == unchecked(pc + 4);
                if (X86ControlFlowRules.IsBranch(op.Index))
                {
                    leader[i + 1] = true;
                    if (op.LK != 0 && sequential) jumpTarget[i + 1] = true;
                }
                else if (!sequential || X86ControlFlowRules.IsTerminalForCFG(in op, pc))
                    leader[i + 1] = true;
            }

            // Consecutive LFS pairs selecting the smaller/larger operand
            // into the first array. Keep every scalar entry for other CFG
            // edges and for the original fault and unordered paths.
            Span<byte> selections = stackalloc byte[span];
            selections.Clear();
            for (int i = 0; i + 14 < span && !FpCompareTraps; i++)
            {
                ref readonly Assembly.ICacheEntry a = ref scan.Instructions[i];
                if (a.Index != Assembly.OpIndexes.ASM_LFS) continue;
                ref readonly Assembly.ICacheEntry b = ref scan.Instructions[i + 1];
                if (b.Index != Assembly.OpIndexes.ASM_LFS || a.Rd == b.Rd) continue;
                int bit = scan.Instructions[i + 3].BI;
                if ((bit & 3) > 1) continue;

                int lanes = 0;
                for (int j = i; lanes < 4 && j + 7 < span; j += 7)
                {
                    var ops = scan.Instructions.AsSpan(j, 7);
                    if (ops[0].Index != Assembly.OpIndexes.ASM_LFS || ops[0].Ra != a.Ra ||
                        ops[0].Rd != a.Rd || ops[0].Displacement != a.Displacement + lanes * 4) break;
                    if (ops[1].Index != Assembly.OpIndexes.ASM_LFS || ops[1].Ra != b.Ra ||
                        ops[1].Rd != b.Rd || ops[1].Displacement != b.Displacement + lanes * 4) break;
                    if (ops[2].Index is not (Assembly.OpIndexes.ASM_FCMPU or Assembly.OpIndexes.ASM_FCMPO) ||
                        ops[2].Ra != a.Rd || ops[2].Rb != b.Rd || (ops[2].Rd >> 2) != (bit >> 2)) break;
                    if (ops[3].Index != Assembly.OpIndexes.ASM_BC || (ops[3].BO & 28) != 4 ||
                        ops[3].BI != bit || ops[3].LK != 0 || compileBranches[j + 3].Index != j + 5 ||
                        ops[4].Index != Assembly.OpIndexes.ASM_B || ops[4].LK != 0 ||
                        compileBranches[j + 4].Index != j + 6) break;
                    if (ops[5].Index != Assembly.OpIndexes.ASM_FMR || ops[5].Record != 0 ||
                        ops[5].Rd != a.Rd || ops[5].Rb != b.Rd ||
                        ops[6].Index != Assembly.OpIndexes.ASM_STFS || ops[6].Rd != a.Rd ||
                        ops[6].Ra != a.Ra || ops[6].Displacement != ops[0].Displacement) break;
                    int k = j;
                    while (k < j + 7 && scan.Retained[k] && scan.Addresses[k + 1] == scan.Addresses[k] + 4) k++;
                    if (k != j + 7 || !scan.Retained[k]) break;
                    lanes++;
                }
                if (lanes < 2) continue;
                selections[i] = (byte)lanes;
                leader[i] = true;
                int resume = i + lanes * 7;
                leader[resume] = jumpTarget[resume] = true;
                i = resume - 1;
            }

            X64Emitter emitter = chainEmitter;
            emitter.BeginChain();
            emitter.RelativeChainLink = true;
            emitter.LinkPage = scan.Address >> 12;
            // The linked entry precedes the head entry (see EmitLinkedEntry).
            compileLink = compileLink with { Selection = PageSelection(compileLink) };
            if (compileLink.Selection == 0)
            {
                executableArenaFull = true;
                cpu.LastError = $"Gekko JIT exit cells exhausted at 0x{scan.Address:X8}.";
                return Gekko.HardwareUnavailable;
            }
            emitter.EmitLinkedEntries(compileLink);
            if (IsIdleLoop(scan.Address)) emitter.EmitIdleCheck(scan.Address);
            for (int gqr = 0; gqr < 8; gqr++) emitter.GqrValues[gqr] = cpu.SPr[912 + gqr];
            // XER.SO can change inside a block only through MTSPR XER.
            emitter.SoAssumed = JITx86_Gekko.SoAssumedClear && !writesXer;
            emitter.CachedGpr = ChooseCachedGpr(scan, weights);
            uint cachedBit = emitter.CachedGpr >= 0 ? 1u << emitter.CachedGpr : 0;
            int[] codeOffsets = compileOffsets;
            Array.Fill(codeOffsets, -1, 0, span);
            var jumps = compileJumps;
            jumps.Clear();
            var dynamicBranchJumps = compileDynamicJumps;
            dynamicBranchJumps.Clear();
            bool tableCheckCell = false;
            var backwardReturns = compileBackwardReturns;
            backwardReturns.Clear();
            var backedges = compileBackedges;
            backedges.Clear();
            int[]? instructionNative = EnableTraceLog ? new int[span] : null;
            int[]? instructionBytes = EnableTraceLog ? new int[span] : null;
            int compiled = 0;
            int nextSectionIndex = -1;

            void Link((uint Pc, int Index) edge, int from, bool sectionEnd = false)
            {
                var (pc, index) = edge;
                if (index >= 0)
                {
                    // The next emitted section is already the successor.
                    // Backedges still require the existing scheduler checks.
                    if (sectionEnd && index > from && index == nextSectionIndex) return;
                    if (index <= from)
                    {
                        // A byte-copy countdown can consume whole words on its
                        // taken edge. Only this edge has the preceding ADDIC.
                        // flags, so other branches must use the ordinary tail.
                        if (from == index + 3 && !leader[from] && scan.Addresses[from] == pc + 12 &&
                            scan.Addresses[index + 1] == pc + 4 && scan.Addresses[index + 2] == pc + 8 &&
                            scan.Instructions[index].Index == Assembly.OpIndexes.ASM_LBZU &&
                            scan.Instructions[index + 1].Index == Assembly.OpIndexes.ASM_STBU &&
                            scan.Instructions[index + 2].Index == Assembly.OpIndexes.ASM_ADDIC_ &&
                            scan.Instructions[from].Index == Assembly.OpIndexes.ASM_BC &&
                            scan.PollingWatchRegisters[from] < 0)
                        {
                            ReadOnlySpan<Assembly.ICacheEntry> copy = scan.Instructions.AsSpan(index, 4);
                            int source = copy[0].Ra, destination = copy[1].Ra;
                            int data = copy[0].Rd, counter = copy[2].Rd;
                            int step = copy[0].Displacement;
                            if (step is 1 or -1 && copy[1].Displacement == step &&
                                source != 0 && destination != 0 && source != destination &&
                                data == copy[1].Rd && data != source && data != destination &&
                                counter == copy[2].Ra && counter != source && counter != destination && counter != data &&
                                copy[2].Displacement == -1 && copy[3].BO == 4 && copy[3].BI == 2 && copy[3].LK == 0)
                            {
                                jumps.Add((emitter.EmitCfgBackedge(pc, cpu, -1, copy), index));
                                return;
                            }
                        }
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
            var sections = compileSections;
            sections.Clear();
            int firstSection = 0;
            for (int at = 0; at < span;)
            {
                if (at == entryIndex) firstSection = sections.Count;
                int end = at;
                while (end + 1 < span && !leader[end + 1]) end++;
                sections.Add((at, end));
                at = end + 1;
            }
            // Return prediction: the local call continuations each BCLR can
            // return to, found by walking every local callee over the block's
            // own edges (a nested call resumes at its continuation). At most
            // two per site are compared there; any other target takes the
            // site's exit cell and the block's local-target table.
            int[] walked = compileWalked;
            Array.Clear(walked, 0, span);
            int walkId = 0;
            for (int call = 0; call < span; call++)
            {
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[call];
                if (op.Index != Assembly.OpIndexes.ASM_B || op.LK == 0) continue;
                int continuation = call + 1;
                if (continuation == span || scan.Addresses[continuation] != unchecked(scan.Addresses[call] + 4)) continue;
                int callee = compileBranches[call].Index;
                if (callee < 0) continue;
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
                        int target = compileBranches[j].Index;
                        if (target >= 0) pending.Push(target);
                        if (at.Index == Assembly.OpIndexes.ASM_BC && (at.BO & 20) != 20 && next >= 0) pending.Push(next);
                        continue;
                    }
                    if (at.Index is Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR)
                    {
                        if (at.Index == Assembly.OpIndexes.ASM_BCLR && at.LK == 0)
                        {
                            ref var known = ref compileReturns[j];
                            if (known.First < 0) known.First = continuation;
                            else if (known.First != continuation && known.Second < 0) known.Second = continuation;
                        }
                        if ((at.LK != 0 || (at.BO & 20) != 20) && next >= 0) pending.Push(next);
                        continue;
                    }
                    if (next >= 0 && !X86ControlFlowRules.IsTerminalForCFG(in at, pc)) pending.Push(next);
                }
            }
            int previousLast = -1;
            sbyte[] slotOf = compileSlots;
            Array.Fill(slotOf, (sbyte)-1, 0, span);
            Span<int> slotEnd = stackalloc int[X64Emitter.MemorySlots], slotFloor = stackalloc int[X64Emitter.MemorySlots];
            slotEnd.Fill(-1);
            for (int sectionNo = 0; sectionNo < sections.Count; sectionNo++)
            {
                var (first, last) = sections[(sectionNo + firstSection) % sections.Count];
                nextSectionIndex = sectionNo + 1 < sections.Count
                    ? sections[(sectionNo + firstSection + 1) % sections.Count].First : -1;
                // The head loads the cached GPR; local jumps to the entry
                // section land after the load (EBP is already current).
                if (sectionNo == 0) emitter.LoadCachedGpr();
                codeOffsets[first] = emitter.Length;
                // Sections are emitted in address order, starting at the head.
                // The preceding section can supply its FP guards and run state
                // only if no branch, return or external entry reaches this label.
                bool fallThroughOnly = !jumpTarget[first] && previousLast >= 0 &&
                    previousLast + 1 == first && scan.Addresses[previousLast] + 4 == scan.Addresses[first];
                emitter.BeginCfgSection(fallThroughOnly);
                // The block head is the only external entry: one SO guard.
                if (sectionNo == 0) emitter.EmitSoGuard(scan.Address);
                if (selections[first] != 0)
                {
                    int lanes = selections[first];
                    int patch = emitter.EmitFloatingSelection(scan.Instructions.AsSpan(first, 4), lanes, scan.Addresses[first]);
                    jumps.Add((patch, first + lanes * 7));
                }
                int inSection = 0;
                bool aborted = false;
                if (!fallThroughOnly) slotEnd.Fill(-1);
                // The instructions reached only through this section: a slot
                // group runs on past a branch not taken.
                int slotLimit = last;
                for (int next = sectionNo + 1; next < sections.Count && slotLimit - last < X64Emitter.MaxSlotDistance; next++)
                {
                    var (from, to) = sections[(next + firstSection) % sections.Count];
                    if (from != slotLimit + 1 || jumpTarget[from] || scan.Addresses[slotLimit] + 4 != scan.Addresses[from]) break;
                    slotLimit = to;
                }
                emitter.TrackAddresses(scan.Instructions, first, slotLimit);
                uint fprReads = 0;
                for (int i = slotLimit; i >= first; i--)
                {
                    compileFprReads[i] = fprReads;
                    ref readonly Assembly.ICacheEntry reader = ref scan.Instructions[i];
                    fprReads = fprReads & ~FprWrites(in reader) | FprReads(in reader);
                }
                for (int i = first; i <= last; i++)
                {
                    Assembly.ICacheEntry op = scan.Instructions[i];
                    uint pc = scan.Addresses[i];
                    int before = emitter.Length;
                    // Separated same-base accesses: one translation in the
                    // first, a slot test in each other one.
                    if (slotOf[i] < 0)
                    {
                        int free = 0;
                        while (free < slotEnd.Length && slotEnd[free] >= i) free++;
                        if (free < slotEnd.Length && emitter.PlanSlotGroup(scan.Instructions, i, last, slotLimit, slotMembers,
                            slotOf, out slotFloor[free], out int slotSpan, out bool slotStores))
                        {
                            foreach (int member in slotMembers) slotOf[member] = (sbyte)free;
                            slotEnd[free] = slotMembers[^1];
                            emitter.EmitSlotGroupHeader(scan.Instructions, scan.Addresses, slotMembers, free, slotFloor[free], slotSpan,
                                slotStores, inSection);
                        }
                    }
                    if (slotOf[i] >= 0)
                    {
                        int slot = slotOf[i];
                        bool pair = i < last && slotOf[i + 1] == slot && emitter.IsWidePairedLoad(in op, in scan.Instructions[i + 1]);
                        emitter.FprReadLater = compileFprReads[pair ? i + 1 : i];
                        emitter.EmitSlotMember(scan.Instructions, scan.Addresses, i, slot, slotFloor[slot], pair, inSection);
                        scan.Emitted[i] = true;
                        if (pair)
                        {
                            scan.Emitted[++i] = true;
                            compiled++;
                            inSection++;
                        }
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
                        emitter.FprReadLater = compileFprReads[i + group - 1];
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
                    emitter.NextPairedResult = false;
                    emitter.ForwardPairedStorePc = uint.MaxValue;
                    if ((op.Raw32 >> 26) == 4 && op.Record == 0)
                    {
                        // The adjacent arithmetic instruction already has the
                        // same FP and PSE guards. Without traps it replaces
                        // FPRF before any observer, but keeps all sticky flags.
                        if (i < last && !X64Emitter.FpOperationTraps(op.Index))
                            emitter.NextPairedResult = scan.Instructions[i + 1].Index is
                                Assembly.OpIndexes.ASM_PS_ADD or Assembly.OpIndexes.ASM_PS_SUB or
                                Assembly.OpIndexes.ASM_PS_MUL or Assembly.OpIndexes.ASM_PS_DIV or
                                Assembly.OpIndexes.ASM_PS_MULS0 or Assembly.OpIndexes.ASM_PS_MULS1 or
                                Assembly.OpIndexes.ASM_PS_MADD or Assembly.OpIndexes.ASM_PS_MSUB or
                                Assembly.OpIndexes.ASM_PS_NMADD or Assembly.OpIndexes.ASM_PS_NMSUB or
                                Assembly.OpIndexes.ASM_PS_MADDS0 or Assembly.OpIndexes.ASM_PS_MADDS1;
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
                    // FCMP; BC to FMR; B past FMR. Both arms retire one
                    // instruction before the same forward join. Keep the two
                    // original entries for branches arriving from elsewhere.
                    emitter.ConditionalFmrDestination = -1;
                    if (op.Index == Assembly.OpIndexes.ASM_BC && i > first && i + 3 < span &&
                        (op.BO & 20) == 4 && op.LK == 0 && !FpCompareTraps &&
                        scan.Instructions[i - 1].Index is Assembly.OpIndexes.ASM_FCMPO or Assembly.OpIndexes.ASM_FCMPU &&
                        (scan.Instructions[i - 1].Rd >> 2) == (op.BI >> 2) &&
                        compileBranches[i].Index == i + 2 &&
                        scan.Addresses[i + 1] == pc + 4 && scan.Addresses[i + 2] == pc + 8 &&
                        scan.Addresses[i + 3] == pc + 12 &&
                        scan.Retained[i + 1] && scan.Retained[i + 2] && scan.Retained[i + 3])
                    {
                        ref readonly Assembly.ICacheEntry skip = ref scan.Instructions[i + 1];
                        ref readonly Assembly.ICacheEntry move = ref scan.Instructions[i + 2];
                        if (skip.Index == Assembly.OpIndexes.ASM_B && skip.LK == 0 &&
                            compileBranches[i + 1].Index == i + 3 &&
                            move.Index == Assembly.OpIndexes.ASM_FMR && move.Record == 0)
                        {
                            emitter.ConditionalFmrDestination = move.Rd;
                            emitter.ConditionalFmrSource = move.Rb;
                        }
                    }
                    emitter.FprReadLater = compileFprReads[i];
                    emitter.NextGprReads = i < last ? GprReads(in scan.Instructions[i + 1]) : 0;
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
                previousLast = aborted ? -1 : last;
                if (aborted) continue;

                ref readonly Assembly.ICacheEntry tail = ref scan.Instructions[last];
                uint lastPC = scan.Addresses[last];
                uint nextPc = unchecked(lastPC + 4);
                int nextIndex = last + 1 == span ? 0 : last + 1;
                var fallthrough = (nextPc, scan.Addresses[nextIndex] == nextPc ? nextIndex : -1);
                if (tail.Index is Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC or
                    Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR)
                {
                    // The branch body retired the section and emitted its tests.
                    if (emitter.BranchTerminal) { }
                    else if (emitter.ConditionalFmrDestination >= 0)
                    {
                        Link((lastPC + 12, last + 3), last, sectionEnd: true);
                    }
                    else if (tail.Index == Assembly.OpIndexes.ASM_B)
                    {
                        Link(compileBranches[last], last, sectionEnd: true);
                    }
                    else
                    {
                        var notTaken = emitter.BranchFails;
                        if (tail.Index == Assembly.OpIndexes.ASM_BC)
                        {
                            int jumpAt = emitter.Length, jumpCount = jumps.Count;
                            Link(compileBranches[last], last, sectionEnd: notTaken.Count == 0);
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
                            var returns = compileReturns[last];
                            bool predicted = returns.First >= 0;
                            if (predicted)
                            {
                                PredictReturn(returns.First);
                                if (returns.Second >= 0) PredictReturn(returns.Second);
                            }
                            tableCheckCell |= predicted;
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
                    if (tail.Index is Assembly.OpIndexes.ASM_DCBI or Assembly.OpIndexes.ASM_TLBSYNC)
                        Link(fallthrough, last, sectionEnd: true);
                    else if (tail.Index == Assembly.OpIndexes.ASM_ISYNC)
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
                    emitter.EmitCfgTableExit(tableCheckCell);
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
            emitter.BeginColdCode();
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
            if (!CommitLinks(linkSites.Count))
            {
                executableArenaFull = true;
                cpu.LastError = $"Gekko JIT exit cells exhausted at 0x{scan.Address:X8}.";
                return Gekko.HardwareUnavailable;
            }
            int coldAt = emitter.ColdAt;
            nint code = AllocateCode(coldAt, false), cold = code == 0 ? 0 : AllocateCode(emitter.CodeBytes - coldAt, true);
            nint Place(int at) => at < coldAt ? code + at : cold + (at - coldAt);
            if (cold == 0) code = 0;
            else
            {
                ReadOnlySpan<byte> bytes = emitter.FinishCode((int)(cold - code) - coldAt);
                bytes[..coldAt].CopyTo(new Span<byte>((void*)code, coldAt));
                bytes[coldAt..].CopyTo(new Span<byte>((void*)cold, bytes.Length - coldAt));
                foreach (var jump in emitter.HandlerJumps)
                    *(int*)Place(jump.At) = checked((int)(SlowHandlers[jump.Handler] - (Place(jump.At) + 4)));
                foreach (var constant in emitter.ConstantRefs)
                    *(int*)Place(constant.At) = checked((int)(QuantConstants + constant.Offset - (Place(constant.At) + 4)));
                foreach (int at in linkSites)
                {
                    nint cell = linkCells + (nint)linkCellsUsed++ * LinkCellBytes;
                    ResetCell(cell, far: false);
                    *(int*)Place(at) = checked((int)(cell - (Place(at) + 4)));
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
