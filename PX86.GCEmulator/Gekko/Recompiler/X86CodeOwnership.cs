using PX86.GCEmulator.Memory;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    // One-way reverse owners, stored on each physical ICache instruction.
    // Unlike the previous patch there is no per-block instruction list, no
    // global owner-node graph, and no separately marked per-word table.
    public static unsafe partial class JITx86_Gekko
    {
        // A head in another physical bank is legal, as is a head replaced by
        // an effective-address alias. Recording its exact native entry makes a
        // stale reference harmless after the head slot is republished.
        private struct CodeOwner
        {
            public nint Head;
            public nint Entry;
        }

        // Same native chunk/size-class owner-list allocator as EE/IOP. Only
        // instruction cache entries point to these lists; no managed per-word
        // arrays or pinned per-list objects are created.
        private sealed unsafe class OwnerStore
        {
            private const int HeaderBytes = 8;
            private const int ChunkBytes = 4 << 20;
            private const int Classes = 24;
            private long[] chunks = new long[64];
            private int chunkCount;
            private int chunkIndex = -1;
            private int chunkUsed = ChunkBytes;
            private readonly long[] freeHeads = new long[Classes];

            internal static int Capacity(CodeOwner* list) => list == null ? 0 : ((int*)list)[-2];
            internal CodeOwner* Allocate(int minimumCapacity)
            {
                int sizeClass = 0;
                while ((4 << sizeClass) < minimumCapacity) sizeClass++;
                int capacity = 4 << sizeClass;
                long previous = freeHeads[sizeClass];
                if (previous != 0)
                {
                    CodeOwner* reused = (CodeOwner*)previous;
                    freeHeads[sizeClass] = *(long*)reused;
                    return reused;
                }
                int blockBytes = HeaderBytes + capacity * sizeof(CodeOwner);
                if (chunkUsed + blockBytes > ChunkBytes)
                {
                    chunkIndex++;
                    if (chunkIndex == chunkCount)
                    {
                        if (chunkCount == chunks.Length) Array.Resize(ref chunks, chunks.Length * 2);
                        chunks[chunkCount++] = (long)NativeMemory.AlignedAlloc(ChunkBytes, 64);
                    }
                    chunkUsed = 0;
                }
                byte* block = (byte*)chunks[chunkIndex] + chunkUsed;
                chunkUsed += blockBytes;
                CodeOwner* list = (CodeOwner*)(block + HeaderBytes);
                ((int*)list)[-2] = capacity;
                ((int*)list)[-1] = sizeClass;
                return list;
            }
            internal void Free(CodeOwner* list)
            {
                if (list == null) return;
                int sizeClass = ((int*)list)[-1];
                *(long*)list = freeHeads[sizeClass];
                freeHeads[sizeClass] = (long)list;
            }
            internal void ReleaseAll()
            {
                Array.Clear(freeHeads);
                chunkIndex = -1;
                chunkUsed = ChunkBytes;
            }
        }

        private static readonly OwnerStore gekkoOwners = new();
        // The only bank lookup is the CPU's own pinned instruction caches.
        // The native store footer reads the first entry of the written page
        // to skip pages that have never contained compiled instructions.
        private static readonly nint[] instructionBanks = new nint[5];
        // Native view addressed by RDI in the chain: the five bank pointers at
        // +0, then one byte per 4 KiB *physical* page at +CodePageMapOffset,
        // set when compiled code first references the page (the dense mirror
        // of ICacheEntry.pageMayHoldCode). Stores test this byte only; the
        // owner invalidator itself still consults pageMayHoldCode.
        internal const int CodePageMapOffset = 64;
        private static readonly byte[] instructionBankArea = GC.AllocateArray<byte>(CodePageMapOffset + (1 << 20), pinned: true);
        private static readonly uint[] backingPhysicalBase = new uint[5];
        internal static nint InstructionBanksPointer
        {
            get { fixed (byte* p = instructionBankArea) return (nint)p; }
        }

        private static void InitializeCodeOwners(Gekko cpu)
        {
            DisposeCodeOwners();
            nint* banks = (nint*)InstructionBanksPointer;
            for (int bank = 0; bank < instructionBanks.Length; bank++)
                banks[bank] = instructionBanks[bank] = cpu.NativeICachePointer(bank);
            cpu.tlb.CodePageMap = (byte*)InstructionBanksPointer + CodePageMapOffset;
            TLB.MapEntry* physical = cpu.tlb.JitPhysicalMap;
            for (int page = 0; page < (1 << 20); page++)
                if (physical[page].mem32 != null && (uint)physical[page].backingIndex < (uint)backingPhysicalBase.Length)
                    backingPhysicalBase[physical[page].backingIndex] = physical[page].pBase;
        }

        private static void ClearCodeOwners()
        {
            // All three instruction-cache arrays have already been cleared.
            // Their owner pointers are now unreachable; reuse the native slabs.
            gekkoOwners.ReleaseAll();
            Array.Clear(instructionBankArea, CodePageMapOffset, 1 << 20);
            owner?.tlb.ClearCodePages();
        }

        private static void DisposeCodeOwners()
        {
            Array.Clear(instructionBankArea);
            Array.Clear(instructionBanks);
            gekkoOwners.ReleaseAll();
        }

        private static bool LiveOwner(CodeOwner item)
        {
            if (item.Head == 0 || item.Entry == 0) return false;
            Assembly.ICacheEntry* head = (Assembly.ICacheEntry*)item.Head;
            return head->cacheValid != 0 && head->isBlockHead != 0 &&
                head->isBlockJit != 0 && head->x86Count != 0 &&
                head->x86DelegatePtr == item.Entry;
        }

        // Called while compiling, not on the execution fast path. A word's
        // reverse owners are pruned in place, then the new head is appended.
        private static void AddOwner(Assembly.ICacheEntry* child, nint head, nint entry)
        {
            CodeOwner* owners = (CodeOwner*)child->blockOwners;
            int capacity = OwnerStore.Capacity(owners);
            int count = child->ownerCount;
            if (count < 0) count = 0;
            if (count > capacity) count = capacity;
            // Append while there is room: invalidation ignores stale owners
            // (LiveOwner) and a duplicate only invalidates the same head twice.
            // A full list is pruned (dead and duplicate owners) before growing.
            if (owners != null && count < capacity)
            {
                owners[count] = new CodeOwner { Head = head, Entry = entry };
                child->ownerCount = count + 1;
                return;
            }
            int dst = 0;
            bool present = false;
            for (int i = 0; i < count; i++)
            {
                CodeOwner item = owners[i];
                bool sameEntry = item.Head == head && item.Entry == entry;
                if (sameEntry) present = true;
                // The head is published only after its child references have
                // been registered. Keep the in-progress head even though its
                // publication gate is not yet enabled.
                if (sameEntry || LiveOwner(item)) owners[dst++] = item;
            }
            if (present) { child->ownerCount = dst; return; }
            if (owners == null || dst == capacity)
            {
                CodeOwner* next = gekkoOwners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < dst; i++) next[i] = owners[i];
                gekkoOwners.Free(owners);
                owners = next;
                child->blockOwners = (nint)owners;
            }
            owners[dst++] = new CodeOwner { Head = head, Entry = entry };
            child->ownerCount = dst;
        }

        private static void RegisterBlockOwners(Gekko cpu, X86BlockScanner.Block scan, nint head, nint entry)
        {
            for (int i = 0; i < scan.RetainedCount; i++)
            {
                if (!scan.Emitted[i]) continue;
                int bank = scan.SourceBackings[i];
                if ((uint)bank >= (uint)instructionBanks.Length) continue;
                nint cache = instructionBanks[bank];
                if (cache == 0) continue;
                uint word = scan.SourceIndices[i];
                uint words = (uint)cpu.tlb.tableHandles[bank].backing32.Length;
                if (word >= words) continue;
                Assembly.ICacheEntry* child = (Assembly.ICacheEntry*)cache + word;
                // A stale head may still be a child of other valid compiled
                // blocks. Prune obsolete references instead of discarding the
                // complete reverse-owner list on recompilation.
                AddOwner(child, head, entry);
                child->cacheValid = 1;
                // Immutable until reset: never mistakenly skip a write to a
                // physical page that has ever held compiled instructions.
                ((Assembly.ICacheEntry*)cache)[word & ~1023u].pageMayHoldCode = 1;
                uint codePage = ((backingPhysicalBase[bank] + word * 4) >> 12) & 0xFFFFF;
                if (instructionBankArea[CodePageMapOffset + (int)codePage] == 0)
                {
                    instructionBankArea[CodePageMapOffset + (int)codePage] = 1;
                    cpu.tlb.MarkCodePage(codePage);
                }
            }
        }

        // Written-byte ranges always refer to physical backing offsets. The
        // invalidator consumes only the reverse owners on overwritten words;
        // unrelated compiled heads and active CFGs remain untouched.
        public static void InvalidateCodeWrite(int backing, uint offset, uint bytes)
        {
            if (bytes == 0 || (uint)backing >= (uint)instructionBanks.Length) return;
            nint cache = instructionBanks[backing];
            if (cache == 0) return;
            Gekko cpu = owner!;
            uint words = (uint)cpu.tlb.tableHandles[backing].backing32.Length;
            if ((offset >> 2) >= words) return;
            ulong finalByte = (ulong)offset + bytes - 1;
            uint first = offset >> 2;
            uint last = (uint)Math.Min(finalByte >> 2, (ulong)words - 1);
            Assembly.ICacheEntry* entries = (Assembly.ICacheEntry*)cache;
            for (uint word = first; word <= last;)
            {
                // The instruction-cache entry at the first word of each
                // physical 4 KiB page is marked when compiled code first
                // references that page. Data-only pages have no native heads
                // to invalidate. Skip their entire word range rather than
                // scanning each word on every FIFO/DMA write.
                uint pageStart = word & ~1023u;
                if (entries[pageStart].pageMayHoldCode == 0)
                {
                    uint nextPage = pageStart + 1024;
                    if (nextPage > last) break;
                    word = nextPage;
                    continue;
                }
                Assembly.ICacheEntry* child = entries + word;
                if (child->cacheValid == 0 && child->ownerCount == 0)
                {
                    word++;
                    continue;
                }
                child->cacheValid = 0;
                if (child->isBlockHead != 0 && child->x86DelegatePtr != 0)
                {
                    if (cpu.runState->ActiveCodeHead == (nint)child &&
                        cpu.runState->ActiveCodeEntry == child->x86DelegatePtr)
                        cpu.runState->ActiveCodeInvalidated = true;
                    child->x86Count = 0;
                    UnlinkEntry(child->x86DelegatePtr);
                    child->x86DelegatePtr = 0;
                }
                CodeOwner* owners = (CodeOwner*)child->blockOwners;
                int count = child->ownerCount;
                int capacity = OwnerStore.Capacity(owners);
                if (count > capacity) count = capacity;
                for (int i = 0; i < count; i++)
                {
                    CodeOwner item = owners[i];
                    if (!LiveOwner(item)) continue;
                    Assembly.ICacheEntry* head = (Assembly.ICacheEntry*)item.Head;
                    head->cacheValid = 0;
                    head->x86Count = 0;
                    UnlinkEntry(head->x86DelegatePtr);
                    head->x86DelegatePtr = 0;
                    if (cpu.runState->ActiveCodeHead == item.Head &&
                        cpu.runState->ActiveCodeEntry == item.Entry)
                        cpu.runState->ActiveCodeInvalidated = true;
                }
                child->ownerCount = 0;
                word++;
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void NativeInvalidateCodeWrite(int backing, uint offset, int bytes)
        {
            InvalidateCodeWrite(backing, offset, (uint)bytes);
        }
    }
}
