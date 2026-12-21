using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    // The hardware event queue. The heap, its tick and sequence counters and the dispatch
    // are native (EventQueueNative); native devices schedule their handlers there directly.
    // This class schedules the callbacks of devices still in managed code: each is held
    // in a slot of the callback table below, and its heap entry carries the slot. The
    // native advance pops due events in (DueTick, Sequence) order, calls native handlers
    // itself and returns a managed event's slot, whose callback runs here before the
    // advance continues.
    internal sealed unsafe partial class HardwareEventScheduler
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

        // Managed callbacks by slot; free slots on a stack. Sized once up front.
        private Event[] slots = new Event[256];
        private int[] freeSlots = new int[256];
        private int freeCount;
        private int slotCount;

        private static EventQueueNative.Header* Q => EventQueueNative.Ptr;

        // Native event kinds that stand for a managed callback of the same meaning in save
        // states: a pending native event is saved as that callback's record (its state the
        // event's), and a loaded record of that callback goes back on the heap as the native
        // kind. Saves stay one format whichever side scheduled the event.
        private static readonly Action<ulong>[] nativeAliases = new Action<ulong>[EventQueueNative.MaxKinds];

        internal static void RegisterNativeAlias(int kind, Action<ulong> callback) => nativeAliases[kind] = callback;
        // A native kind saved under a parameterless callback's name (its state is unused).
        private static readonly Action[] nativeActionAliases = new Action[EventQueueNative.MaxKinds];
        internal static void RegisterNativeActionAlias(int kind, Action callback) => nativeActionAliases[kind] = callback;

        private static int NativeKindOf(in Event item)
        {
            if (item.Kind == CallbackKind.Action && item.Callback != null)
            {
                for (int k = 1; k < nativeActionAliases.Length; k++)
                {
                    Action a = nativeActionAliases[k];
                    if (a != null && a.Method == item.Callback.Method && ReferenceEquals(a.Target, item.Callback.Target))
                        return k;
                }
                return 0;
            }
            if (item.Kind != CallbackKind.UInt64 || item.UInt64Callback == null)
                return 0;
            for (int k = 1; k < nativeAliases.Length; k++)
            {
                Action<ulong> a = nativeAliases[k];
                if (a != null && a.Method == item.UInt64Callback.Method && ReferenceEquals(a.Target, item.UInt64Callback.Target))
                    return k;
            }
            return 0;
        }

        public ulong Tick
        {
            get => Q->Tick;
            private set => Q->Tick = value;
        }

        private ulong nextSequence
        {
            get => Q->NextSequence;
            set => Q->NextSequence = value;
        }

        public int PendingCount => Q->Count;

        public HardwareEventScheduler()
        {
            EventQueueNative.EnsureBuilt();
        }

        public void Clear()
        {
            Array.Clear(slots, 0, slotCount);
            slotCount = 0;
            freeCount = 0;
            Q->Count = 0;
            Tick = 0;
            nextSequence = 0;
        }

        private int AllocSlot(in Event item)
        {
            int slot;
            if (freeCount != 0)
                slot = freeSlots[--freeCount];
            else
            {
                if (slotCount == slots.Length)
                {
                    Array.Resize(ref slots, slots.Length << 1);
                    Array.Resize(ref freeSlots, freeSlots.Length << 1);
                }
                slot = slotCount++;
            }
            slots[slot] = item;
            return slot;
        }

        private Event TakeSlot(int slot)
        {
            Event item = slots[slot];
            slots[slot] = default;
            freeSlots[freeCount++] = slot;
            return item;
        }

        private void PushManaged(uint delayTicks, in Event item)
        {
            int slot = AllocSlot(in item);
            EventQueueNative.Push(delayTicks, 0, (ulong)slot);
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
            PushManaged(delayTicks, new Event { Kind = CallbackKind.Action, Callback = callback });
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
            PushManaged(delayTicks, new Event { Kind = CallbackKind.Object, ObjectCallback = callback, State = state });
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
            PushManaged(delayTicks, new Event { Kind = CallbackKind.Int32, Int32Callback = callback, Int32State = state });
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
            PushManaged(delayTicks, new Event { Kind = CallbackKind.UInt64, UInt64Callback = callback, UInt64State = state });
        }

        public void Advance()
        {
            // Nothing due this tick: the tick moves, no dispatch.
            EventQueueNative.Header* q = Q;
            if (q->Count == 0 || EventQueueNative.Heap->DueTick > q->Tick + 1)
            {
                q->Tick++;
                return;
            }
            long next = EventQueueNative.AdvanceTick();
            while (next != 0)
            {
                Event item = TakeSlot((int)(next - 1));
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
                next = EventQueueNative.Continue();
            }
        }

        // The pending events in heap order, managed ones with their callbacks (save states).
        private Event GetPending(int index)
        {
            EventQueueNative.Entry* e = EventQueueNative.Heap + index;
            if (e->Kind != 0)
            {
                Action<ulong> alias = nativeAliases[e->Kind];
                if (alias == null)
                {
                    Action actionAlias = nativeActionAliases[e->Kind];
                    if (actionAlias == null)
                        throw new InvalidOperationException("A native hardware event has no save-state name.");
                    return new Event { Kind = CallbackKind.Action, Callback = actionAlias, DueTick = e->DueTick, Sequence = e->Sequence };
                }
                return new Event { Kind = CallbackKind.UInt64, UInt64Callback = alias, UInt64State = e->State, DueTick = e->DueTick, Sequence = e->Sequence };
            }
            Event item = slots[(int)e->State];
            item.DueTick = e->DueTick;
            item.Sequence = e->Sequence;
            return item;
        }

        // A loaded event inserted with its own due tick and sequence (the heap's sift-up).
        private void Insert(in Event item)
        {
            int nativeKind = NativeKindOf(in item);
            int slot = nativeKind != 0 ? 0 : AllocSlot(in item);
            EventQueueNative.Entry* heap = EventQueueNative.Heap;
            int index = Q->Count++;
            while (index > 0)
            {
                int parent = (index - 1) >> 1;
                EventQueueNative.Entry* p = heap + parent;
                if (!(item.DueTick < p->DueTick || (item.DueTick == p->DueTick && item.Sequence < p->Sequence)))
                    break;
                heap[index] = *p;
                index = parent;
            }
            heap[index] = nativeKind != 0
                ? new EventQueueNative.Entry { DueTick = item.DueTick, Sequence = item.Sequence, Kind = nativeKind, State = item.UInt64State }
                : new EventQueueNative.Entry { DueTick = item.DueTick, Sequence = item.Sequence, Kind = 0, State = (ulong)slot };
        }
    }
}
