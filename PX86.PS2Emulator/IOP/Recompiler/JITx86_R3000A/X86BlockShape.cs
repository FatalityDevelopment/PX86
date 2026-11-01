using System;
using System.Collections.Generic;
using PX86;
using static global::PX86.PS2Emulator.IOP.IOP;

namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        internal sealed class X86BlockShape
        {
            public int MaxIndex;
            public int[] OrderedIndices = Array.Empty<int>();
            public int[] ScannedIndices = Array.Empty<int>();
            public int[] TraceEvents = Array.Empty<int>();
            public int[] OwnedIndices = Array.Empty<int>();

            public IndexSet InlineBranches;
            public IndexSet ElidedAlwaysTakenBranches;
            public IndexSet RegisterJumpDelayExits;
            public IndexSet InlineReturnJumps;
            public IndexSet InlineReturnDelays;
            public IndexMap ForcedNextByIndex;
            public IndexMap TerminalControlTargetByDelay;

            public bool IsVerticalBranchBlock;
            public int VerticalBranchIndex;
            public int VerticalTargetIndex;
            public int StopIndex = -1;
            public string StopReason;

            public bool IsInlineBranch(int index) => InlineBranches != null && InlineBranches.Contains(index);
            public bool IsElidedAlwaysTakenBranch(int index) => ElidedAlwaysTakenBranches != null && ElidedAlwaysTakenBranches.Contains(index);
            public bool IsRegisterJumpDelayExit(int index) => RegisterJumpDelayExits != null && RegisterJumpDelayExits.Contains(index);
            public bool IsInlineReturnJump(int index) => InlineReturnJumps != null && InlineReturnJumps.Contains(index);
            public bool IsInlineReturnDelay(int index) => InlineReturnDelays != null && InlineReturnDelays.Contains(index);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetForcedNext(int index, out int forcedNext)
            {
                if (ForcedNextByIndex != null && ForcedNextByIndex.TryGetValue(index, out forcedNext))
                    return true;

                forcedNext = 0;
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetTerminalControlTargetAfterDelay(int index, out int target)
            {
                if (TerminalControlTargetByDelay != null && TerminalControlTargetByDelay.TryGetValue(index, out target))
                    return true;

                target = 0;
                return false;
            }
        }

        internal sealed class IndexSet
        {
            private int[] _items;
            private readonly bool[] _marked;
            private readonly int _markBase;
            private bool _hasUnmarkedItems;

            public int Count { get; private set; }
            public int this[int index] => _items[index];

            public IndexSet(int capacity) : this(capacity, 0, -1) { }

            public IndexSet(int capacity, int minValue, int maxValue)
            {
                _items = new int[capacity > 0 ? capacity : 4];

                if (maxValue >= minValue)
                {
                    long markLength = (long)maxValue - minValue + 1L;
                    if (markLength > 0L && markLength <= 65536L)
                    {
                        _marked = new bool[(int)markLength];
                        _markBase = minValue;
                    }
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private bool TryGetMarkIndex(int value, out int markIndex)
            {
                if (_marked != null)
                {
                    int local = value - _markBase;
                    if ((uint)local < (uint)_marked.Length)
                    {
                        markIndex = local;
                        return true;
                    }
                }

                markIndex = -1;
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Add(int value)
            {
                if (TryGetMarkIndex(value, out int markIndex))
                {
                    if (_marked[markIndex])
                        return false;

                    _marked[markIndex] = true;
                }
                else
                {
                    _hasUnmarkedItems = true;
                    for (int i = 0; i < Count; i++)
                    {
                        if (_items[i] == value)
                            return false;
                    }
                }

                if (Count == _items.Length)
                    Array.Resize(ref _items, Math.Max(4, _items.Length << 1));

                _items[Count++] = value;
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Remove(int value)
            {
                bool hasMark = TryGetMarkIndex(value, out int markIndex);
                if (hasMark && !_marked[markIndex])
                    return false;

                for (int i = 0; i < Count; i++)
                {
                    if (_items[i] != value)
                        continue;

                    Count--;
                    if (i != Count)
                        _items[i] = _items[Count];

                    if (hasMark)
                        _marked[markIndex] = false;
                    return true;
                }

                // Never clear the mark unless the backing item was actually removed.
                // Count and the marked population must remain identical.
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool Contains(int value)
            {
                if (TryGetMarkIndex(value, out int markIndex))
                    return _marked[markIndex];

                for (int i = 0; i < Count; i++)
                {
                    if (_items[i] == value)
                        return true;
                }

                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public int[] ToArray()
            {
                int[] result = new int[Count];
                Array.Copy(_items, 0, result, 0, Count);
                return result;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public int[] ToSortedArray()
            {
                // _items is the authoritative set storage. _marked is only a
                // membership accelerator and must never be used to reconstruct
                // the set: removals and mixed marked/unmarked ranges can leave
                // its population temporarily different from Count.
                int count = Count;
                int[] result = new int[count];
                Array.Copy(_items, 0, result, 0, count);
                Array.Sort(result);
                return result;
            }
        }

        internal sealed class IndexMap
        {
            private int[] _keys;
            private int[] _values;
            private readonly bool[] _marked;
            private readonly int[] _markedValues;
            private readonly int _markBase;

            public int Count { get; private set; }

            public IndexMap(int capacity) : this(capacity, 0, -1) { }

            public IndexMap(int capacity, int minValue, int maxValue)
            {
                _keys = new int[capacity > 0 ? capacity : 4];
                _values = new int[_keys.Length];

                if (maxValue >= minValue)
                {
                    long markLength = (long)maxValue - minValue + 1L;
                    if (markLength > 0L && markLength <= 65536L)
                    {
                        _marked = new bool[(int)markLength];
                        _markedValues = new int[(int)markLength];
                        _markBase = minValue;
                    }
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private bool TryGetMarkIndex(int key, out int markIndex)
            {
                if (_marked != null)
                {
                    int local = key - _markBase;
                    if ((uint)local < (uint)_marked.Length)
                    {
                        markIndex = local;
                        return true;
                    }
                }

                markIndex = -1;
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Set(int key, int value)
            {
                if (TryGetMarkIndex(key, out int markIndex))
                {
                    if (!_marked[markIndex])
                    {
                        _marked[markIndex] = true;
                        Append(key, value);
                    }

                    _markedValues[markIndex] = value;
                    return;
                }

                for (int i = 0; i < Count; i++)
                {
                    if (_keys[i] == key)
                    {
                        _values[i] = value;
                        return;
                    }
                }

                Append(key, value);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private void Append(int key, int value)
            {
                if (Count == _keys.Length)
                {
                    int newSize = Math.Max(4, _keys.Length << 1);
                    Array.Resize(ref _keys, newSize);
                    Array.Resize(ref _values, newSize);
                }

                _keys[Count] = key;
                _values[Count] = value;
                Count++;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetValue(int key, out int value)
            {
                if (TryGetMarkIndex(key, out int markIndex))
                {
                    if (_marked[markIndex])
                    {
                        value = _markedValues[markIndex];
                        return true;
                    }

                    value = 0;
                    return false;
                }

                for (int i = 0; i < Count; i++)
                {
                    if (_keys[i] == key)
                    {
                        value = _values[i];
                        return true;
                    }
                }

                value = 0;
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public int GetKeyAt(int index)
            {
                return (uint)index < (uint)Count ? _keys[index] : 0;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public int GetValueAt(int index)
            {
                return (uint)index < (uint)Count ? _values[index] : 0;
            }
        }
    }
}
