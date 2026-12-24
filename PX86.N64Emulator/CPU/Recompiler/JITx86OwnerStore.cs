using PX86;
using System;
using System.Runtime.InteropServices;

namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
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
        //  Here a list is a block of 4 << k ints carved from large native chunks, preceded by
        //  a header holding its capacity. A list that fills moves to the next size class and
        //  its old block goes on that class's free list, where the next list of that size
        //  takes it. Nothing is managed, nothing is pinned, nothing is remembered beyond the
        //  lists that exist. Only the EE thread touches owner lists (compiles, the store
        //  footer, the DMA invalidator), so a freed block is reusable at once.
        // ==================================================================================
        // The VR4300's owner lists. The RSP keeps its own store: the two CPUs reset
        // independently.
        internal static readonly OwnerStore Vr4300Owners = new OwnerStore();

        internal sealed unsafe class OwnerStore
        {
            private const int HeaderBytes = 8;               // capacity, then the size class
            private const int ChunkBytes = 4 << 20;
            private const int Classes = 24;

            private long[] chunks = new long[64];   // chunk addresses
            private int chunkCount;
            private int chunkIndex = -1;
            private int chunkUsed = ChunkBytes;
            // A free block's first eight bytes link to the next free block of its class.
            private readonly long[] freeHeads = new long[Classes];

            internal static int Capacity(int* list) => list == null ? 0 : list[-2];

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
                    return reused;
                }

                int blockBytes = HeaderBytes + (capacity << 2);
                if (chunkUsed + blockBytes > ChunkBytes)
                {
                    chunkIndex++;
                    if (chunkIndex == chunkCount)
                    {
                        if (chunkCount == chunks.Length)
                            Array.Resize(ref chunks, chunks.Length * 2);
                        chunks[chunkCount++] = (long)NativeMemory.AlignedAlloc(ChunkBytes, 64);
                    }
                    chunkUsed = 0;
                }
                byte* block = (byte*)chunks[chunkIndex] + chunkUsed;
                chunkUsed += blockBytes;
                int* list = (int*)(block + HeaderBytes);
                list[-2] = capacity;
                list[-1] = sizeClass;
                return list;
            }

            internal void Free(int* list)
            {
                if (list == null)
                    return;
                int sizeClass = list[-1];
                *(long*)list = freeHeads[sizeClass];
                freeHeads[sizeClass] = (long)list;
            }

            // A stopped CPU reset clears every owner pointer. Reuse the existing chunks
            // from their beginning on the next run.
            internal void ReleaseAll()
            {
                Array.Clear(freeHeads);
                chunkIndex = -1;
                chunkUsed = ChunkBytes;
            }

            // The game closed: the chunks go too.
            internal void ReleaseMemory()
            {
                ReleaseAll();
                for (int i = 0; i < chunkCount; i++)
                    NativeMemory.AlignedFree((void*)chunks[i]);
                chunkCount = 0;
            }
        }
    }
}
