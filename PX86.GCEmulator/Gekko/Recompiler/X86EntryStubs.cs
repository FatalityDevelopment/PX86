using System;
using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public static unsafe partial class JITx86_Gekko
    {
        // Entry stubs. A return (from a callee compiled as its own head, an
        // interrupt handler, a slice exit inside the callee) usually lands on a
        // section label of an already compiled block: the call's continuation
        // in its caller. Compiling a new head there duplicates the rest of the
        // caller (and every callee it retains) and costs a full scan and
        // compile. Instead the label gets a stub head: the linked entries of its
        // page and the head's SO guard, then a jump into the block.
        //
        // Labels are the block's sections entered only by jumps (no proofs
        // inherited from a predecessor), on the block's head page only: the
        // block's code always runs under its head page's selection, which its
        // exit cells were filled (near or far) against, and a stub on that page
        // installs the same selection. A stub lives as long as its block:
        // UnlinkEntry of the block drops its stubs.
        //
        // A stub entered extremely often is replaced by a compiled head. This
        // catches a block cut off by the scan limit inside a loop: the loop
        // then leaves the block through the stub every iteration, where a head
        // of its own retains the whole loop. Ordinary returns never get near
        // the count (promoting them only duplicates code).
        private const int StubPromoteEntries = 1 << 20;
        private static readonly HashSet<uint> promotedStubs = new();
        private sealed class BlockLabels
        {
            public uint[] Pcs = Array.Empty<uint>();
            public nint[] Targets = Array.Empty<nint>();
            public bool SoAssumed;
            public int CachedGpr = -1;
            public int Count;
            public List<(nint Head, nint Entry)>? Stubs;
        }
        private static readonly Dictionary<nint, BlockLabels> blockLabels = new();
        // Filled by CompileChainBlock for the block it compiled.
        private static readonly List<(uint Pc, int Offset)> compileLabels = new();
        private static bool compileSoAssumed;
        private static int compileCachedGpr = -1;

        private static void RegisterBlockLabels(nint entry, int count)
        {
            if (compileLabels.Count == 0) return;
            nint code = entry - X64Emitter.FarEntryBytes - X64Emitter.LinkedEntryBytes;
            var labels = new BlockLabels
            {
                Pcs = new uint[compileLabels.Count],
                Targets = new nint[compileLabels.Count],
                SoAssumed = compileSoAssumed,
                CachedGpr = compileCachedGpr,
                Count = count,
            };
            for (int i = 0; i < compileLabels.Count; i++)
            {
                labels.Pcs[i] = compileLabels[i].Pc;
                labels.Targets[i] = code + compileLabels[i].Offset;
            }
            Array.Sort(labels.Pcs, labels.Targets);
            blockLabels[entry] = labels;
        }

        // The block at this entry stops being its head's code: its stubs go too.
        private static void DropBlockStubs(nint entry)
        {
            if (!blockLabels.Remove(entry, out BlockLabels? labels) || labels.Stubs == null) return;
            foreach (var (head, stub) in labels.Stubs)
            {
                *LinkedValid(stub) = 0;
                Assembly.ICacheEntry* published = (Assembly.ICacheEntry*)head;
                if (published->x86DelegatePtr == stub)
                {
                    published->cacheValid = 0;
                    published->x86Count = 0;
                    published->x86DelegatePtr = 0;
                }
                if (owner != null && owner.runState->ActiveCodeEntry == stub)
                    owner.runState->ActiveCodeEntry = 0;   // the executing block
            }
        }

        // A stub head for state->PC at a label of a live block owning the
        // word (compileLink = the PC's page select), or 0: compile a block.
        private static nint CompileEntryStub(Gekko.RuntimeState* state, Assembly.ICacheEntry* head)
        {
            CodeOwner* owners = (CodeOwner*)head->blockOwners;
            int count = Math.Min(head->ownerCount, OwnerStore.Capacity(owners));
            for (int i = 0; i < count; i++)
            {
                CodeOwner item = owners[i];
                if (!LiveOwner(item) || !blockLabels.TryGetValue(item.Entry, out BlockLabels? labels)) continue;
                int label = Array.BinarySearch(labels.Pcs, state->PC);
                if (label < 0) continue;
                if (linkValidUsed == LinkValidCount || linkCellsUsed == LinkCellCount) return 0;
                X64Emitter emitter = chainEmitter;
                var (countAt, jump) = emitter.EmitEntryStub(compileLink, state->PC, labels.SoAssumed, labels.CachedGpr);
                if (emitter.LinkSites.Count != 0 || emitter.ConstantRefs.Count != 0) return 0;
                nint code = AllocateBlockCode(emitter.FinishCode());
                if (code == 0) return 0;
                foreach (var handlerJump in emitter.HandlerJumps)
                    *(int*)(code + handlerJump.At) = checked((int)(SlowHandlers[handlerJump.Handler] - (code + handlerJump.At + 4)));
                *(int*)(code + jump) = checked((int)(labels.Targets[label] - (code + jump + 4)));
                // The entry count lives in an exit cell (data, never code).
                nint cell = linkCells + (nint)linkCellsUsed++ * LinkCellBytes;
                *(int*)cell = StubPromoteEntries;
                *(int*)(code + countAt) = checked((int)(cell - (code + countAt + 5)));
                byte* valid = (byte*)linkValid + linkValidUsed++;
                *valid = 0;
                *(int*)(code + emitter.LinkedValidAt) = checked((int)((nint)valid - (code + emitter.LinkedValidAt + 5)));
                nint entry = code + X64Emitter.FarEntryBytes + X64Emitter.LinkedEntryBytes;

                head->cacheValid = 0;
                head->isBlockHead = 0;
                head->x86PC = state->PC;
                head->x86Count = labels.Count;
                UnlinkEntry(head->x86DelegatePtr);
                head->x86DelegatePtr = entry;
                *valid = 1;
                (labels.Stubs ??= new()).Add(((nint)head, entry));
                head->isBlockJit = 1;
                head->isBlockHead = 1;
                head->cacheValid = 1;
                return entry;
            }
            return 0;
        }

        // The executing stub's count ran out (HandlerMeta = its PC; the
        // selection is its page): unpublish it, and compile a head there.
        private static void PromoteStub()
        {
            Gekko.RuntimeState* state = owner!.runState;
            uint pc = (uint)(state->HandlerMeta >> 32);
            promotedStubs.Add(pc);
            uint index = (pc - state->JitVirtualBase) >> 2;
            if (!state->CodeValid || index >= state->JitInstructionCount) return;
            Assembly.ICacheEntry* head = (Assembly.ICacheEntry*)state->JitInstructionCache + index;
            if (head->x86PC != pc || head->x86DelegatePtr == 0) return;
            if (state->ActiveCodeEntry == head->x86DelegatePtr) state->ActiveCodeEntry = 0;
            head->cacheValid = 0;
            head->x86Count = 0;
            UnlinkEntry(head->x86DelegatePtr);
            head->x86DelegatePtr = 0;
        }
    }
}
