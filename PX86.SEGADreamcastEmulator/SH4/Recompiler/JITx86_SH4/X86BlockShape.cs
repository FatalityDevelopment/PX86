#nullable disable
using PX86;
using ISA = PX86.SH4;
using System;
using System.Collections.Generic;

using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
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
                    throw new InvalidOperationException("SH4 JIT fixed scanner shape exhausted.");
                Length = count;
            }
            public void Clear() => Length = 0;
            public int BinarySearch(int value) => Array.BinarySearch(_data, 0, Length, value);
            public void Sort() => Array.Sort(_data, 0, Length);
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void SortWith(IndexBuffer paired)
            {
                if (paired.Length != Length) throw new InvalidOperationException("SH4 JIT scan shape map mismatch.");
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
        }

        internal sealed class X86BlockShape
        {
            public int MaxIndex;
            public IndexBuffer OrderedIndices = new IndexBuffer();
            public IndexBuffer OwnedIndices = new IndexBuffer();
            // Literal-pool halfwords compiled in as constants: the block owns them, so
            // rewriting one recompiles the block.
            public IndexBuffer LiteralIndices = new IndexBuffer();
            // Per retained instruction: the mode bits it runs in (bits 0-3) and the body it
            // belongs to (bits 8+; 0 = the main body, n = the n-th inlined routine).
            public IndexMap Nodes = new IndexMap(4);
            // Calls whose register target was read from the literal pool: the target address.
            public IndexMap PredictedTargets = new IndexMap(4);
            // Up-branches closing a loop that only polls memory, with its cycles per pass.
            public IndexMap PollingBranches = new IndexMap(4);
            // Entry of each inlined routine.
            public IndexBuffer InlineBodyHeads = new IndexBuffer();
            // Something in the block depends on RuntimeState.Mode: its entry checks it.
            public bool NeedsModeGuard;
            // The bits of RuntimeState.Mode the block is specific to.
            public uint ModeMask;
            // The head is an up-branch and the block holds the loop it closes.
            public bool IsVerticalBranchBlock;
            public IndexBuffer InlineBranches = new IndexBuffer();
            public IndexBuffer ElidedAlwaysTakenBranches = new IndexBuffer();
            public IndexBuffer RegisterJumpDelayExits = new IndexBuffer();
            public IndexBuffer InlineReturnJumps = new IndexBuffer();
            public IndexBuffer InlineReturnDelays = new IndexBuffer();
            public IndexBuffer ForcedNextKeys = new IndexBuffer();
            public IndexBuffer ForcedNextValues = new IndexBuffer();

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Reset()
            {
                OrderedIndices.Clear(); OwnedIndices.Clear(); InlineBranches.Clear(); LiteralIndices.Clear();
                ElidedAlwaysTakenBranches.Clear(); RegisterJumpDelayExits.Clear();
                InlineReturnJumps.Clear(); InlineReturnDelays.Clear(); InlineBodyHeads.Clear();
                ForcedNextKeys.Clear(); ForcedNextValues.Clear();
                Nodes.Reset(4, 0, 0); PredictedTargets.Reset(4, 0, 0); PollingBranches.Reset(4, 0, 0);
                NeedsModeGuard = IsVerticalBranchBlock = false;
                MaxIndex = -1;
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
        }

        internal sealed class IndexSet
        {
            private const int MaxEntries = 8192;
            private readonly int[] _items = new int[MaxEntries];
            private readonly System.Collections.Generic.HashSet<int> _present =
                new System.Collections.Generic.HashSet<int>(MaxEntries);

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
                    throw new InvalidOperationException("SH4 JIT fixed scanner index-set exhausted.");
                _present.Add(value);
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
                throw new InvalidOperationException("SH4 JIT scanner index-set state lost synchronization.");
            }

            public bool Contains(int value) => _present.Contains(value);

            // Forget everything added after the first count entries.
            public void TruncateTo(int count)
            {
                while (Count > count)
                    _present.Remove(_items[--Count]);
            }
        }

        internal sealed class IndexMap
        {
            private const int MaxEntries = 8192;
            private readonly int[] _keys = new int[MaxEntries];
            private readonly int[] _values = new int[MaxEntries];
            private readonly System.Collections.Generic.Dictionary<int, int> _positions =
                new System.Collections.Generic.Dictionary<int, int>(MaxEntries);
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
                    throw new InvalidOperationException("SH4 JIT fixed scanner index-map exhausted.");
                _positions.Add(key, Count);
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

            public bool Contains(int key) => _positions.ContainsKey(key);

            // Forget every key first set after the first count keys.
            public void TruncateTo(int count)
            {
                while (Count > count)
                    _positions.Remove(_keys[--Count]);
            }

            public int GetKeyAt(int index) => (uint)index < (uint)Count ? _keys[index] : 0;
            public int GetValueAt(int index) => (uint)index < (uint)Count ? _values[index] : 0;
        }
    }
}
