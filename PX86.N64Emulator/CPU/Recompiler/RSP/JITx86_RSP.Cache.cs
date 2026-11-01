using System;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

using ICacheEntry = global::PX86.RSP.ICacheEntry;
namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;
    using X86BlockShape = global::PX86.N64Emulator.JITx86_VR4300.X86BlockShape;
    using IndexSet = global::PX86.N64Emulator.JITx86_VR4300.IndexSet;
    using IndexMap = global::PX86.N64Emulator.JITx86_VR4300.IndexMap;
    using JITx86ExecutableMemory = global::PX86.N64Emulator.JITx86_VR4300.JITx86ExecutableMemory;
    using OwnerStore = global::PX86.N64Emulator.JITx86_VR4300.OwnerStore;
    public static unsafe partial class JITx86_RSP
    {
        public static int DefaultLinearScanLimit = 256;

        internal static readonly int ICacheEntrySize = sizeof(ICacheEntry);
        internal static readonly int ICacheCacheValidOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.cacheValid));
        internal static readonly int ICacheDelegateOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.x86DelegatePtr));

        // Reset is a stopped boundary: drop every compiled block and owner list.
        public static void ResetJitMetadata()
        {
            JITx86ExecutableMemory.ReleaseGroup(JITx86ExecutableMemory.PoolGroupRsp);
            ClearVariants();
            // The caches were cleared before this: no owner list is reachable.
            RspOwners.ReleaseAll();
        }

        internal static readonly OwnerStore RspOwners = new OwnerStore();

        private static void MarkRamCacheValid(ICacheView cache, int index)
        {
        }

        private static bool EnsureDecoded(ICacheView cache, int index)
        {
            if ((uint)index >= (uint)cache.Length)
                return false;

            ref ICacheEntry entry = ref cache[index];
            if (entry.cacheValid)
            {
                entry.canJIT = CanJitDecoded(RspInstructions, ref entry);
                MarkRamCacheValid(cache, index);
                return true;
            }

            ClearInvalidatedEntryForRecompile(cache, index);

            uint raw = cache.Words[index];
            entry.cacheValid = false;
            entry.isBlockHead = false;
            entry.isBlockJit = false;
            entry.canJIT = false;

            int opcode = global::PX86.RSP.Fetch(raw);
            if (opcode != global::PX86.RSP.INVALID)
            {
                fixed (ICacheEntry* e = &entry)
                    global::PX86.RSP.FetchRegs(raw, opcode, e, (uint)cache.Address(index));
                entry.Flags2 = RSP.ElementLaneMasks[entry.Element & 15];
            }
            else
            {
                // Undecodable: retained, so its native code raises the failure.
                entry.Raw32 = raw;
                entry.Width = 0;
            }

            entry.canJIT = CanJitDecoded(RspInstructions, ref entry);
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

            entry.canJIT = CanJitDecoded(RspInstructions, ref entry);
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
                int* next = RspOwners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < dst; i++)
                    next[i] = owners[i];
                RspOwners.Free(owners);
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

            // Pooled blocks are released whole at reset (ResetJitMetadata); a block a
            // frame may still be executing is never reused in place.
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
        // them stops being enterable. region is the IMEM cache.
        public static void InvalidateOverlappingBlocksForWrite(ICacheEntry* region, int regionLength, int startIndex, int wordCount)
        {
            if (region == null || wordCount <= 0)
                return;

            long last = (long)startIndex + wordCount - 1L;
            int endIndex = last > int.MaxValue ? int.MaxValue : (int)last;
            if (startIndex < 0) startIndex = 0;
            if (endIndex >= regionLength) endIndex = regionLength - 1;
            if (endIndex < startIndex) return;

            bool ramBacking = false;

            for (int index = startIndex; index <= endIndex; index++)
            {
                ref ICacheEntry entry = ref region[index];
                entry.cacheValid = false;

                if (entry.isBlockHead)
                    entry.x86DelegatePtr = IntPtr.Zero;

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
                        region[owner].x86DelegatePtr = IntPtr.Zero;
                    }
                }

                entry.ownerCount = 0;
            }
        }
    }
}
