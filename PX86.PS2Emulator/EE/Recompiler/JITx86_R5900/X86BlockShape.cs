using PX86;
using System;
using System.Collections.Generic;

using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        internal enum X86StopReason : byte
        {
            None,
            DecodeFailed,
            CannotJit,
            DelaySlotCannotJit,
            NotRetained,
            BranchTargetsDelaySlot,
            PathJoin,
            TerminalBranch,
            TerminalJal,
            TerminalJump,
            TerminalRegisterJump,
            TerminalSystem,
            CacheEnd,
            ScanLimit,
            ControlFlow,
            NotEmitted
        }

        // A fixed, thread-owned scanner result. Length is the occupied length, not
        // the 8192-int backing capacity. Scanner and builder never rent/copy arrays.
        internal sealed class IndexBuffer
        {
            private readonly int[] _data = new int[8192];
            public int Length { get; private set; }
            public int this[int i]
            {
                get => _data[i];
                set => _data[i] = value;
            }
            public ReadOnlySpan<int> AsSpan() => _data.AsSpan(0, Length);
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void SetLength(int count)
            {
                if ((uint)count > (uint)_data.Length)
                    throw new InvalidOperationException("EE JIT fixed scanner shape exhausted.");
                Length = count;
            }
            public void Clear() => Length = 0;
            public int BinarySearch(int value) => Array.BinarySearch(_data, 0, Length, value);
            public void Sort() => Array.Sort(_data, 0, Length);
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void SortWith(IndexBuffer paired)
            {
                if (paired.Length != Length) throw new InvalidOperationException("EE JIT scan shape map mismatch.");
                Array.Sort(_data, paired._data, 0, Length);
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void CopyFrom(System.Collections.Generic.List<int> values)
            {
                SetLength(values?.Count ?? 0);
                for (int i = 0; i < Length; i++) _data[i] = values[i];
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void CopyFrom(int[] values)
            {
                SetLength(values?.Length ?? 0);
                if (Length != 0) Array.Copy(values, _data, Length);
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void CopyFrom(IndexBuffer source)
            {
                SetLength(source.Length);
                if (Length != 0) Array.Copy(source._data, _data, Length);
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void CopyFrom(IndexSet source, bool sorted = false)
            {
                SetLength(source.Count);
                for (int i = 0; i < Length; i++) _data[i] = source[i];
                if (sorted) Sort();
            }
            // Trace/debug-only compatibility; normal compilation never uses this conversion.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static implicit operator IndexBuffer(int[] source)
            {
                IndexBuffer result = new IndexBuffer();
                result.CopyFrom(source);
                return result;
            }
        }

        internal sealed class X86BlockShape
        {
            public int MaxIndex;
            public IndexBuffer OrderedIndices = new IndexBuffer();
            public IndexBuffer ScannedIndices = new IndexBuffer();
            public IndexBuffer TraceEvents = new IndexBuffer();
            public IndexBuffer InlineDepthEvents = new IndexBuffer();
            public IndexBuffer OwnedIndices = new IndexBuffer();
            // The routine words a through-call polling loop marked by this block rests on
            // (X86BlockScanner.TryMarkPollingLoop): the block owns them, so rewriting the
            // routine recompiles the block and the loop is proven again.
            public IndexBuffer PollCalleeIndices = new IndexBuffer();
            public IndexBuffer InlineBranches = new IndexBuffer();
            public IndexBuffer ElidedAlwaysTakenBranches = new IndexBuffer();
            public IndexBuffer RegisterJumpDelayExits = new IndexBuffer();
            public IndexBuffer InlineReturnJumps = new IndexBuffer();
            public IndexBuffer InlineReturnDelays = new IndexBuffer();
            public IndexBuffer ForcedNextKeys = new IndexBuffer();
            public IndexBuffer ForcedNextValues = new IndexBuffer();
            public IndexBuffer TerminalControlTargetKeys = new IndexBuffer();
            public IndexBuffer TerminalControlTargetValues = new IndexBuffer();

            public bool IsVerticalBranchBlock;
            public int VerticalBranchIndex;
            public int VerticalTargetIndex;
            public int StopIndex = -1;
            public X86StopReason StopReason;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Reset()
            {
                OrderedIndices.Clear(); ScannedIndices.Clear(); TraceEvents.Clear();
                InlineDepthEvents.Clear(); OwnedIndices.Clear(); InlineBranches.Clear(); PollCalleeIndices.Clear();
                ElidedAlwaysTakenBranches.Clear(); RegisterJumpDelayExits.Clear();
                InlineReturnJumps.Clear(); InlineReturnDelays.Clear();
                ForcedNextKeys.Clear(); ForcedNextValues.Clear();
                TerminalControlTargetKeys.Clear(); TerminalControlTargetValues.Clear();
                IsVerticalBranchBlock = false;
                VerticalBranchIndex = 0;
                VerticalTargetIndex = -1;
                MaxIndex = -1;
                StopIndex = -1;
                StopReason = X86StopReason.None;
            }

            public bool IsInlineBranch(int index) => InlineBranches.BinarySearch(index) >= 0;
            public bool IsElidedAlwaysTakenBranch(int index) => ElidedAlwaysTakenBranches.BinarySearch(index) >= 0;
            public bool IsRegisterJumpDelayExit(int index) => RegisterJumpDelayExits.BinarySearch(index) >= 0;
            public bool IsInlineReturnJump(int index) => InlineReturnJumps.BinarySearch(index) >= 0;
            public bool IsInlineReturnDelay(int index) => InlineReturnDelays.BinarySearch(index) >= 0;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetForcedNext(int index, out int forcedNext)
            {
                int position = ForcedNextKeys.BinarySearch(index);
                if (position >= 0) { forcedNext = ForcedNextValues[position]; return true; }
                forcedNext = 0;
                return false;
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetTerminalControlTargetAfterDelay(int index, out int target)
            {
                int position = TerminalControlTargetKeys.BinarySearch(index);
                if (position >= 0) { target = TerminalControlTargetValues[position]; return true; }
                target = 0;
                return false;
            }
        }

        // Emptied by counting on, not by clearing: a block uses a few entries of a table this large.
        internal sealed class IndexTable
        {
            internal const int MaxEntries = 8192;
            private const int Mask = 2 * MaxEntries - 1;

            private struct Slot
            {
                public int Key, Value;
                public uint Use;
            }

            private readonly Slot[] _slots = new Slot[Mask + 1];
            private uint _use = 1;

            public int Count { get; private set; }

            public void Clear()
            {
                Count = 0;
                if (++_use == 0)
                {
                    Array.Clear(_slots);
                    _use = 1;
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private int Find(int key, out bool found)
            {
                Slot[] slots = _slots;
                int at = key & Mask;
                for (; slots[at].Use == _use; at = (at + 1) & Mask)
                    if (slots[at].Key == key) { found = true; return at; }
                found = false;
                return at;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Contains(int key)
            {
                Find(key, out bool found);
                return found;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetValue(int key, out int value)
            {
                int at = Find(key, out bool found);
                value = found ? _slots[at].Value : 0;
                return found;
            }

            // Whether the key is new. The caller keeps within MaxEntries.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Set(int key, int value)
            {
                int at = Find(key, out bool found);
                _slots[at] = new Slot { Key = key, Value = value, Use = _use };
                if (!found) Count++;
                return !found;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Remove(int key)
            {
                int hole = Find(key, out bool found);
                if (!found) return false;
                // Entries that were pushed past the hole move back into it.
                for (int at = (hole + 1) & Mask; _slots[at].Use == _use; at = (at + 1) & Mask)
                {
                    int home = _slots[at].Key & Mask;
                    if (((at - home) & Mask) < ((at - hole) & Mask)) continue;
                    _slots[hole] = _slots[at];
                    hole = at;
                }
                _slots[hole].Use = 0;
                Count--;
                return true;
            }
        }

        internal sealed class IndexSet
        {
            private const int MaxEntries = 8192;
            private readonly int[] _items = new int[MaxEntries];
            private readonly IndexTable _present = new IndexTable();

            public int Count { get; private set; }
            public int this[int index] => _items[index];

            public IndexSet(int capacity) { }
            public IndexSet(int capacity, int minValue, int maxValue) { }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal void Reset(int capacity, int minValue, int maxValue)
            {
                _present.Clear();
                Count = 0;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Add(int value)
            {
                if (_present.Contains(value)) return false;
                if (Count == _items.Length)
                    throw new InvalidOperationException("EE JIT fixed scanner index-set exhausted.");
                _present.Set(value, 0);
                _items[Count++] = value;
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Remove(int value)
            {
                if (!_present.Remove(value)) return false;
                for (int i = 0; i < Count; i++)
                {
                    if (_items[i] != value) continue;
                    Count--;
                    if (i < Count) _items[i] = _items[Count];
                    return true;
                }
                throw new InvalidOperationException("EE JIT scanner index-set state lost synchronization.");
            }

            public bool Contains(int value) => _present.Contains(value);
        }

        internal sealed class IndexMap
        {
            private const int MaxEntries = 8192;
            private readonly int[] _keys = new int[MaxEntries];
            private readonly int[] _values = new int[MaxEntries];
            private readonly IndexTable _positions = new IndexTable();
            public int Count { get; private set; }

            public IndexMap(int capacity) { }
            public IndexMap(int capacity, int minValue, int maxValue) { }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal void Reset(int capacity, int minValue, int maxValue)
            {
                _positions.Clear();
                Count = 0;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Set(int key, int value)
            {
                if (_positions.TryGetValue(key, out int pos))
                {
                    _values[pos] = value;
                    return;
                }
                if (Count == _keys.Length)
                    throw new InvalidOperationException("EE JIT fixed scanner index-map exhausted.");
                _positions.Set(key, Count);
                _keys[Count] = key;
                _values[Count] = value;
                Count++;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetValue(int key, out int value)
            {
                if (_positions.TryGetValue(key, out int pos))
                {
                    value = _values[pos];
                    return true;
                }
                value = 0;
                return false;
            }

            public int GetKeyAt(int index) => (uint)index < (uint)Count ? _keys[index] : 0;
            public int GetValueAt(int index) => (uint)index < (uint)Count ? _values[index] : 0;
        }
    }
}
