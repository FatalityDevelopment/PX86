using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal sealed unsafe class Sio2ByteFifo
    {
        private const int InitialCapacity = 256;
        private const uint IopRamBytes = 0x00200000u;

        private byte[] buffer = new byte[InitialCapacity];
        private int head;
        private int count;

        internal int Count => count;

        internal void Clear()
        {
            head = 0;
            count = 0;
        }

        internal void Enqueue(byte value)
        {
            EnsureCapacity(count + 1);
            int tail = head + count;
            if (tail >= buffer.Length)
                tail -= buffer.Length;
            buffer[tail] = value;
            count++;
        }

        internal byte DequeueOr(byte fallback)
        {
            if (count == 0)
                return fallback;

            byte value = buffer[head];
            head++;
            if (head == buffer.Length)
                head = 0;
            count--;
            if (count == 0)
                head = 0;
            return value;
        }

        internal void RemoveLast()
        {
            if (count == 0)
                return;
            count--;
            if (count == 0)
                head = 0;
        }

        internal uint CopyToIop(uint destinationByteOffset, uint requestedBytes)
        {
            uint copied = Math.Min(requestedBytes, (uint)count);
            uint remaining = copied;
            uint destination = destinationByteOffset & (IopRamBytes - 1u);
            int source = head;

            while (remaining != 0)
            {
                uint sourceRun = (uint)(buffer.Length - source);
                uint destinationRun = IopRamBytes - destination;
                uint chunk = Math.Min(remaining, Math.Min(sourceRun, destinationRun));

                NativeHelpers.CopyUnmanaged(
                    buffer,
                    (uint)source,
                    RAM.IOP,
                    destination,
                    chunk);

                remaining -= chunk;
                source += (int)chunk;
                if (source == buffer.Length)
                    source = 0;
                destination += chunk;
                if (destination == IopRamBytes)
                    destination = 0;
            }

            head = source;
            count -= (int)copied;
            if (count == 0)
                head = 0;
            return copied;
        }

        private void EnsureCapacity(int required)
        {
            if (required <= buffer.Length)
                return;

            int newCapacity = buffer.Length << 1;
            while (newCapacity < required)
                newCapacity <<= 1;

            byte[] expanded = new byte[newCapacity];
            int first = Math.Min(count, buffer.Length - head);
            if (first != 0)
                Buffer.BlockCopy(buffer, head, expanded, 0, first);
            int second = count - first;
            if (second != 0)
                Buffer.BlockCopy(buffer, 0, expanded, first, second);

            buffer = expanded;
            head = 0;
        }

        internal byte[] DumpState()
        {
            byte[] data = new byte[4 + count];
            int offset = 0;

            data[offset++] = (byte)count;
            data[offset++] = (byte)(count >> 8);
            data[offset++] = (byte)(count >> 16);
            data[offset++] = (byte)(count >> 24);

            for (int i = 0; i < count; i++)
                data[offset++] = buffer[(head + i) % buffer.Length];

            return data;
        }

        internal void LoadState(byte[] stateData)
        {
            Clear();

            int n = stateData[0] | (stateData[1] << 8) | (stateData[2] << 16) | (stateData[3] << 24);
            int offset = 4;
            for (int i = 0; i < n; i++)
                Enqueue(stateData[offset++]);
        }
    }
}
