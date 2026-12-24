using PX86;
using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // ==================================================================================
        //  Owner lists, in native memory.
        //
        //  Every compiled instruction records the block heads that own it, so a write to it
        //  can invalidate them (ICacheEntry.blockOwners / ownerCount, read by the native
        //  store footer and the managed invalidator alike). Those lists used to be a managed
        //  int[] per instruction, each pinned by its own GCHandle so the native side could
        //  read it: hundreds of thousands of pinned objects that every garbage collection
        //  walked, created as the game reached new code and never released -- compiles and
        //  collections both got slower the longer a session ran.
        //
        //  Here a list is a block of 4 << k ints carved from one native pool, preceded by a
        //  header holding its capacity and its count. A cache entry names its list by offset
        //  into the pool, in 28 bits beside its flags (OwnersAndFlags). A list that fills moves to the next size class and
        //  its old block goes on that class's free list, where the next list of that size
        //  takes it. Nothing is managed, nothing is pinned, nothing is remembered beyond the
        //  lists that exist. Only the EE thread touches owner lists (compiles, the store
        //  footer, the DMA invalidator), so a freed block is reusable at once.
        // ==================================================================================
        // The EE's owner lists. The IOP keeps its own store (JITx86_R3000A.IopOwners): the two
        // CPUs reset independently.
        internal static readonly OwnerStore EeOwners = new OwnerStore();

        internal sealed unsafe class OwnerStore
        {
            private const int HeaderBytes = 8;               // capacity, then count
            private const int ChunkBytes = 1 << 20;
            private const int PoolBytes = 512 << 20;         // reserved only: chunks are committed as lists need them
            private const int Classes = 24;

            // The pool's address never changes, so emitted code holds it.
            internal readonly byte* Base = Reserve();
            private int committed;
            private int used = FirstBlock;
            private const int FirstBlock = 8;                // offset 0 is no list

            // An entry's word: the list's pool offset (a multiple of 8) in the high 28 bits as
            // offset / 8, the entry's flags in the low four.
            internal const uint FlagBits = 15;
            internal const int OffsetShift = 1;              // (word & ~FlagBits) >> 1 is the offset

            internal int* List(uint word) => (word & ~FlagBits) == 0 ? null : (int*)(Base + ((word & ~FlagBits) >> OffsetShift));
            internal uint Word(int* list) => list == null ? 0 : (uint)((byte*)list - Base) << OffsetShift;

            private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, PAGE_NOACCESS = 0x01, PAGE_READWRITE = 0x04;
            [DllImport("kernel32", SetLastError = true)]
            private static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protect);

            private static byte* Reserve()
            {
                // Elsewhere an untouched allocation takes no memory by itself.
                byte* at = OperatingSystem.IsWindows()
                    ? (byte*)VirtualAlloc(null, PoolBytes, MEM_RESERVE, PAGE_NOACCESS)
                    : (byte*)NativeMemory.AlignedAlloc(PoolBytes, 4096);
                if (at == null)
                    throw new OutOfMemoryException("Unable to reserve the JIT owner-list pool.");
                return at;
            }
            // A free block's first eight bytes link to the next free block of its class.
            private readonly long[] freeHeads = new long[Classes];

            internal static int Capacity(int* list) => list == null ? 0 : list[-2];
            internal static int Count(int* list) => list == null ? 0 : list[-1];
            // Emitted code reads the count here, before the list.
            internal const int CountOffset = -4;

            internal int* Allocate(int minimumCapacity)
            {
                int sizeClass = 0;
                while ((4 << sizeClass) < minimumCapacity)
                    sizeClass++;
                int capacity = 4 << sizeClass;

                long head = freeHeads[sizeClass];
                if (head != 0)
                {
                    int* reused = (int*)head;
                    freeHeads[sizeClass] = *(long*)reused;
                    reused[-1] = 0;
                    return reused;
                }

                int blockBytes = HeaderBytes + (capacity << 2);
                if (used + blockBytes > committed)
                {
                    int step = (used + blockBytes - committed + ChunkBytes - 1) & ~(ChunkBytes - 1);
                    if (step > PoolBytes - committed)
                        throw new InvalidOperationException("JIT owner-list pool exhausted.");
                    if (OperatingSystem.IsWindows() && VirtualAlloc(Base + committed, (nuint)step, MEM_COMMIT, PAGE_READWRITE) == null)
                        throw new OutOfMemoryException("Unable to commit the JIT owner-list pool.");
                    committed += step;
                }
                byte* block = Base + used;
                used += blockBytes;
                int* list = (int*)(block + HeaderBytes);
                list[-2] = capacity;
                list[-1] = 0;
                return list;
            }

            internal void Free(int* list)
            {
                if (list == null)
                    return;
                int sizeClass = System.Numerics.BitOperations.Log2((uint)list[-2]) - 2;
                *(long*)list = freeHeads[sizeClass];
                freeHeads[sizeClass] = (long)list;
            }

            // A stopped CPU reset clears every entry. Reuse the committed pool from its
            // beginning on the next run.
            internal void ReleaseAll()
            {
                Array.Clear(freeHeads);
                used = FirstBlock;
            }
        }
    }
}
