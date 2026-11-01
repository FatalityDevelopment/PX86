using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    // Completion visibility scheduler only. delayTicks == 0 is handled by the
    // DMAC immediately; positive values age exactly once per SystemAdvance.
    // Fixed reusable storage avoids List<T> growth and RemoveAt shifting in the DMA hot path.
    internal sealed class DmaScheduler
    {
        private struct Event
        {
            public int Channel;
            public int TicksRemaining;
            public ulong RequestSequence;
            public Action<int, ulong> Complete;
        }

        private Event[] events = new Event[16];
        private int count;
        private bool advancePrepared;
        public int PendingCount => count;
        public int SerializedStateSize => 4 + (count * 16);

        public void Clear()
        {
            Array.Clear(events, 0, count);
            count = 0;
            advancePrepared = false;
        }

        public void Schedule(int channel, int delayTicks, ulong requestSequence, Action<int, ulong> complete)
        {
            if (complete == null)
                return;

            if (delayTicks <= 0)
            {
                complete(channel, requestSequence);
                return;
            }

            if (count == events.Length)
                Array.Resize(ref events, events.Length << 1);

            events[count++] = new Event
            {
                Channel = channel,
                TicksRemaining = delayTicks,
                RequestSequence = requestSequence,
                Complete = complete
            };
        }

        // Freeze eligibility before either DMAC can schedule cross-domain completions.
        public void BeginAdvance()
        {
            advancePrepared = true;
            for (int i = 0; i < count; i++)
                if (events[i].TicksRemaining > 0)
                    events[i].TicksRemaining--;
        }

        public void PrepareAdvance()
        {
            if (!advancePrepared)
                BeginAdvance();
        }

        public void Advance()
        {
            PrepareAdvance();
            advancePrepared = false;
            int i = 0;
            while (i < count)
            {
                Event e = events[i];
                if (e.TicksRemaining > 0)
                {
                    i++;
                    continue;
                }

                int last = --count;
                events[i] = events[last];
                events[last] = default;
                e.Complete(e.Channel, e.RequestSequence);
            }
        }

        public void DumpState(byte[] data, ref int offset)
        {
            WriteInt32(data, ref offset, count);

            for (int i = 0; i < count; i++)
            {
                Event e = events[i];
                WriteInt32(data, ref offset, e.Channel);
                WriteInt32(data, ref offset, e.TicksRemaining);
                WriteUInt64(data, ref offset, e.RequestSequence);
            }
        }

        public void LoadState(byte[] data, ref int offset, Action<int, ulong> complete)
        {
            Clear();

            int savedCount = ReadInt32(data, ref offset);
            if (events.Length < savedCount)
                Array.Resize(ref events, savedCount);

            for (int i = 0; i < savedCount; i++)
            {
                events[i] = new Event
                {
                    Channel = ReadInt32(data, ref offset),
                    TicksRemaining = ReadInt32(data, ref offset),
                    RequestSequence = ReadUInt64(data, ref offset),
                    Complete = complete
                };
            }

            count = savedCount;
        }

        private static void WriteInt32(byte[] data, ref int offset, int value)
        {
            uint v = unchecked((uint)value);
            data[offset++] = (byte)v;
            data[offset++] = (byte)(v >> 8);
            data[offset++] = (byte)(v >> 16);
            data[offset++] = (byte)(v >> 24);
        }

        private static int ReadInt32(byte[] data, ref int offset)
        {
            int value = data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24);
            offset += 4;
            return value;
        }

        private static void WriteUInt64(byte[] data, ref int offset, ulong value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
            data[offset++] = (byte)(value >> 32);
            data[offset++] = (byte)(value >> 40);
            data[offset++] = (byte)(value >> 48);
            data[offset++] = (byte)(value >> 56);
        }

        private static ulong ReadUInt64(byte[] data, ref int offset)
        {
            ulong value = data[offset]
                | ((ulong)data[offset + 1] << 8)
                | ((ulong)data[offset + 2] << 16)
                | ((ulong)data[offset + 3] << 24)
                | ((ulong)data[offset + 4] << 32)
                | ((ulong)data[offset + 5] << 40)
                | ((ulong)data[offset + 6] << 48)
                | ((ulong)data[offset + 7] << 56);
            offset += 8;
            return value;
        }
    }
}
