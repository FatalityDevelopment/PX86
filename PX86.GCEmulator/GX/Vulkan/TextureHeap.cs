using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Texture images, decode buffers and upload buffers are sub-allocated
        // from large device-memory chunks. A new texture then costs no
        // vkAllocateMemory (each one is a kernel call and counts against
        // maxMemoryAllocationCount), and upload chunks stay persistently
        // mapped, so filling an upload buffer needs no vkMapMemory/vkUnmapMemory.
        private struct HeapSlot
        {
            public VkDeviceMemory Memory;
            public ulong Offset;
            public byte* Mapped;   // persistent mapping of Offset (host-visible pools only)
            public int Pool;
            public int Class;      // size class; -1 = dedicated allocation
            public readonly bool IsNull => Memory == VkDeviceMemory.Null;
        }

        private sealed class HeapPool
        {
            public uint TypeBits;
            public VkMemoryPropertyFlags Flags;
            public bool Image;     // optimal images never share a chunk with buffers (bufferImageGranularity)
            public int MemoryType;
            public readonly List<VkDeviceMemory> Chunks = new();
            public readonly List<nint> Bases = new();
            public int Current = -1;
            public ulong Used;
            public readonly List<HeapSlot>[] Free = NewFreeLists();
        }

        private const ulong HeapChunkBytes = 32UL * 1024 * 1024;
        // Size classes: (4..7) << (k + 10) bytes, 4 KiB to 8 MiB, at most 25% slack.
        private const int HeapClasses = 45;
        private static readonly ulong[] heapClassBytes = MakeHeapClasses();
        private readonly List<HeapPool> heapPools = new();

        private static ulong[] MakeHeapClasses()
        {
            var bytes = new ulong[HeapClasses];
            for (int c = 0; c < HeapClasses; c++) bytes[c] = (ulong)(4 + (c & 3)) << ((c >> 2) + 10);
            return bytes;
        }

        private static List<HeapSlot>[] NewFreeLists()
        {
            var lists = new List<HeapSlot>[HeapClasses];
            for (int i = 0; i < lists.Length; i++) lists[i] = new List<HeapSlot>();
            return lists;
        }

        private int HeapPoolFor(uint typeBits, VkMemoryPropertyFlags flags, bool image)
        {
            for (int i = 0; i < heapPools.Count; i++)
            {
                HeapPool pool = heapPools[i];
                if (pool.TypeBits == typeBits && pool.Flags == flags && pool.Image == image) return i;
            }
            int type = FindMemoryType(typeBits, flags);
            if (type < 0) return type;
            heapPools.Add(new HeapPool { TypeBits = typeBits, Flags = flags, Image = image, MemoryType = type });
            return heapPools.Count - 1;
        }

        private int HeapAllocate(in VkMemoryRequirements requirements, VkMemoryPropertyFlags flags, bool image, out HeapSlot slot)
        {
            slot = default;
            int poolIndex = HeapPoolFor(requirements.memoryTypeBits, flags, image);
            if (poolIndex < 0) return poolIndex;
            HeapPool pool = heapPools[poolIndex];
            bool mapped = (flags & VkMemoryPropertyFlags.HostVisible) != 0;
            ulong alignment = Math.Max(requirements.alignment, 1);
            int cls = 0;
            while (cls < HeapClasses && heapClassBytes[cls] < requirements.size) cls++;
            VkResult result;
            if (cls == HeapClasses)
            {
                // Larger than any class: its own allocation.
                var dedicated = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)pool.MemoryType };
                result = api.vkAllocateMemory(&dedicated, out slot.Memory);
                if (result != VkResult.Success) { ErrorContext = $"GX texture memory: {result}."; return -2; }
                if (mapped)
                {
                    void* address;
                    result = api.vkMapMemory(slot.Memory, 0, requirements.size, 0, &address);
                    if (result != VkResult.Success) { ErrorContext = $"GX texture memory mapping: {result}."; return -2; }
                    slot.Mapped = (byte*)address;
                }
                slot.Pool = poolIndex;
                slot.Class = -1;
                return 0;
            }
            List<HeapSlot> free = pool.Free[cls];
            for (int i = free.Count - 1; i >= 0; i--)
            {
                if (free[i].Offset % alignment != 0) continue;
                slot = free[i];
                free.RemoveAt(i);
                return 0;
            }
            ulong size = heapClassBytes[cls];
            ulong offset = pool.Current < 0 ? 0 : (pool.Used + alignment - 1) / alignment * alignment;
            if (pool.Current < 0 || offset + size > HeapChunkBytes)
            {
                // Chunks survive ReleaseTextures; only a new high-water mark allocates.
                if (pool.Current + 1 < pool.Chunks.Count) pool.Current++;
                else
                {
                    var allocation = new VkMemoryAllocateInfo { allocationSize = HeapChunkBytes, memoryTypeIndex = (uint)pool.MemoryType };
                    result = api.vkAllocateMemory(&allocation, out VkDeviceMemory chunk);
                    if (result != VkResult.Success) { ErrorContext = $"GX texture memory: {result}."; return -2; }
                    void* address = null;
                    if (mapped)
                    {
                        result = api.vkMapMemory(chunk, 0, HeapChunkBytes, 0, &address);
                        if (result != VkResult.Success) { api.vkFreeMemory(chunk); ErrorContext = $"GX texture memory mapping: {result}."; return -2; }
                    }
                    pool.Chunks.Add(chunk);
                    pool.Bases.Add((nint)address);
                    pool.Current = pool.Chunks.Count - 1;
                }
                offset = 0;
            }
            pool.Used = offset + size;
            slot.Memory = pool.Chunks[pool.Current];
            slot.Offset = offset;
            slot.Mapped = mapped ? (byte*)pool.Bases[pool.Current] + offset : null;
            slot.Pool = poolIndex;
            slot.Class = cls;
            return 0;
        }

        private void HeapFree(ref HeapSlot slot)
        {
            if (slot.IsNull) return;
            if (slot.Class < 0) api.vkFreeMemory(slot.Memory);
            else heapPools[slot.Pool].Free[slot.Class].Add(slot);
            slot = default;
        }

        // Every slot has been freed (all textures and scratch released):
        // keep the chunks for reuse and start carving them again.
        private void HeapReset()
        {
            foreach (HeapPool pool in heapPools)
            {
                foreach (List<HeapSlot> free in pool.Free) free.Clear();
                pool.Current = pool.Chunks.Count != 0 ? 0 : -1;
                pool.Used = 0;
            }
        }

        private void HeapDestroy()
        {
            foreach (HeapPool pool in heapPools)
                foreach (VkDeviceMemory chunk in pool.Chunks) api.vkFreeMemory(chunk);
            heapPools.Clear();
        }
    }
}
