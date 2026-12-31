using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vortice.Vulkan;

namespace PX86.PS2Emulator.GS.Vulkan
{
    internal sealed unsafe class VkStreamBuffer : IDisposable
    {
        private readonly VkGsDevice device;
        private readonly ulong regionSize;
        private VkDeviceMemory memory;
        private byte* mapped;
        // An optional cached host copy the stream is written through (allocated once, with
        // the buffer). Everything the CPU writes lands here; what the next submission can
        // read is copied to the mapped memory in one sequential pass right before it is
        // submitted (FlushShadow). Readers of what was written (the wave packer rewriting a
        // batch's indices) then read cached memory instead of the write-combined mapping.
        // One region: a slot's writes are copied out before the next slot's begin.
        private byte* shadow;
        private ulong shadowFlushed; // region offset up to which the current slot is copied
        private ulong heldFrom = ulong.MaxValue; // region offset the next copy stops at (HoldBack)
        private ulong regionOffset; // bump pointer within the current frame's region
        private int currentSlot = -1;
        private string name;

        public VkBuffer Buffer { get; private set; }

        // The host address of a buffer offset this stream returned (to read back what was
        // written there: the memory is write-combined, so use streaming loads).
        public byte* HostPointer(ulong bufferOffset) => shadow != null ? shadow + bufferOffset % regionSize : mapped + bufferOffset;
        public VkStreamBuffer(VkGsDevice device, ulong sizePerFrame, VkBufferUsageFlags usage, string name,
            bool cpuShadow = false)
        {
            this.device = device;
            this.name = name;
            regionSize = sizePerFrame;
            Buffer = device.CreateBuffer(sizePerFrame * VkGsDevice.FramesInFlight, usage,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
                out memory, out void* p);
            mapped = (byte*)p;
            if (cpuShadow)
                shadow = (byte*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(
                    (nuint)sizePerFrame, 64);
        }

        // Before a submission: the current slot's writes since the last copy, to the mapped
        // memory the GPU reads. Allocation only bumps forward, and nothing writes below what
        // an earlier submission already reads, so the range [copied, allocated) is all of it.
        public void FlushShadow()
        {
            if (shadow == null || currentSlot < 0)
                return;
            ulong end = Math.Min(regionOffset, heldFrom);
            if (shadowFlushed < end)
            {
                ulong at = (ulong)currentSlot * regionSize + shadowFlushed;
                CopyToMapped(shadow + shadowFlushed, mapped + at, (long)(end - shadowFlushed));
            }
            shadowFlushed = end;
            heldFrom = ulong.MaxValue;
        }

        // Not Buffer.MemoryCopy: its string instructions write memory the graphics card reads
        // a few bytes at a time.
        private static void CopyToMapped(byte* from, byte* to, long bytes)
        {
            if (bytes < 32)
            {
                for (; bytes >= 4; bytes -= 4, from += 4, to += 4) *(uint*)to = *(uint*)from;
                for (; bytes > 0; bytes--) *to++ = *from++;
                return;
            }
            byte* last = from + bytes - 32;
            byte* lastTo = to + bytes - 32;
            for (; from + 96 < last; from += 128, to += 128)
            {
                if (Sse.IsSupported)
                {
                    Sse.Prefetch0(from + 1024);
                    Sse.Prefetch0(from + 1088);
                }
                Vector256<byte> a = Vector256.Load(from), b = Vector256.Load(from + 32);
                Vector256<byte> c = Vector256.Load(from + 64), d = Vector256.Load(from + 96);
                a.Store(to);
                b.Store(to + 32);
                c.Store(to + 64);
                d.Store(to + 96);
            }
            for (; from < last; from += 32, to += 32) Vector256.Load(from).Store(to);
            Vector256.Load(last).Store(lastTo);
        }

        // For the next submission alone: what was written from bufferOffset on is a batch still
        // being collected. Nothing submitted reads it, and it may still be changed before it is
        // drawn (the wave packer rewrites its indices): it is copied with the one that draws it.
        public void HoldBack(ulong bufferOffset)
        {
            if (shadow != null && currentSlot >= 0)
                heldFrom = bufferOffset - (ulong)currentSlot * regionSize;
        }

        public void ReleaseHeld() => heldFrom = ulong.MaxValue;

        // With the device idle and nothing left to submit: the copy holds nothing needed.
        internal void ReleaseShadowPages()
        {
            if (shadow != null)
                PageRelease.Clear(shadow, (nuint)regionSize);
        }

        // Reserves size bytes aligned to `alignment`; returns the buffer offset and a
        // host pointer to fill. Returns false when the frame's region is exhausted
        // (caller should drop the work and log — sized so real workloads never hit it).
        // Every alignment this is given is a power of two (4, 8, and the device's UBO
        // offset alignment, which Vulkan requires to be one), so rounding up is a mask,
        // not the 64-bit divide and multiply it used to be -- these run several times per
        // queued triangle.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool CanAllocate(int size, int alignment)
        {
            if (size < 0 || alignment <= 0)
                return false;

            ulong offset = device.CurrentFrameSlot != currentSlot ? 0UL : regionOffset;
            ulong alignMask = (ulong)alignment - 1;
            ulong aligned = (offset + alignMask) & ~alignMask;
            return aligned + (ulong)size <= regionSize;
        }

        // The buffer offset the next Allocate with this alignment would return, when it
        // fits. Lets a caller that builds indices against a contiguous batch confirm the
        // next allocation really follows it before writing anything.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public ulong NextOffset(int alignment)
        {
            int slot = device.CurrentFrameSlot;
            ulong offset = slot != currentSlot ? 0UL : regionOffset;
            ulong alignMask = (ulong)alignment - 1;
            return (ulong)slot * regionSize + ((offset + alignMask) & ~alignMask);
        }

        public bool CanAllocateRepeated(int size, int alignment, int count)
        {
            if (size < 0 || alignment <= 0 || count < 0)
                return false;

            ulong offset = device.CurrentFrameSlot != currentSlot ? 0UL : regionOffset;
            for (int i = 0; i < count; i++)
            {
                offset = (offset + (ulong)alignment - 1) & ~((ulong)alignment - 1);
                offset += (ulong)size;
                if (offset > regionSize)
                    return false;
            }
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool Allocate(int size, int alignment, out ulong bufferOffset, out byte* hostPtr)
        {
            if (device.CurrentFrameSlot != currentSlot)
            {
                currentSlot = device.CurrentFrameSlot;
                regionOffset = 0;
                shadowFlushed = 0;
            }

            ulong alignMask = (ulong)alignment - 1;
            ulong aligned = (regionOffset + alignMask) & ~alignMask;
            if (aligned + (ulong)size > regionSize)
            {
                bufferOffset = 0;
                hostPtr = null;
                return false;
            }

            ulong baseOffset = (ulong)currentSlot * regionSize;
            bufferOffset = baseOffset + aligned;
            hostPtr = shadow != null ? shadow + aligned : mapped + bufferOffset;
            regionOffset = aligned + (ulong)size;
            return true;
        }

        // Takes back the unwritten end of the allocation just made.
        internal void GiveBack(int size) => regionOffset -= (ulong)size;

        // Called immediately after a recording-slot rollover, before this stream is
        // allocated in the new slot. Pending geometry must belong to the submission
        // which will read it; the old slot's fence cannot protect a later draw.
        internal void MovePendingToCurrentSlot(ref ulong bufferOffset, int size)
        {
            int slot = device.CurrentFrameSlot;
            ulong destination = (ulong)slot * regionSize;
            if (bufferOffset >= destination && bufferOffset < destination + regionSize)
                return;
            System.Buffer.MemoryCopy(HostPointer(bufferOffset), HostPointer(destination), regionSize, (ulong)size);
            currentSlot = slot;
            regionOffset = (ulong)size;
            shadowFlushed = 0;
            bufferOffset = destination;
        }

        // Reclaims the unused tail of the most recent allocation when no later
        // allocation from this stream has occurred. Primitive-run reservation uses
        // this to keep the mapped range contiguous without forcing a draw flush merely
        // because the GIF packet's upper-bound reservation was larger than its output.
        public bool TryShrinkLastAllocation(ulong bufferOffset, int allocatedSize, int usedSize)
        {
            if (allocatedSize < 0 || usedSize < 0 || usedSize > allocatedSize ||
                device.CurrentFrameSlot != currentSlot)
                return false;

            ulong baseOffset = (ulong)currentSlot * regionSize;
            if (bufferOffset < baseOffset)
                return false;

            ulong localOffset = bufferOffset - baseOffset;
            if (localOffset + (ulong)allocatedSize != regionOffset)
                return false;

            regionOffset = localOffset + (ulong)usedSize;
            if (shadowFlushed > regionOffset)
                shadowFlushed = regionOffset;
            return true;
        }


        public void Dispose()
        {
            if (Buffer != VkBuffer.Null)
            {
                device.Api.vkDestroyBuffer(Buffer);
                device.Api.vkFreeMemory(memory);
                Buffer = VkBuffer.Null;
                memory = VkDeviceMemory.Null;
                mapped = null;
            }
            if (shadow != null)
            {
                System.Runtime.InteropServices.NativeMemory.AlignedFree(shadow);
                shadow = null;
            }
        }
    }
}
