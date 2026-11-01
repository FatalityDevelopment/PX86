using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    // Allocation-free binary min-heap ordered by (DueTick, Sequence).
    // The public scheduling API is unchanged; callers may still provide Actions,
    // but the scheduler itself no longer allocates one Event object per schedule,
    // scans the whole queue, or shifts a List on every completion.
    internal sealed partial class HardwareEventScheduler
    {
        private enum CallbackKind : byte
        {
            Action,
            Object,
            Int32,
            UInt64
        }

        private struct Event
        {
            public ulong DueTick;
            public ulong Sequence;
            public CallbackKind Kind;
            public Action Callback;
            public Action<object> ObjectCallback;
            public Action<int> Int32Callback;
            public Action<ulong> UInt64Callback;
            public object State;
            public int Int32State;
            public ulong UInt64State;
        }

        // Sized once up front; the pending-event count stays far below this in practice.
        private Event[] heap = new Event[256];
        private int count;
        private ulong nextSequence;

        public ulong Tick { get; private set; }
        public int PendingCount => count;

        public void Clear()
        {
            Array.Clear(heap, 0, count);
            count = 0;
            Tick = 0;
            nextSequence = 0;
        }

        public void Schedule(uint delayTicks, Action callback)
        {
            if (callback == null)
                return;

            if (delayTicks == 0)
            {
                callback();
                return;
            }

            if (count == heap.Length)
                Array.Resize(ref heap, heap.Length << 1);

            Event item = new Event
            {
                DueTick = Tick + delayTicks,
                Sequence = ++nextSequence,
                Kind = CallbackKind.Action,
                Callback = callback
            };

            Push(item);
        }


        public void Schedule(uint delayTicks, Action<object> callback, object state)
        {
            if (callback == null)
                return;

            if (delayTicks == 0)
            {
                callback(state);
                return;
            }

            if (count == heap.Length)
                Array.Resize(ref heap, heap.Length << 1);

            Event item = new Event
            {
                DueTick = Tick + delayTicks,
                Sequence = ++nextSequence,
                Kind = CallbackKind.Object,
                ObjectCallback = callback,
                State = state
            };

            Push(item);
        }

        public void Schedule(uint delayTicks, Action<int> callback, int state)
        {
            if (callback == null)
                return;

            if (delayTicks == 0)
            {
                callback(state);
                return;
            }

            if (count == heap.Length)
                Array.Resize(ref heap, heap.Length << 1);

            Event item = new Event
            {
                DueTick = Tick + delayTicks,
                Sequence = ++nextSequence,
                Kind = CallbackKind.Int32,
                Int32Callback = callback,
                Int32State = state
            };

            Push(item);
        }

        public void Schedule(uint delayTicks, Action<ulong> callback, ulong state)
        {
            if (callback == null)
                return;

            if (delayTicks == 0)
            {
                callback(state);
                return;
            }

            if (count == heap.Length)
                Array.Resize(ref heap, heap.Length << 1);

            Event item = new Event
            {
                DueTick = Tick + delayTicks,
                Sequence = ++nextSequence,
                Kind = CallbackKind.UInt64,
                UInt64Callback = callback,
                UInt64State = state
            };

            Push(item);
        }

        private void Push(Event item)
        {
            int index = count++;
            while (index > 0)
            {
                int parent = (index - 1) >> 1;
                Event parentItem = heap[parent];
                if (!ComesBefore(item, parentItem))
                    break;

                heap[index] = parentItem;
                index = parent;
            }

            heap[index] = item;
        }

        public void Advance()
        {
            Tick++;

            while (count != 0 && heap[0].DueTick <= Tick)
            {
                Event item = PopMin();
                switch (item.Kind)
                {
                    case CallbackKind.Action:
                        item.Callback?.Invoke();
                        break;
                    case CallbackKind.Object:
                        item.ObjectCallback?.Invoke(item.State);
                        break;
                    case CallbackKind.Int32:
                        item.Int32Callback?.Invoke(item.Int32State);
                        break;
                    case CallbackKind.UInt64:
                        item.UInt64Callback?.Invoke(item.UInt64State);
                        break;
                }
            }
        }

        private Event PopMin()
        {
            Event result = heap[0];
            int newCount = --count;

            if (newCount == 0)
            {
                heap[0] = default;
                return result;
            }

            Event tail = heap[newCount];
            heap[newCount] = default;

            int index = 0;
            int half = newCount >> 1;
            while (index < half)
            {
                int left = (index << 1) + 1;
                int right = left + 1;
                int child = left;

                if (right < newCount && ComesBefore(heap[right], heap[left]))
                    child = right;

                Event childItem = heap[child];
                if (!ComesBefore(childItem, tail))
                    break;

                heap[index] = childItem;
                index = child;
            }

            heap[index] = tail;
            return result;
        }

        private static bool ComesBefore(in Event a, in Event b)
        {
            return a.DueTick < b.DueTick ||
                   (a.DueTick == b.DueTick && a.Sequence < b.Sequence);
        }
    }
}
