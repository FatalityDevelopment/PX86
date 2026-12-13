using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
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
            internal void Dispose()
            {
                for (int i = 0; i < chunkCount; i++)
                    NativeMemory.AlignedFree((void*)chunks[i]);
                chunkCount = 0;
                ReleaseAll();
            }
        }

        private static readonly OwnerStore owners = new();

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
                // Overlapping IA-32 instruction streams may name the same
                // source byte twice during one CFG scan. Do not add the
                // same reverse owner twice.
                if (count != 0 && owners[count - 1].Head == head && owners[count - 1].Entry == entry)
                    return;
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
                if (sameEntry && present) continue;
                if (sameEntry) present = true;
                // The head is published only after its child references have
                // been registered. Keep the in-progress head even though its
                // publication gate is not yet enabled.
                if (sameEntry || LiveOwner(item)) owners[dst++] = item;
            }
            if (present) { child->ownerCount = dst; return; }
            if (owners == null || dst == capacity)
            {
                CodeOwner* next = JITx86_x86ia32.owners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < dst; i++) next[i] = owners[i];
                JITx86_x86ia32.owners.Free(owners);
                owners = next;
                child->blockOwners = (nint)owners;
            }
            owners[dst++] = new CodeOwner { Head = head, Entry = entry };
            child->ownerCount = dst;
        }

        private static Assembly.ICacheEntry* PhysicalICache(uint physical)
        {
            if (physical < RAM.SIZE_RAM)
                return cpu.ramInstructionPointer[physical];
            if (physical >= RAM.FLASH_BASE)
                return cpu.romInstructionPointer[physical - RAM.FLASH_BASE];
            return null;
        }

        private static Assembly.ICacheEntry* AllocateICache(uint physical)
        {
            Assembly.ICacheEntry** slot = physical < RAM.SIZE_RAM
                ? cpu.ramInstructionPointer + physical
                : cpu.romInstructionPointer + (physical - RAM.FLASH_BASE);
            if (*slot == null)
            {
                *slot = (Assembly.ICacheEntry*)NativeMemory.AllocZeroed((nuint)sizeof(Assembly.ICacheEntry));
                if ((Volatile.Read(ref codePages[physical >> 12]) & 1) == 0)
                {
                    OrPageFlags(physical >> 12, 1);
                    if (physical < RAM.SIZE_RAM) FastClearWritePhysical(physical >> 12);
                }
            }
            return *slot;
        }

        private static void RegisterBlockOwners(Assembly.ICacheEntry* head, nint entry, int count)
        {
            for (int i = 0; i < count; i++)
            {
                Assembly.ICacheEntry* child = AllocateICache(sourceBytes[i]);
                AddOwner(child, (nint)head, entry);
            }
        }

        private static void Unpublish(Assembly.ICacheEntry* head)
        {
            if (head->x86DelegatePtr == 0)
                return;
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
            for (uint page = start >> 12; page <= (end - 1) >> 12; page++)
                if ((Volatile.Read(ref codePages[page]) & 6) == 0)
                {
                    OrPageFlags(page, 2);
                    FastClearWritePhysical(page);
                }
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
                Assembly.ICacheEntry* child = PhysicalICache((uint)offset++);
                if (child == null)
                    continue;
                if (!recorded && (child->x86DelegatePtr != 0 || child->ownerCount != 0))
                {
                    RecordCodeWrite(address, width);
                    recorded = true;
                }
                child->cacheValid = 0;
                Unpublish(child);
                CodeOwner* list = (CodeOwner*)child->blockOwners;
                int count = Math.Min(child->ownerCount, OwnerStore.Capacity(list));
                for (int i = 0; i < count; i++)
                    if (LiveOwner(list[i]))
                        Unpublish((Assembly.ICacheEntry*)list[i].Head);
                child->ownerCount = 0;
            }
        }
    }
}
