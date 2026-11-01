using PX86;
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PX86.PS2Emulator.HWController
{
    // SPSC PCM queue with native-visible storage.  The SPU2 x86 producer writes this
    // directly; the emulation thread drains to the host AudioSystem.  No managed method is entered
    // from the native SPU2 frame loop.
    internal unsafe sealed class AudioBuffer : IDisposable
    {
        internal const int CapacityFrames = 32768;
        internal const int FrameMask = CapacityFrames - 1;
        internal const int MaxQueuedFrames = CapacityFrames - 1;

        [StructLayout(LayoutKind.Explicit, Size = 0x20)]
        internal struct NativeQueueState
        {
            [FieldOffset(0x00)] public uint ReadFrame;
            [FieldOffset(0x04)] public uint WriteFrame;
            [FieldOffset(0x08)] public uint DroppedStereoFrames;
            [FieldOffset(0x0C)] public uint UnderrunStereoFrames;
            [FieldOffset(0x10)] public uint PushedStereoFrames;
            [FieldOffset(0x14)] public uint ConsumedStereoFrames;
            [FieldOffset(0x18)] public uint DiscardedStereoFrames;
        }

        private readonly short[] leftBuffer = new short[CapacityFrames];
        private readonly short[] rightBuffer = new short[CapacityFrames];
        private GCHandle leftHandle;
        private GCHandle rightHandle;
        private bool disposed;

        internal readonly NativeQueueState* NativeState;
        internal readonly short* LeftPtr;
        internal readonly short* RightPtr;

        internal AudioBuffer()
        {
            leftHandle = GCHandle.Alloc(leftBuffer, GCHandleType.Pinned);
            rightHandle = GCHandle.Alloc(rightBuffer, GCHandleType.Pinned);
            LeftPtr = (short*)leftHandle.AddrOfPinnedObject();
            RightPtr = (short*)rightHandle.AddrOfPinnedObject();
            NativeState = (NativeQueueState*)NativeMemory.AllocZeroed(1, (nuint)sizeof(NativeQueueState));
        }

        // Managed reference path only.  AdvanceX86 never enters this method.
        public void Push(short left, short right)
        {
            NativeQueueState* q = NativeState;
            uint write = q->WriteFrame;
            uint read = Volatile.Read(ref q->ReadFrame);
            if (unchecked(write - read) >= MaxQueuedFrames)
            {
                q->DroppedStereoFrames++;
                return;
            }

            int slot = (int)(write & FrameMask);
            leftBuffer[slot] = left;
            rightBuffer[slot] = right;
            Volatile.Write(ref q->WriteFrame, write + 1u);
            q->PushedStereoFrames++;
        }

        public void Clear()
        {
            NativeQueueState* q = NativeState;
            uint write = Volatile.Read(ref q->WriteFrame);
            Volatile.Write(ref q->ReadFrame, write);
            q->DroppedStereoFrames = 0;
            q->UnderrunStereoFrames = 0;
            q->PushedStereoFrames = 0;
            q->ConsumedStereoFrames = 0;
            q->DiscardedStereoFrames = 0;
        }

        // Called by the emulation thread to reset the pending host-bound PCM. Discard PCM queued during uncapped execution.
        // Preserve the native producer/consumer counters and SPU2 emulation state.
        public void FlushPending()
        {
            NativeQueueState* q = NativeState;
            uint read = q->ReadFrame;
            uint write = Volatile.Read(ref q->WriteFrame);
            q->DiscardedStereoFrames += unchecked(write - read);
            Volatile.Write(ref q->ReadFrame, write);
        }

        // Consumer-only: the producer never moves ReadFrame or overwrites unread PCM.
        public bool DiscardExcessFrames(uint maximum, uint retain, short[] spliceLeft, short[] spliceRight)
        {
            NativeQueueState* q = NativeState;
            uint read = q->ReadFrame;
            uint write = Volatile.Read(ref q->WriteFrame);
            uint available = unchecked(write - read);
            if (available <= maximum)
                return false;

            // Preserve the beginning of the old PCM stream for a short overlap
            // with the newer stream. The consumer must copy it before advancing
            // ReadFrame, since the native producer can then reuse those slots.
            for (int i = 0; i < spliceLeft.Length; i++)
            {
                int slot = (int)((read + (uint)i) & FrameMask);
                spliceLeft[i] = leftBuffer[slot];
                spliceRight[i] = rightBuffer[slot];
            }

            uint discarded = available - retain;
            Volatile.Write(ref q->ReadFrame, unchecked(read + discarded));
            q->DiscardedStereoFrames += discarded;
            return true;
        }

        public bool TryPopStereo(out short left, out short right)
        {
            NativeQueueState* q = NativeState;
            uint read = q->ReadFrame;
            uint write = Volatile.Read(ref q->WriteFrame);
            if (read == write)
            {
                left = 0;
                right = 0;
                q->UnderrunStereoFrames++;
                return false;
            }

            int slot = (int)(read & FrameMask);
            left = leftBuffer[slot];
            right = rightBuffer[slot];
            Volatile.Write(ref q->ReadFrame, read + 1u);
            q->ConsumedStereoFrames++;
            return true;
        }

        public int AvailableStereoFrames
        {
            get
            {
                NativeQueueState* q = NativeState;
                return (int)unchecked(Volatile.Read(ref q->WriteFrame) - Volatile.Read(ref q->ReadFrame));
            }
        }

        public long DroppedStereoFrames => (long)NativeState->DroppedStereoFrames + NativeState->DiscardedStereoFrames;
        public long UnderrunStereoFrames => NativeState->UnderrunStereoFrames;
        public long PushedStereoFrames => NativeState->PushedStereoFrames;
        public long ConsumedStereoFrames => NativeState->ConsumedStereoFrames;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            NativeMemory.Free(NativeState);
            if (leftHandle.IsAllocated) leftHandle.Free();
            if (rightHandle.IsAllocated) rightHandle.Free();
        }
    }
}
