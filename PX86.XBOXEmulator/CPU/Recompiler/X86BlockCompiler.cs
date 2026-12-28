using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        // Compiler-only retained entries. Unpublishing an instruction head is
        // necessary when its assumptions change; it does not erase the code
        // in the executable arena. Republish only when the complete original
        // instruction bytes and emission context match again. No lookup or
        // validation is added to the published native execution path.
        private static bool FindCFGSection(uint pc, uint physical, out SharedSection section, bool executing = false)
        {
            section = default;
            uint mode = cpu.CR0 & 0x80000001u;
            uint version = SectionBuckets[Bucket(physical)];
            while (version != 0 && !Sections[version].Is(pc, physical, mode)) version = Sections[version].Next;
            if (version == 0) return false;
            uint* context = stackalloc uint[27];
            CaptureTailContext(context);
            byte* crossingBytes = stackalloc byte[Assembly.MaximumLength];
            uint* crossingPhysical = stackalloc uint[Assembly.MaximumLength];
            // This is a compiler-miss lookup only. A graph must not be discarded
            // just because an unrelated segment was changed in the meantime.
            for (; version != 0; version = Sections[version].Next)
            {
                SharedSection* candidate = Sections + version;
                if (!candidate->Is(pc, physical, mode)) continue;
                SharedCFG* cached = (SharedCFG*)StoreAt(candidate->Graph);
                if (context[2] != cached->Context[2]) continue;
                bool matches = true;
                for (int segment = 0; segment < 6 && matches; segment++)
                {
                    if ((cached->Segments & (1 << segment)) == 0) continue;
                    for (int field = 0; field < 4; field++)
                        if (context[3 + segment * 4 + field] != cached->Context[3 + segment * 4 + field])
                        { matches = false; break; }
                }
                if (!matches) continue;
                ReadOnlySpan<uint> addresses = SharedCFG.Bytes(cached);
                byte* values = SharedCFG.Values(cached);
                if (cached->CrossPageLength != 0)
                {
                    // The executing head fetches its whole instruction, as
                    // the compiler would: a flushed TLB entry for the second
                    // page is refilled. Off-path discovery reads the TLB only.
                    int faultCode = state->PageFaultCode;
                    string lastError = cpu.LastError;
                    int available = cpu.memory.Fetch(cached->CrossPagePC, crossingBytes, crossingPhysical, executing);
                    state->PageFaultCode = faultCode;
                    cpu.LastError = lastError;
                    if (available < cached->CrossPageLength) continue;
                    for (int j = 0; j < cached->CrossPageLength; j++)
                        if (crossingPhysical[j] != addresses[j] || crossingBytes[j] != values[j])
                        { matches = false; break; }
                    if (!matches) continue;
                }
                // A live primary still owns all its instruction bytes.
                // Otherwise validate every byte before republishing.
                if (((JitHead*)cached->Head)->x86DelegatePtr != cached->PrimaryEntry)
                {
                    for (int j = 0; j < addresses.Length; j++)
                    {
                        uint address = addresses[j];
                        byte value = address >= RAM.FLASH_BASE
                            ? ((byte*)state->FlashBacking)[address - RAM.FLASH_BASE]
                            : ((byte*)state->MainRAM)[address];
                        if (value != values[j]) { matches = false; break; }
                    }
                }
                if (!matches) continue;
                section = *candidate;
                return true;
            }
            return false;
        }

        private static bool ReuseCFGSection(uint pc, uint physical, out nint entry)
        {
            entry = 0;
            // The pools are refilled only by a full code-cache reset (Compile).
            if (JitPoolsLow() || !FindCFGSection(pc, physical, out SharedSection section, executing: true)) return false;
            SharedCFG* graph = (SharedCFG*)StoreAt(section.Graph);
            // An interior instruction entry gets its own small stub that
            // refunds the section's static prefix and restores live flags,
            // so every published entry is an ordinary prefix-0 entry that
            // block links and the target cache can enter directly.
            nint published = arena + section.Entry;
            int prefix = section.Prefix;
            if (prefix != 0 && EmitPrefixStub(prefix, published, out nint stub)) { published = stub; prefix = 0; }
            JitHead* head = AllocateHead(physical);
            Unpublish(head);
            head->Generation++;
            foreach (uint address in SharedCFG.Bytes(graph))
                AddOwner(CodeEntry(address), head);
            head->virtualPC = pc;
            head->x86Count = graph->Count;
            head->EntryPrefix = prefix;
            head->cacheValid = head->isBlockHead = head->isBlockJit = 1;
            if (head->x86DelegatePtr != 0 && head->x86DelegatePtr != published) AdvanceLinkGeneration();
            head->x86DelegatePtr = published;
            PublishDependency(head, published, graph->Segments, new(&graph->SecondaryPage, (int)graph->SecondaryPages));
            SelectCache(pc, physical);
            entry = published;
            CFGReuses++;
            return true;
        }

        private static bool EmitPrefixStub(int prefix, nint target, out nint stub)
        {
            stub = 0;
            X64Emitter emitter = blockEmitter.Begin(used, link, labels, cpu);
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
            context[1] = 0;
            uint offset = AllocateStore(SharedCFG.Size(byteCount));
            SharedCFG* graph = (SharedCFG*)StoreAt(offset);
            *graph = default;
            graph->Length = byteCount; graph->Count = retainedCount;
            graph->Head = (nint)head; graph->PrimaryEntry = head->x86DelegatePtr;
            graph->Segments = emitter.SegmentDependencies;
            graph->CrossPagePC = pc; graph->CrossPageLength = crossingLength;
            if (crossingLength != 0) { graph->SecondaryPage = unchecked(pc + (uint)crossingLength - 1) >> 12; graph->SecondaryPages = 1; }
            new ReadOnlySpan<uint>(context, 27).CopyTo(new Span<uint>(graph->Context, 27));
            sourceBytes.AsSpan(0, byteCount).CopyTo(new Span<uint>(graph + 1, byteCount));
            byte* values = SharedCFG.Values(graph);
            for (int i = 0; i < byteCount; i++)
            {
                uint address = sourceBytes[i];
                values[i] = address >= RAM.FLASH_BASE
                    ? ((byte*)state->FlashBacking)[address - RAM.FLASH_BASE]
                    : ((byte*)state->MainRAM)[address];
            }
            graph->References = 1; // held until its sections hold it
            for (int i = 0; i < retainedCount; i++)
                if (emitter.CFGPrefix(i) >= 0)
                    AddSection(instructionPC[i], decoded[i].Physical, context[0], offset, arena + emitter.CFGSectionAddress(i), emitter.CFGPrefix(i));
            ReleaseGraph(offset);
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
                if (head->Generation != 0) RepeatedHeadCompiles++;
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
            X64Emitter emitter = blockEmitter.Begin(offset, link, labels, cpu);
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
            int head = IndexOf(pc);
            // Emit the actual head first, then the other CFG sections. No
            // trampoline at the native entry and no runtime CFG dispatcher.
            EmitSections(emitter, head, retainedCount, tail, split);
            EmitSections(emitter, 0, head, tail, split);
            emitter.EndSection(); // cold exits follow all hot CFG sections
            emitter.PatchCFG();
            emitter.CompactBranches();
            emitter.FinishReturnSites();
            return emitter;
        }

        private static readonly Assembly.ICacheEntry[] pollBody = new Assembly.ICacheEntry[12];
        private static readonly bool[] trackLater = new bool[DefaultLinearScanLimit];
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
                emitter.PollTarget = uint.MaxValue; emitter.PollLoadCount = 0;
                // The loop's Jcc may end the section or continue into its exit.
                int back = start;
                while (!tail && back < stop && back - start < 12 && !ConditionalBranch(decoded[back].Instruction)) back++;
                if (!tail && back < stop && back - start < 12 && decoded[back].Instruction.Index == PX86.x86ia32.OpIndexes.ASM_JCC &&
                    cpu.BranchPC(instructionPC[back], decoded[back].Instruction) == instructionPC[start])
                {
                    Span<Assembly.ICacheEntry> body = pollBody.AsSpan(0, back - start + 1);
                    for (int i = 0; i < body.Length; i++) body[i] = decoded[start + i].Instruction;
                    emitter.PollLoadCount = PollingLoads(body, emitter.PollLoads);
                    if (emitter.PollLoadCount != 0) { emitter.PollTarget = instructionPC[start]; emitter.PollCount = body.Length; }
                }
                if (hookHead && !tail && instructionPC[start] == hookPC)
                {
                    emitter.HookExit(hookPC);
                    start = stop;
                    continue;
                }
                if (!tail && !split) PlanMemoryGroups(emitter, start, stop);
                else { Array.Fill(groupEnd, -1, start, stop - start); Array.Clear(groupNoEntry, start, stop - start); }
                bool later = false;
                for (int i = stop - 1; i >= start; i--)
                {
                    ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
                    trackLater[i] = later;
                    later = !tail && !split && emitter.PassesFPTrack(op) && (later || X64Emitter.TracksFP(op));
                }
                int groupOpen = -1, tailFrom = 0;
                for (int i = start; i < stop; i++)
                {
                    // Inside a group R13 is in use: never an interior entry.
                    if (i != start && i > groupOpen && !groupNoEntry[i]) emitter.MarkCFGInstruction(i, i - start);
                    if (groupEnd[i] >= 0)
                    {
                        if (i > groupOpen)
                        {
                            groupOpen = groupEnd[i];
                            tailFrom = emitter.GroupTail.Count;
                            RecordGroupTail(emitter, i, groupOpen, stop);
                            emitter.BeginGroup();
                        }
                        else tailFrom += 1 + decoded[i].Instruction.Length;
                        emitter.Slots = groupSlots[i];
                        emitter.GroupTailOffset = tailFrom; emitter.GroupTailCount = groupOpen - i;
                    }
                    emitter.TrackLater = trackLater[i];
                    emitter.FlagsLiveIn = flagsLiveIn[i] != 0;
                    emitter.HasSectionSuccessor = i + 1 < stop;
                    emitter.InlineConditionalFallthrough = i + 1 < stop && ConditionalBranch(decoded[i].Instruction);
                    // Retirement prefixes belong to this native entry, never to the sorted CFG.
                    emitter.Instruction(decoded[i].Instruction, instructionPC[i], i - start);
                    if (i == groupOpen) { emitter.EndGroup(); emitter.Slots = default; emitter.GroupTailCount = 0; }
                }
                Assembly.ICacheEntry last = decoded[stop - 1].Instruction;
                if (!X64Emitter.Terminal(last))
                    emitter.EndBlock(cpu.NextPC(instructionPC[stop - 1], last.Length), count);
                start = stop;
            }
        }
    }
}
