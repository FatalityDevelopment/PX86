using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        // JIT cache pools in Unified Memory (MemoryLayout.JIT_HEADS / JIT_OWNERS), handed out
        // while compiling and released together when the code cache is reset (Invalidate).
        // Nothing is allocated from the host while the console runs.
        private static int headsUsed;   // JitHeads[0] is never handed out
        private static int ownerUsed;   // owner pool offset 0 means "no list"
        private const int HeadReserve = 64, OwnerReserve = 16 << 20;

        // Head-owner lists grow a few references at a time. Free lists per capacity class:
        // pool offset of the first free list (0 = none); a free list's Count holds the next.
        private const int OwnerClasses = 40;
        private static readonly int[] ownerClassCapacity = OwnerClassCapacities();
        private static readonly int[] ownerFree = new int[OwnerClasses];
        private static int[] OwnerClassCapacities()
        {
            int[] capacity = new int[OwnerClasses];
            int value = 2;
            for (int i = 0; i < OwnerClasses; i++)
            {
                capacity[i] = value;
                value = value < 8 ? value + 2 : (value + (value >> 1) + 1) & ~1;
            }
            return capacity;
        }

        private static void ResetJitPools()
        {
            headsUsed = 1;
            ownerUsed = 16;
            Array.Clear(ownerFree);
        }

        // Below the reserve a compile first resets the code cache, like a full arena.
        private static bool JitPoolsLow() =>
            headsUsed > MemoryLayout.JIT_HEAD_CAPACITY - HeadReserve || MemoryLayout.JIT_OWNER_BYTES - ownerUsed < OwnerReserve || SectionPoolsLow();

        private static JitCacheEntry* CacheEntry(uint physical)
        {
            if (physical < RAM.SIZE_RAM) return cpu.RAM_JitCache + physical;
            if (physical >= RAM.FLASH_BASE) return cpu.ROM_JitCache + (physical - RAM.FLASH_BASE);
            return null;
        }

        // JitCacheEntry.Head is relative to the entry's own cache (RAM or ROM table).
        private static byte* CacheBase(uint physical) =>
            physical < RAM.SIZE_RAM ? (byte*)cpu.RAM_JitCache : (byte*)cpu.ROM_JitCache;

        private static JitHead* HeadAt(uint physical)
        {
            JitCacheEntry* entry = CacheEntry(physical);
            return entry == null || entry->Head == 0 ? null : (JitHead*)(CacheBase(physical) + entry->Head);
        }

        // A compiled byte's page holds code: stores to it take the code-write check.
        private static void MarkCode(uint physical)
        {
            if ((Volatile.Read(ref codePages[physical >> 12]) & 1) != 0) return;
            OrPageFlags(physical >> 12, 1);
            if (physical < RAM.SIZE_RAM) FastClearWritePhysical(physical >> 12);
        }

        private static JitCacheEntry* CodeEntry(uint physical)
        {
            MarkCode(physical);
            return CacheEntry(physical);
        }

        private static JitHead* AllocateHead(uint physical)
        {
            JitCacheEntry* entry = CodeEntry(physical);
            if (entry->Head == 0)
            {
                if (headsUsed >= MemoryLayout.JIT_HEAD_CAPACITY)
                    throw new InvalidOperationException("Xbox JIT head pool exhausted.");
                JitHead* head = cpu.JitHeads + headsUsed++;
                *head = default;
                entry->Head = (uint)((byte*)head - CacheBase(physical));
            }
            return (JitHead*)(CacheBase(physical) + entry->Head);
        }

        private static OwnerList* OwnerListAt(uint offset) => (OwnerList*)(cpu.JitOwners + offset);
        private static uint* OwnerRefs(OwnerList* list) => (uint*)((byte*)list + OwnerList.RefsOffset);
        private static uint OwnerRef(JitHead* head) => ((uint)(head - cpu.JitHeads) << 8) | head->Generation;
        private static JitHead* OwnerHead(uint reference) => cpu.JitHeads + (reference >> 8);

        private static int OwnerClass(int capacity)
        {
            int index = 0;
            while (ownerClassCapacity[index] < capacity) index++;
            return index;
        }

        private static uint AllocateOwnerList(int minimum)
        {
            int index = OwnerClass(minimum);
            uint offset = (uint)ownerFree[index];
            OwnerList* list;
            if (offset != 0)
            {
                list = OwnerListAt(offset);
                ownerFree[index] = list->Count;
            }
            else
            {
                int bytes = OwnerList.RefsOffset + ownerClassCapacity[index] * sizeof(uint);
                if (bytes > MemoryLayout.JIT_OWNER_BYTES - ownerUsed)
                    throw new InvalidOperationException("Xbox JIT head-owner pool exhausted.");
                offset = (uint)ownerUsed;
                ownerUsed += bytes;
                list = OwnerListAt(offset);
                list->Capacity = ownerClassCapacity[index];
            }
            list->Count = 0;
            return offset;
        }

        private static void FreeOwnerList(uint offset)
        {
            OwnerList* list = OwnerListAt(offset);
            int index = OwnerClass(list->Capacity);
            list->Count = ownerFree[index];
            ownerFree[index] = (int)offset;
        }

        // The reference still names the head's current publication.
        private static bool LiveOwner(uint reference)
        {
            JitHead* head = OwnerHead(reference);
            return head->Generation == (byte)reference && head->cacheValid != 0 && head->isBlockHead != 0 &&
                head->isBlockJit != 0 && head->x86Count != 0 && head->x86DelegatePtr != 0;
        }

        // Called while compiling, not on the execution fast path. A byte's
        // head-owner list is pruned in place, then the new head is appended.
        private static void AddOwner(JitCacheEntry* child, JitHead* head)
        {
            uint reference = OwnerRef(head);
            OwnerList* list = child->Owners != 0 ? OwnerListAt(child->Owners) : null;
            int capacity = list != null ? list->Capacity : 0;
            int count = list != null ? Math.Clamp(list->Count, 0, capacity) : 0;
            uint* refs = list != null ? OwnerRefs(list) : null;
            // Append while there is room: invalidation ignores stale owners
            // (LiveOwner) and a duplicate only invalidates the same head twice.
            // A full list is pruned (dead and duplicate owners) before growing.
            if (list != null && count < capacity)
            {
                // Overlapping IA-32 instruction streams may name the same
                // source byte twice during one CFG scan.
                if (count != 0 && refs[count - 1] == reference) return;
                refs[count] = reference;
                list->Count = count + 1;
                return;
            }
            int dst = 0;
            bool present = false;
            for (int i = 0; i < count; i++)
            {
                uint item = refs[i];
                bool same = item == reference;
                if (same && present) continue;
                if (same) present = true;
                // The head is published only after its child references have
                // been registered. Keep the in-progress head.
                if (same || LiveOwner(item)) refs[dst++] = item;
            }
            if (present) { list!->Count = dst; return; }
            if (list == null || dst == capacity)
            {
                uint grown = AllocateOwnerList(dst + 1);
                OwnerList* next = OwnerListAt(grown);
                uint* nextRefs = OwnerRefs(next);
                for (int i = 0; i < dst; i++) nextRefs[i] = refs[i];
                if (list != null) FreeOwnerList(child->Owners);
                child->Owners = grown;
                list = next;
                refs = nextRefs;
            }
            refs[dst++] = reference;
            list->Count = dst;
        }

        private static void RegisterBlockOwners(JitHead* head, int count)
        {
            for (int i = 0; i < count; i++)
                AddOwner(CodeEntry(sourceBytes[i]), head);
        }

        // Every withdrawn or replaced published entry ends all link cells.
        internal static void AdvanceLinkGeneration() { if (state != null) (*(uint*)((byte*)state + CPU.LinkGenerationOffset))++; }

        // A breakpoint was set or cleared here: withdraw every block holding the byte, and
        // forget remembered sections (one may hold it) so none is republished around it.
        internal static void DropCode(uint physical)
        {
            if (codePages == null) return;
            ForgetSections();
            JitCacheEntry* entry = CacheEntry(physical);
            if (entry == null || *(ulong*)entry == 0) return;
            if (entry->Head != 0) Unpublish((JitHead*)(CacheBase(physical) + entry->Head));
            if (entry->Owners == 0) return;
            OwnerList* list = OwnerListAt(entry->Owners);
            uint* refs = OwnerRefs(list);
            int count = Math.Min(list->Count, list->Capacity);
            for (int i = 0; i < count; i++)
                if (LiveOwner(refs[i]))
                    Unpublish(OwnerHead(refs[i]));
            list->Count = 0;
        }

        private static void Unpublish(JitHead* head)
        {
            if (head->x86DelegatePtr == 0)
                return;
            AdvanceLinkGeneration();
            head->cacheValid = 0;
            head->x86Count = 0;
            head->x86DelegatePtr = 0;
        }

        private struct CodeWriteRecord
        {
            internal uint PC, Address;
            internal int Width;
            internal ulong Retired, Value;
        }

        private static readonly CodeWriteRecord[] codeWrites = new CodeWriteRecord[256];
        private static ulong codeWriteCount;

        internal static void ResetCodeWriteHistory() => codeWriteCount = 0;

        private static void RecordCodeWrite(uint address, int width)
        {
            // This is an existing invalidation slow path, not emitted code.
            // PC is the saved continuation PC, not necessarily the writer PC.
            ulong value = 0;
            for (int i = 0; i < Math.Min(width, 8); i++)
            {
                uint offset = unchecked(address + (uint)i);
                if (offset < RAM.SIZE_RAM)
                    value |= (ulong)((byte*)state->MainRAM)[offset] << (i * 8);
                else if (offset >= RAM.FLASH_BASE)
                    value |= (ulong)((byte*)state->FlashBacking)[offset - RAM.FLASH_BASE] << (i * 8);
            }
            codeWrites[(int)(codeWriteCount % (ulong)codeWrites.Length)] = new CodeWriteRecord
            {
                PC = state->PC, Address = address, Width = width,
                Retired = state->RetiredInstructions, Value = value
            };
            codeWriteCount++;
        }

        internal static string ReadCodeWrites()
        {
            System.Text.StringBuilder output = new();
            output.AppendLine($"Managed code-write records: {codeWriteCount}; native invalidation operations: {state->NativeCodeWrites}");
            uint physical = cpu.memory.PhysicalCodeAddress(state->PC);
            output.AppendLine($"Current code physical={physical:X8}");
            ulong start = codeWriteCount > (ulong)codeWrites.Length ? codeWriteCount - (ulong)codeWrites.Length : 0;
            for (ulong i = start; i < codeWriteCount; i++)
            {
                CodeWriteRecord item = codeWrites[(int)(i % (ulong)codeWrites.Length)];
                bool intersects = (ulong)item.Address < (ulong)physical + 15 && (ulong)item.Address + (uint)item.Width > physical;
                if (!intersects && codeWriteCount - i > 16)
                    continue;
                output.AppendLine($"#{i + 1} resume={item.PC:X8} physical={item.Address:X8} width={item.Width} dataLE={item.Value:X16} retired={item.Retired}{(intersects ? " intersects current code" : string.Empty)}");
            }
            return output.ToString();
        }

        // Bits share the pre-existing physical code-page guard. Ordinary RAM
        // stores still execute the identical clean-page check. A renderer watch
        // is armed only for currently retained native color/depth attachments.
        private static void OrPageFlags(uint page, byte flags)
        {
            Interlocked.Or(ref *(int*)(codePages + (page & ~3u)), flags << ((int)(page & 3) * 8));
        }
        private static void AndPageFlags(uint page, byte flags)
        {
            Interlocked.And(ref *(int*)(codePages + (page & ~3u)), ~((~flags & 255) << ((int)(page & 3) * 8)));
        }
        // Lines first: a store that observes the page flag also observes them.
        internal static void WatchSurfacePages(uint start, uint end)
        {
            if (end <= start || codePages == null) return;
            SetLines(CPU.SurfaceLinesOffset, start, end);
            // One pass over the fill log for the freshly armed span (not one
            // per page): pages already watched have no write entry to clear.
            uint first = uint.MaxValue, last = 0;
            for (uint page = start >> 12; page <= (end - 1) >> 12; page++)
                if ((Volatile.Read(ref codePages[page]) & 6) == 0)
                {
                    OrPageFlags(page, 2);
                    if (first == uint.MaxValue) first = page;
                    last = page;
                }
            if (first != uint.MaxValue) FastClearWritePhysical(first, last - first + 1);
        }
        // Renderer thread, decoded texture cache: watch these pages again, also
        // those a CPU store already marked dirty (the texture is decoded after
        // this, so a store before it is part of the decoded contents).
        internal static void RearmSurfacePages(uint start, uint end)
        {
            if (end <= start || codePages == null) return;
            uint first = start >> 12, last = (end - 1) >> 12;
            bool fresh = false;
            SetLines(CPU.SurfaceLinesOffset, start, end);
            for (uint page = first; page <= last; page++)
            {
                byte flags = Volatile.Read(ref codePages[page]);
                if ((flags & 6) == 2) continue;
                if ((flags & 4) != 0) AndPageFlags(page, 0xFB);
                OrPageFlags(page, 2);
                fresh = true;
            }
            if (fresh) FastClearWritePhysical(first, last - first + 1);
        }
        internal static void UnwatchSurfacePages(uint start, uint end, uint otherStart, uint otherEnd)
        {
            if (end <= start || codePages == null) return;
            for (uint page = start >> 12; page <= (end - 1) >> 12; page++)
                if (otherEnd <= otherStart || page < (otherStart >> 12) || page > ((otherEnd - 1) >> 12))
                {
                    AndPageFlags(page, 0xF9);
                    if (page < RAM.SIZE_RAM >> 12) *(ulong*)((byte*)state + CPU.SurfaceLinesOffset + page * 8) = 0;
                }
        }
        // A host write dirties a watched page only through a watched line.
        private static bool SurfaceLinesHit(uint page, ulong start, ulong end)
        {
            if (state == null || page >= RAM.SIZE_RAM >> 12) return true;
            ulong from = Math.Max(start, (ulong)page << 12), to = Math.Min(end, ((ulong)page + 1) << 12);
            int first = (int)((from >> 6) & 63), last = (int)(((to - 1) >> 6) & 63);
            ulong mask = (ulong.MaxValue << first) & (ulong.MaxValue >> (63 - last));
            return (Volatile.Read(ref *(ulong*)((byte*)state + CPU.SurfaceLinesOffset + page * 8)) & mask) != 0;
        }
        internal static bool SurfacePagesChanged(uint start, uint end)
        {
            if (end <= start || codePages == null) return true;
            uint page = start >> 12, last = (end - 1) >> 12;
            while (page <= last)
            {
                if ((page & 7) == 0 && last - page >= 7)
                {
                    if ((Volatile.Read(ref *(ulong*)(codePages + page)) & 0x0606060606060606UL) != 0x0202020202020202UL) return true;
                    page += 8;
                    continue;
                }
                if ((Volatile.Read(ref codePages[page++]) & 6) != 2) return true;
            }
            return false;
        }
        internal static void InvalidateRange(uint address, int width, bool hostWrite = true)
        {
            if (width <= 0 || codePages == null)
                return;
            if (address < RAM.RAM_APERTURE || address >= 0xF0000000 && address < 0xF8000000)
                address &= RAM.RAM_MASK;
            bool recorded = false;
            ulong activeFlags = hostWrite ? 0x0303030303030303UL : 0x0101010101010101UL;
            ulong end = Math.Min((ulong)address + (uint)width, 0x100000000UL);
            for (ulong offset = address; offset < end;)
            {
                uint physicalPage = (uint)(offset >> 12);
                byte pageFlags = Volatile.Read(ref codePages[physicalPage]);
                if (hostWrite && (pageFlags & 2) != 0 && SurfaceLinesHit(physicalPage, offset, end))
                {
                    OrPageFlags(physicalPage, 4);
                    AndPageFlags(physicalPage, 0xFD);
                }
                if ((pageFlags & 1) == 0)
                {
                    // A large device DMA often covers hundreds of data-only pages.
                    // Skip eight known-clean page flags in one x64 load; retain
                    // the exact byte walk for every page containing compiled code.
                    ulong page = offset >> 12;
                    ulong lastPage = (end - 1) >> 12;
                    while (lastPage - page >= 7 && (*(ulong*)(codePages + page) & activeFlags) == 0)
                    {
                        page += 8;
                        if (page > lastPage) break;
                    }
                    if (page > lastPage) break;
                    offset = page == (offset >> 12) ? (offset | 0xFFFUL) + 1 : page << 12;
                    continue;
                }
                uint physical = (uint)offset++;
                JitCacheEntry* child = CacheEntry(physical);
                if (child == null || *(ulong*)child == 0)
                    continue;
                JitHead* own = child->Head != 0 ? (JitHead*)(CacheBase(physical) + child->Head) : null;
                OwnerList* list = child->Owners != 0 ? OwnerListAt(child->Owners) : null;
                if (!recorded && (own != null && own->x86DelegatePtr != 0 || list != null && list->Count != 0))
                {
                    RecordCodeWrite(address, width);
                    recorded = true;
                }
                if (own != null)
                {
                    own->cacheValid = 0;
                    Unpublish(own);
                }
                if (list == null) continue;
                uint* refs = OwnerRefs(list);
                int count = Math.Min(list->Count, list->Capacity);
                for (int i = 0; i < count; i++)
                    if (LiveOwner(refs[i]))
                        Unpublish(OwnerHead(refs[i]));
                list->Count = 0;
            }
        }
    }
}
