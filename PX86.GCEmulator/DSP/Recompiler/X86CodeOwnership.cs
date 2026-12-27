using System;
using System.Runtime.InteropServices;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public static unsafe partial class JITx86_DSP
    {
        // DSP instruction RAM and ROM are distinct physical caches. Each
        // instruction word's reverse owner list contains block-head indices
        // into this SAME bank. This is the EE/IOP mechanism, not a per-block
        // list or a separate graph of instruction nodes.
        private static void AddOwner(ICacheEntry* cache, int index, int head)
        {
            ref ICacheEntry entry = ref cache[index];
            int count = entry.ownerCount;
            int* owners = entry.blockOwners;
            int live = 0;
            bool present = false;
            for (int i = 0; i < count; i++)
            {
                int ownerIndex = owners[i];
                if ((uint)ownerIndex >= 4096 || cache[ownerIndex].cacheValid == 0 ||
                    cache[ownerIndex].isBlockHead == 0) continue;
                if (ownerIndex == head) present = true;
                owners[live++] = ownerIndex;
            }
            if (present) { entry.ownerCount = live; return; }
            // Capacity is not hidden in the block or in a secondary owner
            // table. Store it in the 4-byte prefix of the allocated array.
            int capacity = owners == null ? 0 : owners[-1];
            if (live == capacity)
            {
                int replacementCapacity = capacity == 0 ? 4 : checked(capacity * 2);
                int* allocation = (int*)NativeMemory.Alloc((nuint)(replacementCapacity + 1), (nuint)sizeof(int));
                allocation[0] = replacementCapacity;
                int* replacement = allocation + 1;
                for (int i = 0; i < live; i++) replacement[i] = owners[i];
                if (owners != null) NativeMemory.Free(owners - 1);
                entry.blockOwners = owners = replacement;
            }
            owners[live++] = head;
            entry.ownerCount = live;
        }

        private static void ClearOwners(ICacheEntry* cache)
        {
            if (cache == null) return;
            for (int i = 0; i < 4096; i++)
            {
                if (cache[i].blockOwners != null)
                {
                    NativeMemory.Free(cache[i].blockOwners - 1);
                    cache[i].blockOwners = null;
                }
                cache[i].ownerCount = 0;
                cache[i].cacheValid = 0;
                cache[i].isBlockHead = 0;
                cache[i].nativeEntry = 0;
                cache[i].nativeCount = 0;
                cache[i].nativeSlowOffset = 0;
                cache[i].pageMayHoldCode = 0;
                cache[i].Width = 0;
            }
        }

        internal static void ClearNativeCache(DSP cpu)
        {
            InvalidateLoopEnds();
            ClearIdleTurns();
            ClearOwners(cpu.ramInstructions);
            ClearOwners(cpu.romInstructions);
        }

        // The DSP instruction-cache banks are word-indexed (16-bit words).
        // Only writes in the actual overwritten IRAM range visit owners.
        // Writes to DSP data RAM / hardware or to Gekko main RAM do not affect
        // this instruction cache.
        public static void InvalidateInstructionWrite(DSP cpu, int backing, int word, int words)
        {
            if ((uint)backing > 1 || words <= 0 || word < 0 || word >= 4096) return;
            InvalidateLoopEnds();
            ClearIdleTurns();
            ICacheEntry* cache = backing == 0 ? cpu.ramInstructions : cpu.romInstructions;
            if (cache == null) return;
            int end = (int)Math.Min(4096L, (long)word + words);
            ChainState* context = cpu.nativeState;
            for (int i = word; i < end; i++)
            {
                ref ICacheEntry written = ref cache[i];
                written.Width = 0;
                for (int j = 0; j < written.ownerCount; j++)
                {
                    int head = written.blockOwners[j];
                    if ((uint)head >= 4096 || cache[head].isBlockHead == 0 ||
                        cache[head].cacheValid == 0) continue;
                    cache[head].cacheValid = 0;
                    if (context != null && context->ActiveBacking == backing && context->ActiveHead == head)
                        context->ActiveCodeInvalidated = 1;
                }
                written.ownerCount = 0;
                // The overwritten word may itself be a native head. Do not
                // depend on a reverse owner entry for its own invalidation:
                // a previously pruned owner array must never let an active
                // head execute the remainder of a DMA-overwritten block.
                if (written.isBlockHead != 0)
                {
                    written.cacheValid = 0;
                    if (context != null && context->ActiveBacking == backing && context->ActiveHead == i)
                        context->ActiveCodeInvalidated = 1;
                }
            }
        }
    }
}
