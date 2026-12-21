using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private sealed class SharedCFG
        {
            internal uint[] Bytes = [];
            internal byte[] Values = [];
            internal uint[] Context = [];
            internal BlockDependency Dependency;
            internal nint Head, PrimaryEntry;
            internal int Count;
            internal uint CrossPagePC;
            internal int CrossPageLength;
            internal bool SameContent(SharedCFG other) =>
                Count == other.Count && CrossPagePC == other.CrossPagePC && CrossPageLength == other.CrossPageLength &&
                Bytes.AsSpan().SequenceEqual(other.Bytes) && Values.AsSpan().SequenceEqual(other.Values) &&
                Context.AsSpan().SequenceEqual(other.Context);
        }
        // Retained versions per section key. A recompile of unchanged bytes
        // replaces its equal version; code that keeps changing keeps only the
        // newest few, so the compiler-miss lookup stays bounded.
        private const int SectionVersions = 8;
        private readonly record struct SectionKey(uint PC, uint Physical, uint Mode, uint FP);
        private readonly record struct SharedSection(SharedCFG Graph, nint Entry, Assembly.ICacheEntry Instruction, int Prefix);
        private static readonly Dictionary<SectionKey, List<SharedSection>> sharedSections = new();

        // Compiler-only retained entries. Unpublishing an instruction head is
        // necessary when its assumptions change; it does not erase the code
        // in the executable arena. Republish only when the complete original
        // instruction bytes and emission context match again. No lookup or
        // validation is added to the published native execution path.
        private static bool FindCFGSection(uint pc, uint physical, out SharedSection section, bool executing = false)
        {
            section = default;
            uint mode = cpu.CR0 & 0x80000001u;
            uint fp = (cpu.CR0 & 14) | (cpu.CR4 & 0x200);
            uint* context = stackalloc uint[27];
            bool captured = false;
            byte* crossingBytes = stackalloc byte[Assembly.MaximumLength];
            uint* crossingPhysical = stackalloc uint[Assembly.MaximumLength];
            // This is a compiler-miss lookup only. An integer graph may be
            // reused under either FP state; a graph must not be discarded just
            // because an unrelated segment was changed in the meantime.
            bool found = false;
            for (int pass = 0; pass < 2 && !found; pass++)
            {
                if (!sharedSections.TryGetValue(new(pc, physical, mode, pass == 0 ? fp : uint.MaxValue), out var versions))
                    continue;
                if (!captured) { CaptureTailContext(context); captured = true; }
                for (int i = versions.Count - 1; i >= 0; i--)
                {
                    SharedSection candidate = versions[i];
                    SharedCFG cached = candidate.Graph;
                    if (context[2] != cached.Context[2]) continue;
                    bool matches = true;
                    for (int segment = 0; segment < 6 && matches; segment++)
                    {
                        if ((cached.Dependency.Segments & (1 << segment)) == 0) continue;
                        for (int field = 0; field < 4; field++)
                            if (context[3 + segment * 4 + field] != cached.Context[3 + segment * 4 + field])
                            { matches = false; break; }
                    }
                    if (!matches) continue;
                    if (cached.CrossPageLength != 0)
                    {
                        // The executing head fetches its whole instruction, as
                        // the compiler would: a flushed TLB entry for the second
                        // page is refilled. Off-path discovery reads the TLB only.
                        int faultCode = state->PageFaultCode;
                        string lastError = cpu.LastError;
                        int available = cpu.memory.Fetch(cached.CrossPagePC, crossingBytes, crossingPhysical, executing);
                        state->PageFaultCode = faultCode;
                        cpu.LastError = lastError;
                        if (available < cached.CrossPageLength) continue;
                        for (int j = 0; j < cached.CrossPageLength; j++)
                            if (crossingPhysical[j] != cached.Bytes[j] || crossingBytes[j] != cached.Values[j])
                            { matches = false; break; }
                        if (!matches) continue;
                    }
                    // A live primary still owns all its instruction bytes.
                    // Otherwise validate every byte before republishing.
                    if (((JitHead*)cached.Head)->x86DelegatePtr != cached.PrimaryEntry)
                    {
                        for (int j = 0; j < cached.Bytes.Length; j++)
                        {
                            uint address = cached.Bytes[j];
                            byte value = address >= RAM.FLASH_BASE
                                ? ((byte*)state->FlashBacking)[address - RAM.FLASH_BASE]
                                : ((byte*)state->MainRAM)[address];
                            if (value != cached.Values[j]) { matches = false; break; }
                        }
                    }
                    if (!matches) continue;
                    section = candidate; found = true; break;
                }
            }
            return found;
        }

        private static bool ReuseCFGSection(uint pc, uint physical, out nint entry)
        {
            entry = 0;
            // The pools are refilled only by a full code-cache reset (Compile).
            if (JitPoolsLow() || !FindCFGSection(pc, physical, out SharedSection section, executing: true)) return false;
            SharedCFG graph = section.Graph;
            // An interior instruction entry gets its own small stub that
            // refunds the section's static prefix and restores live flags,
            // so every published entry is an ordinary prefix-0 entry that
            // block links and the target cache can enter directly.
            nint published = section.Entry;
            int prefix = section.Prefix;
            if (prefix != 0 && EmitPrefixStub(prefix, section.Entry, out nint stub)) { published = stub; prefix = 0; }
            JitHead* head = AllocateHead(physical);
            Unpublish(head);
            head->Generation++;
            foreach (uint address in graph.Bytes)
                AddOwner(CodeEntry(address), head);
            head->virtualPC = pc;
            head->x86Count = graph.Count;
            head->EntryPrefix = prefix;
            head->cacheValid = head->isBlockHead = head->isBlockJit = 1;
            if (head->x86DelegatePtr != 0 && head->x86DelegatePtr != published) AdvanceLinkGeneration();
            head->x86DelegatePtr = published;
            BlockDependency dep = graph.Dependency;
            dep.Entry = published;
            dependencies[(nint)head] = dep;
            PublishDependency((nint)head, dep);
            SelectCache(pc, physical);
            entry = published;
            CFGReuses++;
            return true;
        }

        private static bool EmitPrefixStub(int prefix, nint target, out nint stub)
        {
            stub = 0;
            X64Emitter emitter = new(used, link, labels, cpu);
            emitter.EmitPrefixStub(prefix, (int)(target - arena));
            int length = Align(emitter.Length);
            if (length > CodeLimit - used || !Publish(emitter, used)) return false;
            stub = arena + used;
            used += length;
            return true;
        }

        private static void RememberCFGSections(JitHead* head, uint pc, X64Emitter emitter)
        {
            // Scanner emits a single instruction when its bytes cross a page.
            // Retain that entry with its full byte-to-physical mapping; ordinary
            // same-page graphs still need only their existing primary key.
            int crossingLength = 0;
            if (cpu.Paging)
            {
                uint page = pc >> 12, physicalPage = sourceBytes[0] >> 12;
                if (retainedCount == 1 && (pc & 4095) + decoded[0].Instruction.Length > 4096)
                    crossingLength = decoded[0].Instruction.Length;
                else
                {
                    for (int i = 0; i < retainedCount; i++)
                    {
                        uint address = instructionPC[i];
                        if ((address >> 12) != page ||
                            ((address + (uint)decoded[i].Instruction.Length - 1) >> 12) != page) return;
                    }
                    for (int i = 0; i < byteCount; i++)
                        if ((sourceBytes[i] >> 12) != physicalPage) return;
                }
            }
            // Nonpaged graphs use the fixed physical mapping established by
            // Scan, so retaining multiple pages requires no TLB assumption.
            uint* context = stackalloc uint[27];
            CaptureTailContext(context);
            BlockDependency dep = dependencies[(nint)head];
            context[0] &= 0x80000001u | (dep.FP ? 14u : 0u);
            context[1] &= dep.FP ? 0x200u : 0u;
            SharedCFG graph = new() { Bytes = sourceBytes.AsSpan(0, byteCount).ToArray(),
                Values = new byte[byteCount], Context = new ReadOnlySpan<uint>(context, 27).ToArray(),
                Count = retainedCount, Dependency = dep, Head = (nint)head, PrimaryEntry = dep.Entry,
                CrossPagePC = pc, CrossPageLength = crossingLength };
            for (int i = 0; i < byteCount; i++)
            {
                uint address = graph.Bytes[i];
                graph.Values[i] = address >= RAM.FLASH_BASE
                    ? ((byte*)state->FlashBacking)[address - RAM.FLASH_BASE]
                    : ((byte*)state->MainRAM)[address];
            }
            for (int i = 0; i < retainedCount; i++)
                if (emitter.CFGPrefix(i) >= 0)
                {
                    SectionKey key = new(instructionPC[i], decoded[i].Physical, cpu.CR0 & 0x80000001u,
                        dep.FP ? (cpu.CR0 & 14) | (cpu.CR4 & 0x200) : uint.MaxValue);
                    if (!sharedSections.TryGetValue(key, out var versions))
                        sharedSections.Add(key, versions = new());
                    for (int v = versions.Count - 1; v >= 0; v--)
                        if (versions[v].Graph == graph || versions[v].Graph.SameContent(graph)) versions.RemoveAt(v);
                    if (versions.Count >= SectionVersions) versions.RemoveAt(0);
                    versions.Add(new(graph, arena + emitter.CFGSectionAddress(i), decoded[i].Instruction, emitter.CFGPrefix(i)));
                }
        }

        private static void SelectCache(uint pc, uint physical)
        {
            bool rom = physical >= RAM.FLASH_BASE;
            uint index = rom ? physical - RAM.FLASH_BASE : physical;
            state->GlobalIndex = index;
            state->GlobalBaseAddress = unchecked(pc - index);
            state->EXECRAM = rom ? state->FlashBacking : state->MainRAM;
            state->ICache = rom ? state->ROMCache : state->RAMCache;
            state->MappingValid = 1;
        }

        // The existing split-access and single-step recovery paths retain
        // native entries in the already reserved 1 MiB region. The physical
        // ICache byte points to its two optional entries, not a managed map.
        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct TailCode
        {
            [FieldOffset(0)] public nint Entry;
            [FieldOffset(8)] public uint PC;
            [FieldOffset(12)] public uint Length;
            [FieldOffset(16)] public fixed uint Context[27];
            [FieldOffset(124)] public fixed byte Bytes[15];
        }
        private static int tailUsed;

        private static void ClearTailCode()
        {
            state->RecoveryGeneration++;
            tailUsed = 0;
        }

        private static void CaptureTailContext(uint* context)
        {
            context[0] = cpu.CR0 & 0x80000001u;
            context[1] = 0;
            context[2] = (state->NativeFirmware != 0 ? 1u : 0u) |
                (state->NativeROMReady != 0 ? 2u : 0u) | (cpu.NativeDataAligned ? 4u : 0u);
            // Exactly the cached assumptions used by the existing emitter.
            // FS/GS bases and non-CS/SS selectors are loaded dynamically.
            for (int i = 0; i < 24; i++)
            {
                int segment = i >> 2, field = i & 3;
                context[i + 3] = (segment != 1 && segment != 2 && field == 0) ||
                    (segment >= 4 && field == 1) ? 0 : state->Segment[i];
            }
        }

        private static int Compile(uint pc, bool tail, out nint entry, bool split = false, bool singleStep = false)
        {
            entry = 0;
            byte* bytes = stackalloc byte[Assembly.MaximumLength];
            uint* physical = stackalloc uint[Assembly.MaximumLength];
            int result = Scan(pc, tail, split, singleStep, bytes, physical);
            if (result < 0)
                return result;
            int count = retainedCount;
            JitHead* recoveryHead = null;
            nint* pair = null;
            bool newPair = false;
            int offset = used;
            if (tail)
            {
                recoveryHead = AllocateHead(decoded[0].Physical);
                ulong key = recoveryHead->RecoveryKey;
                newPair = (uint)(key >> 32) != state->RecoveryGeneration || (uint)key == 0;
                if (!newPair)
                {
                    // Fetch may have refilled an instruction translation. A
                    // translation miss must not force emission of existing code.
                    entry = ((delegate* unmanaged<CPU.RuntimeState*, nint>)NativeCold.LookupRecovery)(state);
                    if (entry != 0) return 0;
                    pair = (nint*)(state->RecoveryBase + (int)((uint)key - 1));
                }
                offset = TailOffset + tailUsed + (newPair ? 16 : 0);
            }
            X64Emitter emitter = EmitBlock(offset, pc, tail, split);
            int codeLength = Align(emitter.Length);
            int length = codeLength + (tail ? sizeof(TailCode) + (newPair ? 16 : 0) : 0);
            if (tail && length > TailSize - tailUsed)
            {
                // Recovery code has no direct incoming CFG links. The native
                // frame is in the shared Recompile edge, so this whole region
                // may be recycled without touching ordinary compiled code.
                if (codeLength + sizeof(TailCode) + 16 > TailSize)
                    return Error("Xbox native tail exceeds its executable allocation.");
                ClearTailCode();
                TailResets++;
                newPair = true;
                offset = TailOffset + 16;
                emitter = EmitBlock(offset, pc, tail, split);
                codeLength = Align(emitter.Length);
                length = codeLength + sizeof(TailCode) + 16;
                if (length > TailSize)
                    return Error("Xbox native tail exceeds its executable allocation.");
            }
            if (!tail && (length > CodeLimit - used || JitPoolsLow()))
            {
                ArenaResets++;
                Invalidate();
                RefreshCompileContext();
                offset = used;
                emitter = EmitBlock(offset, pc, tail, split);
                length = Align(emitter.Length);
                if (length > CodeLimit - used)
                    return Error("Xbox native block exceeds its executable allocation.");
                SelectCache(pc, sourceBytes[0]);
                for (int i = 0; i < count; i++)
                    MarkCode(decoded[i].Physical);
            }
            if (!Publish(emitter, offset))
                return Error("Xbox native block publication failed.");
            entry = arena + offset;
            if (tail)
            {
                // The metadata is published only after its emitted entry is
                // complete. All records are inside the existing tail region.
                if (newPair)
                {
                    pair = (nint*)(state->RecoveryBase + tailUsed);
                    pair[0] = pair[1] = 0;
                }
                TailCode* record = (TailCode*)(entry + codeLength);
                *record = default;
                record->Entry = entry;
                record->PC = pc;
                record->Length = decoded[0].Instruction.Length;
                CaptureTailContext(record->Context);
                new ReadOnlySpan<byte>(bytes, (int)record->Length).CopyTo(new Span<byte>(record->Bytes, (int)record->Length));
                pair[split ? 0 : 1] = (nint)record;
                if (newPair)
                    recoveryHead->RecoveryKey = ((ulong)state->RecoveryGeneration << 32) | (uint)(tailUsed + 1);
                tailUsed += length;
                TransientCompiles++;
                if (split) SplitCompiles++; else StepCompiles++;
            }
            else
            {
                BlockCompiles++;
                if (!emittedHeads.Add(((ulong)pc << 32) | sourceBytes[0])) RepeatedHeadCompiles++;
                EmittedInstructions += (uint)count;
                if (count == 1) SingleInstructionCompiles++;
                int sectionLength = 0;
                for (int i = 0; i < count; i++)
                {
                    if (sectionStarts[i] && sectionLength != 0)
                    {
                        EmittedSections++;
                        if (sectionLength == 1) SingleInstructionSections++;
                        LargestSection = Math.Max(LargestSection, sectionLength);
                        sectionLength = 0;
                    }
                    sectionLength++;
                }
                EmittedSections++;
                if (sectionLength == 1) SingleInstructionSections++;
                LargestSection = Math.Max(LargestSection, sectionLength);
                NativeBytes += (ulong)emitter.Length;
                GuestBytes += (ulong)byteCount;
                JitHead* head = AllocateHead(sourceBytes[0]);
                Unpublish(head);
                head->Generation++;
                RegisterBlockOwners(head, byteCount);
                head->virtualPC = pc;
                head->x86Count = count;
                head->EntryPrefix = 0;
                head->cacheValid = head->isBlockHead = head->isBlockJit = 1;
                if (head->x86DelegatePtr != 0 && head->x86DelegatePtr != entry) AdvanceLinkGeneration();
                head->x86DelegatePtr = entry;
                RegisterDependencies(head, entry, pc, emitter);
                // A hook exit block is never a reusable CFG section.
                if (!hookHead) RememberCFGSections(head, pc, emitter);
                used += length;
            }
            return 0;
        }

        private static X64Emitter EmitBlock(int offset, uint pc, bool tail, bool split)
        {
            X64Emitter emitter = new(offset, link, labels, cpu);
            ComputeGraphLiveness(tail);
            emitter.ConfigureCFG(instructionPC, sectionStarts, retainedCount, tail, flagsLiveIn);
            emitter.HeadPC = pc;
            emitter.IdleLoops = split ? null : FindIdleLoops(tail);
            if (!split)
            {
                emitter.CallIdleLoops = FindCallIdleLoops(tail, out HashSet<uint>? callHeads, out HashSet<uint>? callExits);
                emitter.CallIdleHeads = callHeads; emitter.CallIdleExits = callExits;
            }
            if (!tail)
            {
                emitter.HeadSlot = (nint)AllocateHead(sourceBytes[0]);
                emitter.BlockEntry = arena + offset;
            }
            int head = Array.BinarySearch(instructionPC, 0, retainedCount, pc);
            // Emit the actual head first, then the other CFG sections. No
            // trampoline at the native entry and no runtime CFG dispatcher.
            EmitSections(emitter, head, retainedCount, tail, split);
            EmitSections(emitter, 0, head, tail, split);
            emitter.EndSection(); // cold exits follow all hot CFG sections
            emitter.PatchCFG();
            emitter.CompactBranches();
            return emitter;
        }

        private static readonly int[] groupRole = new int[DefaultLinearScanLimit], groupMin = new int[DefaultLinearScanLimit], groupMax = new int[DefaultLinearScanLimit];
        private static readonly bool[] groupWrite = new bool[DefaultLinearScanLimit];
        // Memory groups of one section (X64Emitter.GroupRole): runs of
        // candidates on the same base register, ended by an instruction that
        // writes it, spanning at most 1 KiB of displacements.
        private static void PlanMemoryGroups(X64Emitter emitter, int start, int stop)
        {
            Array.Clear(groupRole, start, stop - start);
            for (int i = start; i < stop;)
            {
                if (!emitter.GroupCandidate(decoded[i].Instruction, out int baseRegister, out int displacement, out int size, out int written))
                { i++; continue; }
                int last = i, low = displacement, high = displacement + size;
                bool write = decoded[i].Instruction.WritesMemory != 0;
                while (written != baseRegister)
                {
                    // Register-only instructions that keep the base may lie between members.
                    int next = last + 1;
                    while (next < stop && X64Emitter.GroupTransparent(decoded[next].Instruction, out int between) && between != baseRegister) next++;
                    if (next >= stop ||
                        !emitter.GroupCandidate(decoded[next].Instruction, out int nextBase, out int nextDisplacement, out int nextSize, out int nextWritten) ||
                        nextBase != baseRegister ||
                        Math.Max(high, nextDisplacement + nextSize) - Math.Min(low, nextDisplacement) > 1024) break;
                    for (int k = last + 1; k < next; k++) groupRole[k] = 3;
                    last = next;
                    groupRole[last] = 2;
                    low = Math.Min(low, nextDisplacement); high = Math.Max(high, nextDisplacement + nextSize);
                    write |= decoded[last].Instruction.WritesMemory != 0;
                    written = nextWritten;
                }
                if (last > i)
                {
                    groupRole[i] = 1;
                    for (int k = i; k <= last; k++) groupWrite[k] = write;
                    groupMin[i] = low - displacement; groupMax[i] = high - displacement;
                }
                i = last + 1;
            }
        }

        private static void EmitSections(X64Emitter emitter, int start, int end, bool tail, bool split)
        {
            while (start < end)
            {
                int stop = start + 1;
                while (stop < end && !sectionStarts[stop])
                    stop++;
                int count = stop - start;
                emitter.MarkCFGSection(start);
                emitter.BeginBlock(tail, split, flagsLiveIn[start] != 0);
                emitter.PollTarget = uint.MaxValue; emitter.PollLoads = null;
                // The loop's Jcc may end the section or continue into its exit.
                int back = start;
                while (!tail && back < stop && back - start < 12 && !ConditionalBranch(decoded[back].Instruction)) back++;
                if (!tail && back < stop && back - start < 12 && decoded[back].Instruction.Index == PX86.x86ia32.OpIndexes.ASM_JCC &&
                    cpu.BranchPC(instructionPC[back], decoded[back].Instruction) == instructionPC[start])
                {
                    var body = new Assembly.ICacheEntry[back - start + 1];
                    for (int i = 0; i < body.Length; i++) body[i] = decoded[start + i].Instruction;
                    emitter.PollLoads = PollingLoads(body, true);
                    if (emitter.PollLoads != null) { emitter.PollTarget = instructionPC[start]; emitter.PollCount = body.Length; }
                }
                if (hookHead && !tail && instructionPC[start] == hookPC)
                {
                    emitter.HookExit(hookPC);
                    start = stop;
                    continue;
                }
                if (!tail && !split) PlanMemoryGroups(emitter, start, stop);
                else Array.Clear(groupRole, start, stop - start);
                for (int i = start; i < stop; i++)
                {
                    // A group member reuses state from the previous instruction:
                    // never an interior entry.
                    if (i != start && groupRole[i] is not (2 or 3)) emitter.MarkCFGInstruction(i, i - start);
                    emitter.GroupRole = groupRole[i] is 1 or 2 ? groupRole[i] : 0; emitter.GroupWrite = groupWrite[i];
                    if (groupRole[i] == 1) { emitter.GroupRelMin = groupMin[i]; emitter.GroupRelMax = groupMax[i]; }
                    emitter.FlagsLiveIn = flagsLiveIn[i] != 0;
                    emitter.HasSectionSuccessor = i + 1 < stop;
                    emitter.InlineConditionalFallthrough = i + 1 < stop && ConditionalBranch(decoded[i].Instruction);
                    // Retirement prefixes belong to this native entry, never to the sorted CFG.
                    emitter.Instruction(decoded[i].Instruction, instructionPC[i], i - start);
                    emitter.GroupRole = 0;
                }
                Assembly.ICacheEntry last = decoded[stop - 1].Instruction;
                if (!X64Emitter.Terminal(last))
                    emitter.EndBlock(cpu.NextPC(instructionPC[stop - 1], last.Length), count);
                start = stop;
            }
        }
    }
}
