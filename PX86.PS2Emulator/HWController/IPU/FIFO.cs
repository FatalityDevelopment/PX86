using PX86;
using System;
using System.Runtime.CompilerServices;

namespace PX86.PS2Emulator.HWController
{
    // Managed behavioural wrapper over the canonical IPUState FIFO storage. No qword
    // backing array exists outside IPUState, so managed and x86 paths share the FIFO.
    internal sealed unsafe class FIFO
    {
        public const int QwordBytes = 16;
        public const int DefaultCapacityQwords = IPUState.FifoQwords;

        private readonly IPUState* s;
        private readonly bool input;

        public FIFO(IPUState* state, bool input)
        {
            s = state;
            this.input = input;
        }

        public int Count => input ? s->InputCount : s->OutputCount;
        public int Capacity => IPUState.FifoQwords;

        public Action OnPush;
        public Action OnLowWater;

        public void Reset()
        {
            if (input)
            {
                s->InputHead = s->InputTail = s->InputCount = 0;
                s->InputBitBuffer = 0;
                s->InputBitCount = 0;
                s->InputBitsConsumed = 0;
                for (int i = 0; i < IPUState.FifoQwords * 2; i++) s->InputFifo[i] = 0;
            }
            else
            {
                s->OutputHead = s->OutputTail = s->OutputCount = 0;
                s->OutputBitBuffer = 0;
                s->OutputBitCount = 0;
                s->OutputBitsConsumed = 0;
                for (int i = 0; i < IPUState.FifoQwords * 2; i++) s->OutputFifo[i] = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Push128(ulong lo, ulong hi)
        {
            if (input)
            {
                if (s->InputCount >= IPUState.FifoQwords) return false;
                int slot = s->InputTail << 1;
                s->InputFifo[slot] = lo;
                s->InputFifo[slot + 1] = hi;
                int tail = s->InputTail + 1;
                s->InputTail = tail == IPUState.FifoQwords ? 0 : tail;
                s->InputCount++;
            }
            else
            {
                if (s->OutputCount >= IPUState.FifoQwords) return false;
                int slot = s->OutputTail << 1;
                s->OutputFifo[slot] = lo;
                s->OutputFifo[slot + 1] = hi;
                int tail = s->OutputTail + 1;
                s->OutputTail = tail == IPUState.FifoQwords ? 0 : tail;
                s->OutputCount++;
            }

            OnPush?.Invoke();
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPop128(out ulong lo, out ulong hi)
        {
            if (input)
            {
                if (s->InputCount == 0)
                {
                    OnLowWater?.Invoke();
                    lo = hi = 0;
                    return false;
                }

                int slot = s->InputHead << 1;
                lo = s->InputFifo[slot];
                hi = s->InputFifo[slot + 1];
                s->InputFifo[slot] = 0;
                s->InputFifo[slot + 1] = 0;
                int head = s->InputHead + 1;
                s->InputHead = head == IPUState.FifoQwords ? 0 : head;
                s->InputCount--;
                if (s->InputCount <= 1) OnLowWater?.Invoke();
                return true;
            }

            if (s->OutputCount == 0)
            {
                lo = hi = 0;
                return false;
            }

            int outSlot = s->OutputHead << 1;
            lo = s->OutputFifo[outSlot];
            hi = s->OutputFifo[outSlot + 1];
            s->OutputFifo[outSlot] = 0;
            s->OutputFifo[outSlot + 1] = 0;
            int outHead = s->OutputHead + 1;
            s->OutputHead = outHead == IPUState.FifoQwords ? 0 : outHead;
            s->OutputCount--;
            return true;
        }
    }
}
