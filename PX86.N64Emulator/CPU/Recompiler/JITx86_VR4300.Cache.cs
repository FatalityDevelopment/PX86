using System;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

using ICacheEntry = global::PX86.VR4300.ICacheEntry;
namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
    {
        public static int DefaultLinearScanLimit = 256;

        internal static readonly int ICacheEntrySize = sizeof(ICacheEntry);
        internal static readonly int ICacheCacheValidOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.cacheValid));
        internal static readonly int ICacheIsBlockHeadOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.isBlockHead));
        internal static readonly int ICacheIsBlockJitOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.isBlockJit));
        internal static readonly int ICacheBlockOwnersOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.blockOwners));
        internal static readonly int ICacheOwnerCountOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.ownerCount));
        internal static readonly int ICacheDelegateOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.x86DelegatePtr));

        // The code-valid map (the IOP's _iopRamCacheValid): one byte per word of the code
        // regions (RDRAM, then the SP memories: CPU.CodeICache's indices), set while that
        // word's decoded entry is valid. The emitted store path tests it and takes the
        // invalidation footer only for a word that holds decoded code.
        internal static readonly byte* CodeValid =
            UnifiedMemory.Base + MemoryLayout.VR4300_CODE_VALID;

        // Each code-cache head's pooled place, plus one (0 = none): XCacheEntry.PoolSlot's
        // counterpart (the VR4300 entry has no room for it).
        internal static readonly int* PoolSlots =
            (int*)(UnifiedMemory.Base + MemoryLayout.VR4300_POOL_SLOTS);
        // The pending-delay stub's place, plus one.
        private static int _pendingDelaySlot;

        // Set while any DMEM word holds decoded VR4300 code: the RSP's stores into DMEM
        // test this one byte, and only then the words they wrote.
        internal static readonly byte* DmemHasCode = (byte*)NativeMemory.AllocZeroed(1);
        private static int _dmemValidWords;

        // Keep the RSP's one-byte DMEM code guard accurate when decoded CPU code
        // is invalidated. CodeValid is write-through and remains authoritative.
        private static void ClearRamCodeValid(int index)
        {
            if (CodeValid[index] == 0)
                return;
            CodeValid[index] = 0;
            if ((uint)(index - CPU.RDRAMICacheEntries) < 1024u)
            {
                _dmemValidWords--;
                if (_dmemValidWords == 0)
                    *DmemHasCode = 0;
            }
        }

        // Reset is a stopped boundary: drop every compiled block and owner list.
        public static void ResetJitMetadata()
        {
            JITx86ExecutableMemory.ReleaseGroup(JITx86ExecutableMemory.PoolGroupVr4300);
            UnifiedMemory.Clear(PoolSlots, (nuint)CPU.CodeICacheEntries * sizeof(int));
            _pendingDelaySlot = 0;
            UnifiedMemory.Clear(CodeValid, (nuint)CPU.CodeICacheEntries);
            _dmemValidWords = 0;
            *DmemHasCode = 0;
            // The caches were cleared before this: no owner list is reachable.
            Vr4300Owners.ReleaseAll();
        }

        // The game closed: what both CPUs compiled is gone, and so is the memory that held it.
        // The chains stay.
        internal static void ReleaseCode(CPU cpu)
        {
            cpu.InvalidateInstructionCache();
            cpu.bus.sp.Processor.Reset();
            JITx86ExecutableMemory.ReleaseMemory();
            Vr4300Owners.ReleaseMemory();
            JITx86_RSP.RspOwners.ReleaseMemory();
        }

        private static void MarkRamCacheValid(ICacheView cache, int index)
        {
            if (cache.Region != _cpu.CodeICache)
                return;
            int region = cache.RegionStart + index;
            if ((uint)region < (uint)CPU.CodeICacheEntries)
            {
                if ((uint)(region - CPU.RDRAMICacheEntries) < 1024u && CodeValid[region] == 0)
                {
                    _dmemValidWords++;
                    *DmemHasCode = 1;
                }
                CodeValid[region] = 1;
            }
        }

        private static bool EnsureDecoded(ICacheView cache, int index)
        {
            if ((uint)index >= (uint)cache.Length)
                return false;

            ref ICacheEntry entry = ref cache[index];
            // A changed body instruction must also invalidate every compiled head
            // that owns it. A newly compiled block must never absorb a stale decode.
            if (entry.cacheValid && entry.Raw32 != cache.Words[index])
                InvalidateOverlappingBlocksForWrite(cache.Region, cache.RegionLength,
                    cache.RegionStart + index, 1);

            if (entry.cacheValid)
            {
                entry.canJIT = CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref entry);
                MarkRamCacheValid(cache, index);
                return true;
            }

            ClearInvalidatedEntryForRecompile(cache, index);

            uint raw = cache.Words[index];
            entry.cacheValid = false;
            entry.isBlockHead = false;
            entry.isBlockJit = false;
            entry.canJIT = false;

            int opcode = VR4300.Fetch(raw);
            if (opcode >= 0)
            {
                fixed (ICacheEntry* e = &entry)
                    VR4300.FetchRegs(raw, opcode, e, (uint)cache.Address(index));
            }
            else
            {
                // Retain reserved encodings so execution raises the guest RI exception.
                entry.Raw32 = raw;
                entry.Width = 0;
            }

            entry.canJIT = CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref entry);
            entry.cacheValid = true;
            MarkRamCacheValid(cache, index);
            return true;
        }

        private static void MarkNotCompiled(ICacheView cache, int index)
        {
            if ((uint)index >= (uint)cache.Length)
                return;

            // A compile refusal must not poison a cache-valid compiled block head
            // at this address. cacheValid is the authority; delegate storage is not.
            ref ICacheEntry entry = ref cache[index];
            if (entry.cacheValid && entry.isBlockHead && entry.isBlockJit)
                return;

            entry.canJIT = CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref entry);
            entry.isBlockHead = false;
            entry.isBlockJit = false;
            entry.x86DelegatePtr = IntPtr.Zero;
        }

        private static void MarkCompiled(ICacheView cache, int start, int end, int[] owned, int mipsCount, IntPtr execPtr)
        {
            if ((uint)start >= (uint)cache.Length || mipsCount <= 0 || execPtr == IntPtr.Zero || owned == null)
                return;

            if (end < start)
                end = start;
            if ((uint)end >= (uint)cache.Length)
                end = cache.Length - 1;

            // Retained indices are not necessarily contiguous (inlined JAL bodies,
            // forward jumps). Only the actually owned instructions are marked so
            // write invalidation tears down exactly the dependent blocks. Process
            // the head explicitly, then the scanner-owned array without allocating
            // a HashSet solely for publication.
            for (int ownedPos = -1; ownedPos < owned.Length; ownedPos++)
            {
                int i = ownedPos < 0 ? start : owned[ownedPos];
                if (ownedPos >= 0 && i == start)
                    continue;
                if ((uint)i >= (uint)cache.Length)
                    continue;

                ref ICacheEntry entry = ref cache[i];
                bool existingBlockHead =
                    i != start &&
                    entry.cacheValid &&
                    entry.isBlockHead &&
                    entry.isBlockJit;

                if (!entry.cacheValid)
                    ClearInvalidatedEntryForRecompile(cache, i);
                else
                    PruneStaleOwners(cache, i);

                if (existingBlockHead)
                {
                    entry.canJIT = true;
                    entry.cacheValid = true;
                    MarkRamCacheValid(cache, i);
                    AddBlockOwner(cache, i, start);
                    continue;
                }

                entry.canJIT = true;
                entry.cacheValid = true;
                entry.isBlockJit = true;
                MarkRamCacheValid(cache, i);

                if (i != start)
                {
                    // isBlockHead is intentionally NOT cleared here. Only cache invalidation
                    // has the right to tear down a block head. Absorbing an address into this
                    // block's owned set must not flip an address that was (or will be) an
                    // independent head back to false; that causes repeated recompilation.
                    entry.x86DelegatePtr = IntPtr.Zero;
                }

                AddBlockOwner(cache, i, start);
            }

            ref ICacheEntry head = ref cache[start];
            head.x86DelegatePtr = execPtr;
            head.canJIT = true;
            head.cacheValid = true;
            head.isBlockHead = true;
            head.isBlockJit = true;
            AddBlockOwner(cache, start, start);
        }

        // Owner lists hold region indices, as write invalidation addresses the region.
        private static void AddBlockOwner(ICacheView cache, int index, int headIndex)
        {
            if ((uint)index >= (uint)cache.Length || (uint)headIndex >= (uint)cache.Length)
                return;

            ref ICacheEntry entry = ref cache[index];
            int headRegion = cache.RegionStart + headIndex;
            int* owners = entry.blockOwners;
            int capacity = OwnerStore.Capacity(owners);
            int count = entry.ownerCount;
            if (count < 0) count = 0;
            if (count > capacity) count = capacity;

            int dst = 0;
            bool alreadyPresent = false;
            if (owners != null)
            {
                for (int i = 0; i < count; i++)
                {
                    int owner = owners[i];
                    if (owner < 0)
                        continue;
                    if (owner == headRegion)
                        alreadyPresent = true;
                    owners[dst++] = owner;
                }
            }

            if (alreadyPresent)
            {
                entry.ownerCount = dst;
                return;
            }

            // Reused while it has room; only a full list moves to the next size class.
            if (owners == null || dst == capacity)
            {
                int* next = Vr4300Owners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < dst; i++)
                    next[i] = owners[i];
                Vr4300Owners.Free(owners);
                owners = next;
                entry.blockOwners = owners;
            }

            owners[dst++] = headRegion;
            entry.ownerCount = dst;
        }

        private static void ClearInvalidatedEntryForRecompile(ICacheView cache, int index)
        {
            if ((uint)index >= (uint)cache.Length)
                return;

            ref ICacheEntry entry = ref cache[index];
            if (entry.cacheValid)
            {
                PruneStaleOwners(cache, index);
                return;
            }

            // The head's old place (if any) is parked when it is recompiled (PlaceHeadBlock)
            // or invalidated, and is free once the chain has returned.
            entry.ownerCount = 0;
            entry.x86DelegatePtr = IntPtr.Zero;
            entry.isBlockHead = false;
            entry.isBlockJit = false;
        }

        private static void PruneStaleOwners(ICacheView cache, int index)
        {
            if ((uint)index >= (uint)cache.Length)
                return;

            ref ICacheEntry entry = ref cache[index];
            int* owners = entry.blockOwners;
            if (owners == null)
            {
                entry.ownerCount = 0;
                return;
            }

            int count = entry.ownerCount;
            int capacity = OwnerStore.Capacity(owners);
            if (count < 0) count = 0;
            if (count > capacity) count = capacity;

            int dst = 0;
            for (int i = 0; i < count; i++)
            {
                int owner = owners[i];
                if (owner < 0)
                    continue;

                if ((uint)owner < (uint)cache.RegionLength &&
                    cache.Region[owner].cacheValid &&
                    cache.Region[owner].isBlockHead &&
                    cache.Region[owner].isBlockJit)
                {
                    owners[dst++] = owner;
                }
            }

            entry.ownerCount = dst;
        }

        // A write over decoded code (a store the native path did not take, a DMA):
        // every word of the range stops being valid, and every block that owns one of
        // them stops being enterable. region is CPU.CodeICache or a page's own cache.
        public static void InvalidateOverlappingBlocksForWrite(ICacheEntry* region, int regionLength, int startIndex, int wordCount)
        {
            if (region == null || wordCount <= 0)
                return;

            long last = (long)startIndex + wordCount - 1L;
            int endIndex = last > int.MaxValue ? int.MaxValue : (int)last;
            if (startIndex < 0) startIndex = 0;
            if (endIndex >= regionLength) endIndex = regionLength - 1;
            if (endIndex < startIndex) return;

            bool ramBacking = _cpu != null && region == _cpu.CodeICache;

            for (int index = startIndex; index <= endIndex; index++)
            {
                ref ICacheEntry entry = ref region[index];
                entry.cacheValid = false;
                if (ramBacking)
                    ClearRamCodeValid(index);

                if (entry.isBlockHead)
                {
                    entry.x86DelegatePtr = IntPtr.Zero;
                    // As the EE's cache reset (ReleaseEeBlock): the head's place is parked
                    // and is free once the chain has returned.
                    if (ramBacking && PoolSlots[index] != 0)
                    {
                        JITx86ExecutableMemory.ReleaseEeBlock(PoolSlots[index] - 1);
                        PoolSlots[index] = 0;
                    }
                }

                int* owners = entry.blockOwners;
                int ownerCount = entry.ownerCount;
                if (owners == null || ownerCount <= 0)
                {
                    entry.ownerCount = 0;
                    continue;
                }

                int ownerCapacity = OwnerStore.Capacity(owners);
                if (ownerCount > ownerCapacity)
                    ownerCount = ownerCapacity;

                for (int i = 0; i < ownerCount; i++)
                {
                    int owner = owners[i];
                    if (owner < 0)
                        continue;

                    if ((uint)owner < (uint)regionLength && region[owner].isBlockHead)
                    {
                        region[owner].cacheValid = false;
                        if (ramBacking)
                            ClearRamCodeValid(owner);
                        region[owner].x86DelegatePtr = IntPtr.Zero;
                        if (ramBacking && PoolSlots[owner] != 0)
                        {
                            JITx86ExecutableMemory.ReleaseEeBlock(PoolSlots[owner] - 1);
                            PoolSlots[owner] = 0;
                        }
                    }
                }

                entry.ownerCount = 0;
            }
        }
    }
}
