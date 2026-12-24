using PX86.GCEmulator.Memory;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.GCEmulator.Gekko
{
    // One-way reverse owners, stored on each physical ICache instruction.
    // Unlike the previous patch there is no per-block instruction list, no
    // global owner-node graph, and no separately marked per-word table.
    public static unsafe partial class JITx86_Gekko
    {
        // JitICacheEntry as emitted code addresses it.
        internal const int JitEntryShift = 4, JitEntryPC = 8, JitEntryFlags = 12;

        // A head in another physical bank is legal, as is a head replaced by
        // an effective-address alias. Recording its exact native entry makes a
        // stale reference harmless after the head slot is republished.
        private struct CodeOwner
        {
            public int Head;        // its word over all three memories (Gekko.JitICache)
            public uint Entry;      // its native entry's offset in the code arena
        }

        // The EE's owner-list allocator: a list is a block of 2 << k owners carved from one
        // native pool, after a header holding its capacity and its count. A cache entry names
        // its list by offset into the pool, in 28 bits beside its flags (OwnersAndFlags). A list
        // that fills moves to the next size class; its old block goes on that class's free list.
        private sealed unsafe class OwnerStore
        {
            private const int HeaderBytes = 8;               // capacity, then count
            private const int ChunkBytes = 1 << 20;
            private const int PoolBytes = 512 << 20;         // reserved only: chunks are committed as lists need them
            private const int Classes = 24;
            private const int FirstBlock = 8;                // offset 0 is no list
            private const uint FlagBits = 15;
            private const int OffsetShift = 1;               // (word & ~FlagBits) >> 1 is the offset

            private readonly byte* pool = Reserve();
            private int committed;
            private int used = FirstBlock;
            // A free block's first eight bytes link to the next free block of its class.
            private readonly long[] freeHeads = new long[Classes];

            internal CodeOwner* List(uint word) => (word & ~FlagBits) == 0 ? null : (CodeOwner*)(pool + ((word & ~FlagBits) >> OffsetShift));
            internal uint Word(CodeOwner* list, uint flags) => (uint)((byte*)list - pool) << OffsetShift | (flags & FlagBits);

            private static byte* Reserve()
            {
                byte* at = (byte*)VirtualAlloc(0, PoolBytes, ReserveOnly, PageNoAccess);
                if (at == null)
                    throw new OutOfMemoryException("Unable to reserve the Gekko owner-list pool.");
                return at;
            }

            internal static int Capacity(CodeOwner* list) => list == null ? 0 : ((int*)list)[-2];
            internal static int Count(CodeOwner* list) => list == null ? 0 : ((int*)list)[-1];
            internal static void SetCount(CodeOwner* list, int count) => ((int*)list)[-1] = count;

            internal CodeOwner* Allocate(int minimumCapacity)
            {
                int sizeClass = 0;
                while ((2 << sizeClass) < minimumCapacity) sizeClass++;
                int capacity = 2 << sizeClass;
                long previous = freeHeads[sizeClass];
                if (previous != 0)
                {
                    CodeOwner* reused = (CodeOwner*)previous;
                    freeHeads[sizeClass] = *(long*)reused;
                    SetCount(reused, 0);
                    return reused;
                }
                int blockBytes = HeaderBytes + capacity * sizeof(CodeOwner);
                if (used + blockBytes > committed)
                {
                    int step = (used + blockBytes - committed + ChunkBytes - 1) & ~(ChunkBytes - 1);
                    if (step > PoolBytes - committed)
                        throw new InvalidOperationException("Gekko owner-list pool exhausted.");
                    if (VirtualAlloc((nint)(pool + committed), (nuint)step, CommitOnly, PageReadWrite) == 0)
                        throw new OutOfMemoryException("Unable to commit the Gekko owner-list pool.");
                    committed += step;
                }
                CodeOwner* list = (CodeOwner*)(pool + used + HeaderBytes);
                used += blockBytes;
                ((int*)list)[-2] = capacity;
                SetCount(list, 0);
                return list;
            }
            internal void Free(CodeOwner* list)
            {
                if (list == null) return;
                int sizeClass = System.Numerics.BitOperations.Log2((uint)Capacity(list)) - 1;
                *(long*)list = freeHeads[sizeClass];
                freeHeads[sizeClass] = (long)list;
            }
            // Every cache entry was cleared: the committed pool is reused from its beginning.
            internal void ReleaseAll()
            {
                Array.Clear(freeHeads);
                used = FirstBlock;
            }
            // No list is left: the pool's memory goes back too.
            internal void Release()
            {
                ReleaseAll();
                if (committed != 0) VirtualFree((nint)pool, (nuint)committed, Decommit);
                committed = 0;
            }
        }

        private static readonly OwnerStore gekkoOwners = new();
        // The only bank lookup is the CPU's own instruction caches.
        private static readonly nint[] instructionBanks = new nint[5];
        // Native view of the instruction caches: the five bank pointers at
        // +0, then one byte per 4 KiB *physical* page at +CodePageMapOffset,
        // set when compiled code first references the page and never cleared
        // but with every block: a page without it holds no valid entry, so
        // stores and the owner invalidator skip it.
        internal const int CodePageMapOffset = 64;
        private static readonly byte[] instructionBankArea = GC.AllocateArray<byte>(CodePageMapOffset + (1 << 20), pinned: true);
        internal static nint InstructionBanksPointer
        {
            get { fixed (byte* p = instructionBankArea) return (nint)p; }
        }

        private static void InitializeCodeOwners(Gekko cpu)
        {
            DisposeCodeOwners();
            nint* banks = (nint*)InstructionBanksPointer;
            for (int bank = 0; bank < instructionBanks.Length; bank++)
                banks[bank] = instructionBanks[bank] = (nint)Gekko.RegionJitCache(bank);
            cpu.tlb.CodePageMap = (byte*)InstructionBanksPointer + CodePageMapOffset;
        }

        private static void ClearCodeOwners()
        {
            // The instruction cache has already been cleared: no entry names
            // an owner list any more.
            gekkoOwners.ReleaseAll();
            blockLabels.Clear();
            promotedStubs.Clear();
            Array.Clear(instructionBankArea, CodePageMapOffset, 1 << 20);
            owner?.tlb.ClearCodePages();
        }

        private static void DisposeCodeOwners()
        {
            Array.Clear(instructionBankArea);
            Array.Clear(instructionBanks);
            gekkoOwners.ReleaseAll();
            blockLabels.Clear();
        }

        private static bool LiveOwner(CodeOwner item) =>
            Gekko.JitICache[item.Head].x86DelegatePtr == executableArena + (nint)item.Entry;

        // A block's native entry becomes its head's; the words it holds are registered after.
        private static void PublishHead(Gekko.JitICacheEntry* head, uint pc, nint entry, int count)
        {
            UnlinkEntry(head->x86DelegatePtr);
            head->x86PC = pc;
            head->x86DelegatePtr = entry;
            head->isLongBlock = count > X86BlockScanner.MaxInlineCompiledCallInstructions;
            head->cacheValid = true;
            *LinkedValid(entry) = 1;
        }

        // Called while compiling, not on the execution fast path. A word's
        // reverse owners are pruned in place, then the new head is appended.
        private static void AddOwner(Gekko.JitICacheEntry* child, CodeOwner added)
        {
            CodeOwner* owners = gekkoOwners.List(child->OwnersAndFlags);
            int capacity = OwnerStore.Capacity(owners), count = OwnerStore.Count(owners);
            // Append while there is room: invalidation ignores stale owners
            // (LiveOwner) and a duplicate only invalidates the same head twice.
            // A full list is pruned (dead and duplicate owners) before growing.
            if (count < capacity)
            {
                owners[count] = added;
                OwnerStore.SetCount(owners, count + 1);
                return;
            }
            int dst = 0;
            bool present = false;
            for (int i = 0; i < count; i++)
            {
                CodeOwner item = owners[i];
                if (item.Head == added.Head && item.Entry == added.Entry) present = true;
                if (LiveOwner(item)) owners[dst++] = item;
            }
            if (!present && dst == capacity)
            {
                CodeOwner* next = gekkoOwners.Allocate(capacity == 0 ? 2 : capacity * 2);
                for (int i = 0; i < dst; i++) next[i] = owners[i];
                gekkoOwners.Free(owners);
                owners = next;
                child->OwnersAndFlags = gekkoOwners.Word(owners, child->OwnersAndFlags);
            }
            if (!present) owners[dst++] = added;
            OwnerStore.SetCount(owners, dst);
        }

        private static void RegisterBlockOwners(Gekko cpu, X86BlockScanner.Block scan, Gekko.JitICacheEntry* head, nint entry)
        {
            CodeOwner added = new() { Head = (int)(head - Gekko.JitICache), Entry = (uint)(entry - executableArena) };
            for (int i = 0; i < scan.RetainedCount; i++)
            {
                if (!scan.Emitted[i]) continue;
                int bank = scan.SourceBackings[i];
                if ((uint)bank >= (uint)instructionBanks.Length) continue;
                Gekko.JitICacheEntry* cache = (Gekko.JitICacheEntry*)instructionBanks[bank];
                if (cache == null) continue;
                uint word = scan.SourceIndices[i];
                if (word >= cpu.tlb.tableHandles[bank].words) continue;
                // A stale head may still be a child of other valid compiled
                // blocks. Prune obsolete references instead of discarding the
                // complete reverse-owner list on recompilation.
                AddOwner(cache + word, added);
                cache[word].cacheValid = true;
                // Immutable until reset: never mistakenly skip a write to a
                // physical page that has ever held compiled instructions.
                uint codePage = CodePage(cpu, bank, word);
                if (instructionBankArea[CodePageMapOffset + (int)codePage] == 0)
                {
                    instructionBankArea[CodePageMapOffset + (int)codePage] = 1;
                    cpu.tlb.MarkCodePage(codePage);
                }
            }
        }

        private static uint CodePage(Gekko cpu, int bank, uint word) =>
            ((cpu.tlb.tableHandles[bank].pBase + word * 4) >> 12) & 0xFFFFF;

        // Written-byte ranges always refer to physical backing offsets. The
        // invalidator consumes only the reverse owners on overwritten words;
        // unrelated compiled heads and active CFGs remain untouched.
        public static void InvalidateCodeWrite(int backing, uint offset, uint bytes)
        {
            if (bytes == 0 || (uint)backing >= (uint)instructionBanks.Length) return;
            Gekko.JitICacheEntry* entries = (Gekko.JitICacheEntry*)instructionBanks[backing];
            if (entries == null) return;
            Gekko cpu = owner!;
            uint words = cpu.tlb.tableHandles[backing].words;
            if ((offset >> 2) >= words) return;
            ulong finalByte = (ulong)offset + bytes - 1;
            uint first = offset >> 2;
            uint last = (uint)Math.Min(finalByte >> 2, (ulong)words - 1);
            for (uint word = first; word <= last;)
            {
                // Data-only pages have no native heads to invalidate. Skip
                // their entire word range rather than scanning each word on
                // every FIFO/DMA write.
                if (instructionBankArea[CodePageMapOffset + (int)CodePage(cpu, backing, word)] == 0)
                {
                    uint nextPage = (word & ~1023u) + 1024;
                    if (nextPage > last) break;
                    word = nextPage;
                    continue;
                }
                Gekko.JitICacheEntry* child = entries + word++;
                if (!child->cacheValid) continue;
                child->cacheValid = false;
                WithdrawHead(cpu, child);
                CodeOwner* owners = gekkoOwners.List(child->OwnersAndFlags);
                if (owners == null) continue;
                int count = OwnerStore.Count(owners);
                for (int i = 0; i < count; i++)
                    if (LiveOwner(owners[i])) WithdrawHead(cpu, Gekko.JitICache + owners[i].Head);
                OwnerStore.SetCount(owners, 0);
            }
        }

        // The head's block is no longer its word's code.
        private static void WithdrawHead(Gekko cpu, Gekko.JitICacheEntry* head)
        {
            nint entry = head->x86DelegatePtr;
            if (entry == 0) return;
            if (cpu.runState->ActiveCodeEntry == entry)
                cpu.runState->ActiveCodeEntry = 0;   // the executing block
            UnlinkEntry(entry);
            head->x86DelegatePtr = 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void NativeInvalidateCodeWrite(int backing, uint offset, int bytes)
        {
            InvalidateCodeWrite(backing, offset, (uint)bytes);
        }
    }
}
