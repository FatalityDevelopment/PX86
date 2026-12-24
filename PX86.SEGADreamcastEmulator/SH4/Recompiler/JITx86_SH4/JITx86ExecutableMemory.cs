#nullable disable
using PX86;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.SH4;
using System;
using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        public static unsafe class JITx86ExecutableMemory
        {
            private const uint MEM_COMMIT = 0x1000;
            private const uint MEM_RESERVE = 0x2000;
            private const uint PAGE_NOACCESS = 0x01;
            private const uint PAGE_EXECUTE_READWRITE = 0x40;
            private const int PROT_NONE = 0;
            private const int PROT_READ = 1;
            private const int PROT_WRITE = 2;
            private const int PROT_EXEC = 4;
            private const int MAP_PRIVATE = 2;
            private const int MAP_ANON = 0x20;

            // Large enough to amortize OS executable-memory allocation across thousands of
            // ordinary blocks without committing an excessive amount at JIT initialization.
            private const int DefaultSlabSize = 4 * 1024 * 1024;
            private const int ExecutableArenaSize = 1024 * 1024 * 1024;
            private const int AllocationGranularity = 64 * 1024;
            private const int CodeAlignment = 16;
            private const int MetadataAlignment = 4;
            private const int RuntimeFunctionSize = 12;
            private const int MaxFunctionsPerSlab = 16384;
            // All the slabs there are, committed before emulation starts: compiling never takes
            // memory from the system. Dead blocks go back to the free lists before a new slab is
            // begun, and when the last one is begun every block is dropped at the next safe
            // point and the slabs are filled again.
            private const int InitialSlabs = 32;

            private sealed class ExecutableSlab
            {
                internal readonly IntPtr Base;
                internal readonly int Size;
                internal int Used;
                internal readonly IntPtr FunctionTable;
                internal readonly int MaximumFunctionCount;
                internal int FunctionCount;
                internal IntPtr GrowableFunctionTable;

                // Which pooled CPU group owns the slab (PoolGroupSH4), or -1 for
                // the permanent images (chains, routines) that live for the whole process.
                internal int Group = -1;

                internal ExecutableSlab(IntPtr @base, int size, bool windows)
                {
                    Base = @base;
                    Size = size;
                    MaximumFunctionCount = windows ? MaxFunctionsPerSlab : 0;
                    FunctionTable = windows ? @base : IntPtr.Zero;
                    Rearm(windows);
                }

                // Empty again: no functions, nothing placed (the function table reserve stays).
                internal void Rearm(bool windows)
                {
                    FunctionCount = 0;
                    GrowableFunctionTable = IntPtr.Zero;
                    Used = windows ? AlignUp(MaxFunctionsPerSlab * RuntimeFunctionSize, CodeAlignment) : 0;
                }
            }

            private static readonly object AllocationLock = new object();
            private static ExecutableSlab[] slabs = new ExecutableSlab[4];
            private static int slabCount;
            // The slab being filled, per owner: [0] permanent, [1 + group] each group.
            private static readonly ExecutableSlab[] currentSlabs = new ExecutableSlab[4];
            // Reset groups return their committed slabs here for reuse by the next group
            // that fits. Rearm resets placement and unwind-registration state.
            private static readonly System.Collections.Generic.List<ExecutableSlab> releasedSlabs =
                new System.Collections.Generic.List<ExecutableSlab>();
            // Place and region records a released group gave back, reused before new ones.
            private static int[] freePooledSlots = new int[256];
            private static int freePooledSlotCount;
            private static int[] freeRegions = new int[256];
            private static int freeRegionCount;
            private static IntPtr executableArenaBase;
            private static int executableArenaUsed;

            // Which call site emitted each block, so a native hang can be named from its RIP
            // (NativeHangLocator). Written only when code is allocated, never on a run path;
            // the file name is the compile-time caller constant, so nothing is formatted here.
            private const int MaximumNativeRegions = 131072;
            private const int MaximumSH4AttributionInstructions = 4 * 1024 * 1024;
            internal const int AttributionBytes = MaximumSH4AttributionInstructions * 8;
            private static readonly int* sh4AttributionIndices = (int*)(UnifiedMemory.Base + MemoryLayout.SH4_ATTRIBUTION);
            private static readonly int* sh4AttributionOffsets = sh4AttributionIndices + MaximumSH4AttributionInstructions;
            private static int sh4AttributionUsed;
            private static long[] regionStart = new long[MaximumNativeRegions];
            private static long[] regionEnd = new long[MaximumNativeRegions];
            private static string[] regionFile = new string[MaximumNativeRegions];
            private static int[] regionLine = new int[MaximumNativeRegions];
            private static string[] regionName = new string[MaximumNativeRegions];
            private static int[][] regionPairOffsets = new int[MaximumNativeRegions][];
            // Diagnostic: when set, regionPairOffsets holds named entry points inside the
            // block (a chain image's dispatch, routines, exits) rather than pair offsets.
            private static string[][] regionLabelNames = new string[MaximumNativeRegions][];
            // SH4 blocks (Ctrl+F10 attribution): guest base address, head index and the
            // retained instructions' cache indices; regionPairOffsets holds their code offsets.
            private static uint[] regionSH4Base = new uint[MaximumNativeRegions];
            // The attribution slice a region owns (it keeps it across reuse by later blocks).
            private static int[] regionSH4Capacity = new int[MaximumNativeRegions];
            private static int[] regionSH4Head = new int[MaximumNativeRegions];
            private static int[] regionSH4Starts = new int[MaximumNativeRegions];
            private static int[] regionSH4Counts = new int[MaximumNativeRegions];
            private static int regionCount;

            private static int RecordRegion(IntPtr entry, int length, string file, int line)
            {
                int region;
                if (freeRegionCount != 0)
                {
                    // A released record: its attribution slice (regionSH4Starts/Capacity)
                    // stays with it and is reused by whatever is named here next.
                    region = freeRegions[--freeRegionCount];
                }
                else
                {
                    if (regionCount >= MaximumNativeRegions)
                        throw new InvalidOperationException("SH4 native JIT region capacity exhausted.");
                    region = regionCount++;
                    regionSH4Starts[region] = 0;
                    regionSH4Capacity[region] = 0;
                }
                regionStart[region] = entry.ToInt64();
                regionEnd[region] = entry.ToInt64() + length;
                regionFile[region] = file;
                regionLine[region] = line;
                regionName[region] = null;
                regionPairOffsets[region] = null;
                regionLabelNames[region] = null;
                regionSH4Counts[region] = 0;
                return region;
            }

            // ---- Keyed block pool (SH4 compiled blocks) ----------------------
            // A compiled block is named by its key: the CPU's cache and the head index. Its
            // memory is never abandoned: a recompile of the same key whose code still fits
            // overwrites the block in place (same entry pointer, nothing allocated); one that
            // no longer fits moves to a new place and the old one goes on its CPU's free list,
            // where the next compile that fits takes it whole. A CPU reset returns all of its
            // blocks to that list. Only a block head's entry pointer refers to a block, it is
            // cleared when the head is invalidated, and a CPU compiles only on its own thread
            // between blocks -- so a block is never rewritten while anything can run or reach
            // it. The two CPUs keep separate free lists, so memory never changes hands between
            // threads. Each place keeps its RUNTIME_FUNCTION and region (same start address,
            // so both tables stay sorted); only their end and unwind fields are rewritten.
            public const int PoolGroupSH4 = 0;
            // The sound CPU's blocks (ARM7.JITx86).
            public const int PoolGroupARM7 = 1;

            private struct PooledBlock
            {
                internal IntPtr Entry;
                internal int Capacity;
                internal ExecutableSlab Slab;
                internal int Function;
                internal int Region;
                internal long Key;
                internal int Group;
            }

            private static PooledBlock[] pooled = new PooledBlock[4096];
            private static int pooledCount;
            private static readonly System.Collections.Generic.Dictionary<long, int> pooledByKey =
                new System.Collections.Generic.Dictionary<long, int>();
            private static readonly System.Collections.Generic.List<int>[] pooledFree = NewFreeLists();

            private static System.Collections.Generic.List<int>[] NewFreeLists()
            {
                var lists = new System.Collections.Generic.List<int>[3 * 32];
                for (int i = 0; i < lists.Length; i++)
                    lists[i] = new System.Collections.Generic.List<int>();
                return lists;
            }

            /// <summary>
            /// Where the block named <paramref name="key"/> goes: its own place when the code
            /// fits, else a free place that fits, else new memory. The caller then writes the
            /// code at the returned entry and the unwind info at <paramref name="unwindAt"/>.
            /// </summary>
            public static IntPtr PlacePooledBlock(long key, int group, int codeLength, int unwindLength,
                out IntPtr unwindAt, out int capacity,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                if (windows && unwindLength <= 0)
                    throw new InvalidOperationException("JITx86 Windows block has no unwind metadata.");
                int need = windows
                    ? AlignUp(AlignUp(codeLength, MetadataAlignment) + unwindLength, CodeAlignment)
                    : AlignUp(codeLength, CodeAlignment);

                lock (AllocationLock)
                {
                    int slot = pooledByKey.GetValueOrDefault(key, -1);
                    if (slot >= 0 && pooled[slot].Capacity < need)
                    {
                        pooledByKey.Remove(key);
                        ReleasePooled(slot);
                        slot = -1;
                    }
                    if (slot < 0)
                        slot = TakeFreePooled(group, need);
                    if (slot < 0)
                        slot = NewPooled(group, codeLength, unwindLength, windows, file, line);

                    ref PooledBlock block = ref pooled[slot];
                    block.Key = key;
                    pooledByKey[key] = slot;

                    int codeOffset = (int)(block.Entry.ToInt64() - block.Slab.Base.ToInt64());
                    int unwindOffset = windows ? AlignUp(codeOffset + codeLength, MetadataAlignment) : 0;
                    if (windows)
                    {
                        uint* runtimeFunction = (uint*)IntPtr.Add(block.Slab.FunctionTable, block.Function * RuntimeFunctionSize);
                        runtimeFunction[1] = unchecked((uint)(codeOffset + codeLength));
                        runtimeFunction[2] = unchecked((uint)unwindOffset);
                    }

                    int region = block.Region;
                    regionEnd[region] = block.Entry.ToInt64() + codeLength;
                    regionFile[region] = file;
                    regionLine[region] = line;
                    regionName[region] = null;
                    regionPairOffsets[region] = null;
                    regionLabelNames[region] = null;
                    regionSH4Counts[region] = 0;

                    unwindAt = windows ? IntPtr.Add(block.Slab.Base, unwindOffset) : IntPtr.Zero;
                    capacity = block.Capacity;
                    return block.Entry;
                }
            }

            // ---- SH4 blocks: never overwritten in place ---------------------------------
            // An SH4 block can have a live frame while the chain compiles something else (an
            // inlined JAL's CALL footer), so a recompile must not land where that frame will
            // return to. A recompiled head's old place is PARKED here and becomes free only at
            // the next hardware pass (HWController.SystemAdvance), which runs after the chain
            // has returned and discarded every block frame (its exits restore RSP from R14).
            // The head's own XCacheEntry.PoolSlot names its place: no key lookup.
            private static int[] sh4Pending = new int[1024];
            private static int sh4PendingCount;

            /// <summary>
            /// A place for an SH4 block of this size: a free one that fits, else new memory.
            /// <paramref name="oldSlot"/> (the head's previous place, or -1) is parked.
            /// </summary>
            /// <paramref name="key"/> names the block's head for <see cref="SweepWanted"/>.
            public static IntPtr PlaceSH4Block(long key, int oldSlot, int codeLength, int unwindLength,
                out IntPtr unwindAt, out int slot, out int region, out int capacity,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                if (windows && unwindLength <= 0)
                    throw new InvalidOperationException("JITx86 Windows block has no unwind metadata.");
                int need = windows
                    ? AlignUp(AlignUp(codeLength, MetadataAlignment) + unwindLength, CodeAlignment)
                    : AlignUp(codeLength, CodeAlignment);

                lock (AllocationLock)
                {
                    if (oldSlot >= 0)
                        ParkSH4Block(oldSlot);
                    slot = TakeFreePooled(PoolGroupSH4, need);
                    if (slot < 0)
                        slot = NewPooled(PoolGroupSH4, codeLength, unwindLength, windows, file, line);

                    ref PooledBlock block = ref pooled[slot];
                    block.Key = key;

                    int codeOffset = (int)(block.Entry.ToInt64() - block.Slab.Base.ToInt64());
                    int unwindOffset = windows ? AlignUp(codeOffset + codeLength, MetadataAlignment) : 0;
                    if (windows)
                    {
                        uint* runtimeFunction = (uint*)IntPtr.Add(block.Slab.FunctionTable, block.Function * RuntimeFunctionSize);
                        runtimeFunction[1] = unchecked((uint)(codeOffset + codeLength));
                        runtimeFunction[2] = unchecked((uint)unwindOffset);
                    }

                    region = block.Region;
                    regionEnd[region] = block.Entry.ToInt64() + codeLength;
                    regionFile[region] = file;
                    regionLine[region] = line;
                    regionName[region] = null;
                    regionPairOffsets[region] = null;
                    regionLabelNames[region] = null;
                    regionSH4Counts[region] = 0;

                    unwindAt = windows ? IntPtr.Add(block.Slab.Base, unwindOffset) : IntPtr.Zero;
                    capacity = block.Capacity;
                    return block.Entry;
                }
            }

            /// <summary>
            /// A block in <paramref name="group"/>'s own slabs that is never reused while the
            /// CPU runs -- only <see cref="ReleaseGroup"/> (a CPU reset) takes it back. For
            /// code whose old copy may still be on a stack when it is recompiled.
            /// </summary>
            public static IntPtr PlaceGroupBlock(int group, int codeLength, int unwindLength,
                out IntPtr unwindAt, out int capacity,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                if (windows && unwindLength <= 0)
                    throw new InvalidOperationException("JITx86 Windows block has no unwind metadata.");
                lock (AllocationLock)
                {
                    int slot = NewPooled(group, codeLength, unwindLength, windows, file, line);
                    ref PooledBlock block = ref pooled[slot];
                    block.Key = 1;   // in use until the group is released
                    int codeOffset = (int)(block.Entry.ToInt64() - block.Slab.Base.ToInt64());
                    unwindAt = windows
                        ? IntPtr.Add(block.Slab.Base, AlignUp(codeOffset + codeLength, MetadataAlignment))
                        : IntPtr.Zero;
                    capacity = block.Capacity;
                    return block.Entry;
                }
            }

            /// <summary>An SH4 head no longer reaches its place (its cache was reset).</summary>
            public static void ReleaseSH4Block(int slot)
            {
                lock (AllocationLock)
                    ParkSH4Block(slot);
            }

            // Set when the slab being filled runs low: blocks whose heads were invalidated and
            // never run again still hold their places then, and are collected at the next safe
            // point (JITx86.CollectDeadBlocks).
            internal static bool SweepWanted;
            // The last committed slab is in use.
            private static bool FlushWanted;

            internal static int PlaceCount => pooledCount;

            internal static bool TryGetBlockKey(int slot, out long key)
            {
                key = pooled[slot].Key;
                return pooled[slot].Group == PoolGroupSH4 && key > 0;
            }

            /// <summary>Commits the slabs SH4 blocks will use.</summary>
            public static void CommitInitialSlabs()
            {
                lock (AllocationLock)
                {
                    if (executableArenaUsed != 0) return;
                    bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                    for (int i = 0; i < InitialSlabs; i++)
                        releasedSlabs.Add(new ExecutableSlab(AllocateArenaSlab(DefaultSlabSize, windows), DefaultSlabSize, windows));
                }
            }

            private static void ParkSH4Block(int slot)
            {
                if ((uint)slot >= (uint)pooledCount || pooled[slot].Key < 0)
                    return;
                if (sh4PendingCount == sh4Pending.Length)
                    System.Array.Resize(ref sh4Pending, sh4Pending.Length * 2);
                sh4Pending[sh4PendingCount++] = slot;
            }

            /// <summary>
            /// The safe point: no SH4 block can be running or on the stack. Parked places
            /// become free.
            /// </summary>
            public static void RecycleParkedSH4Blocks()
            {
                if (FlushWanted)
                {
                    FlushWanted = SweepWanted = false;
                    _sh4.ClearICache();
                    Debugger.Debugger.ReapplyBreakpoints();
                    return;
                }
                if (SweepWanted)
                {
                    SweepWanted = false;
                    CollectDeadBlocks();
                }
                if (sh4PendingCount == 0)
                    return;
                lock (AllocationLock)
                {
                    for (int i = 0; i < sh4PendingCount; i++)
                        if (pooled[sh4Pending[i]].Key >= 0)
                            ReleasePooled(sh4Pending[i]);
                    sh4PendingCount = 0;
                }
            }

            /// <summary>
            /// A CPU reset invalidates everything <paramref name="group"/> compiled. Remove
            /// its unwind registrations and retain the committed slabs for the next run.
            /// Called only at a stopped boundary, after the CPU's caches were cleared (no
            /// entry pointer can reach any of it any more).
            /// </summary>
            public static void ReleaseGroup(int group)
            {
                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                lock (AllocationLock)
                {
                    for (int i = 0; i < pooledCount; i++)
                    {
                        ref PooledBlock block = ref pooled[i];
                        if (block.Group != group || block.Key == ReleasedKey)
                            continue;
                        if (group != PoolGroupSH4 && block.Key != -1)
                            pooledByKey.Remove(block.Key);
                        block.Key = ReleasedKey;
                        block.Slab = null;
                        if (freePooledSlotCount == freePooledSlots.Length)
                            System.Array.Resize(ref freePooledSlots, freePooledSlots.Length * 2);
                        freePooledSlots[freePooledSlotCount++] = i;
                    }
                    for (int bucket = 0; bucket < 32; bucket++)
                        pooledFree[group * 32 + bucket].Clear();
                    if (group == PoolGroupSH4)
                        sh4PendingCount = 0;

                    int kept = 0;
                    for (int i = 0; i < slabCount; i++)
                    {
                        ExecutableSlab slab = slabs[i];
                        if (slab.Group != group)
                        {
                            slabs[kept++] = slab;
                            continue;
                        }
                        // Every region named inside the slab (pooled places and raw images).
                        long slabStart = slab.Base.ToInt64(), slabEnd = slabStart + slab.Size;
                        for (int region = 0; region < regionCount; region++)
                        {
                            if (regionStart[region] < slabStart || regionStart[region] >= slabEnd)
                                continue;
                            regionStart[region] = 0;
                            regionEnd[region] = 0;
                            regionName[region] = null;
                            regionPairOffsets[region] = null;
                            regionLabelNames[region] = null;
                            regionSH4Counts[region] = 0;
                            if (freeRegionCount == freeRegions.Length)
                                System.Array.Resize(ref freeRegions, freeRegions.Length * 2);
                            freeRegions[freeRegionCount++] = region;
                        }
                        if (windows && slab.GrowableFunctionTable != IntPtr.Zero)
                            RtlDeleteGrowableFunctionTable(slab.GrowableFunctionTable);
                        slab.GrowableFunctionTable = IntPtr.Zero;
                        releasedSlabs.Add(slab);
                    }
                    for (int i = kept; i < slabCount; i++)
                        slabs[i] = null;
                    slabCount = kept;
                    currentSlabs[group + 1] = null;
                }
            }

            /// <summary>Frees the keyed places of <paramref name="group"/> whose block is dead.</summary>
            public static void ReleasePooledBlocks(int group, Func<long, bool> dead)
            {
                lock (AllocationLock)
                    for (int slot = 0; slot < pooledCount; slot++)
                    {
                        long key = pooled[slot].Key;
                        if (pooled[slot].Group != group || key < 0 || !dead(key)) continue;
                        pooledByKey.Remove(key);
                        ReleasePooled(slot);
                    }
            }

            private const long ReleasedKey = -2;

            private static void ReleasePooled(int slot)
            {
                ref PooledBlock block = ref pooled[slot];
                block.Key = -1;
                int region = block.Region;
                regionSH4Counts[region] = 0;
                regionEnd[region] = regionStart[region];
                pooledFree[block.Group * 32 + System.Numerics.BitOperations.Log2((uint)block.Capacity)].Add(slot);
            }

            private static int TakeFreePooled(int group, int need)
            {
                int first = System.Numerics.BitOperations.Log2((uint)need);
                for (int bucket = first; bucket < 32; bucket++)
                {
                    System.Collections.Generic.List<int> list = pooledFree[group * 32 + bucket];
                    for (int n = list.Count - 1; n >= 0; n--)
                    {
                        // Every place in a higher bucket fits; in the first one, check.
                        int slot = list[n];
                        if (pooled[slot].Capacity < need)
                            continue;
                        list[n] = list[list.Count - 1];
                        list.RemoveAt(list.Count - 1);
                        return slot;
                    }
                }
                return -1;
            }

            private static int NewPooled(int group, int codeLength, int unwindLength, bool windows, string file, int line)
            {
                ExecutableSlab slab = AcquireSlab(codeLength, unwindLength, windows, group);
                int codeOffset = AlignUp(slab.Used, CodeAlignment);
                int unwindOffset = windows ? AlignUp(codeOffset + codeLength, MetadataAlignment) : 0;
                int endOffset = windows
                    ? AlignUp(unwindOffset + unwindLength, CodeAlignment)
                    : AlignUp(codeOffset + codeLength, CodeAlignment);
                IntPtr entry = IntPtr.Add(slab.Base, codeOffset);
                int newRegion = RecordRegion(entry, codeLength, file, line);
                int function = -1;
                if (windows)
                {
                    function = slab.FunctionCount;
                    PublishRuntimeFunction(slab, codeOffset, codeLength, unwindOffset);
                }
                // Once a quarter of the slab is left, and again for each further sixteenth.
                int left = slab.Size - endOffset;
                if (left < slab.Size / 4 && left / (slab.Size / 16) != (slab.Size - slab.Used) / (slab.Size / 16))
                    SweepWanted = true;
                slab.Used = endOffset;

                int slot;
                if (freePooledSlotCount != 0)
                    slot = freePooledSlots[--freePooledSlotCount];
                else
                {
                    if (pooledCount == pooled.Length)
                        System.Array.Resize(ref pooled, pooled.Length * 2);
                    slot = pooledCount++;
                }
                pooled[slot] = new PooledBlock
                {
                    Entry = entry,
                    Capacity = endOffset - codeOffset,
                    Slab = slab,
                    Function = function,
                    Region = newRegion,
                    Key = -1,
                    Group = group,
                };
                return slot;
            }

            /// <summary>
            /// Names a chain image's entry points for the profile: a sample inside the block
            /// is reported as the nearest label at or below it. Written once per chain build.
            /// </summary>
            /// <summary>
            /// Names code another allocator placed (a chain image) for the profile, as
            /// NameRegionLabels names this one's.
            /// </summary>
            public static void NameExternalRegion(IntPtr entry, int length, string name, string[] labels, int[] offsets,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                lock (AllocationLock)
                {
                    int region = RecordRegion(entry, length, file, line);
                    regionName[region] = name;
                    regionPairOffsets[region] = offsets;
                    regionLabelNames[region] = labels;
                }
            }

            public static void NameRegionLabels(IntPtr entry, string name, string[] labels, int[] offsets)
            {
                lock (AllocationLock)
                {
                    long address = entry.ToInt64();
                    for (int i = regionCount - 1; i >= 0; i--)
                    {
                        if (regionStart[i] != address)
                            continue;
                        regionName[i] = name;
                        regionPairOffsets[i] = offsets;
                        regionLabelNames[i] = labels;
                        return;
                    }
                }
            }

            /// <summary>
            /// Names an allocated block for the hang report. <paramref name="pairOffsets"/>,
            /// when given, is each pair's code offset in the block (-1 for pairs not in it).
            /// </summary>
            public static void NameRegion(IntPtr entry, string name, int[] pairOffsets)
            {
                lock (AllocationLock)
                {
                    long address = entry.ToInt64();
                    for (int i = regionCount - 1; i >= 0; i--)
                    {
                        if (regionStart[i] != address)
                            continue;
                        regionName[i] = name;
                        regionPairOffsets[i] = pairOffsets;
                        return;
                    }
                }
            }

            /// <summary>
            /// Names a compiled SH4 block for the profile: guest PC of its head, and per guest
            /// instruction (cache index -> PC) the offset of its first emitted byte.
            /// </summary>
            public static void NameSH4Block(int region, uint baseAddress, int headIndex, ReadOnlySpan<int> indices, ReadOnlySpan<int> offsets)
            {
                if (indices.Length != offsets.Length)
                    throw new InvalidOperationException("SH4 native JIT attribution arrays are mismatched.");
                lock (AllocationLock)
                {
                    // The place's own region: a recycled place's region is anywhere in the
                    // table, so it is named directly, never searched for.
                    for (int i = region; i == region && (uint)i < (uint)regionCount; i++)
                    {
                        // A pooled block reuses its region's slice when the new block fits it.
                        int offset = regionSH4Starts[i];
                        if (indices.Length > regionSH4Capacity[i])
                        {
                            if (indices.Length > MaximumSH4AttributionInstructions - sh4AttributionUsed)
                            {
                                // Names are diagnostic: past the table's end a block goes unnamed.
                                regionSH4Counts[i] = 0;
                                return;
                            }
                            offset = sh4AttributionUsed;
                            sh4AttributionUsed += indices.Length;
                            regionSH4Capacity[i] = indices.Length;
                        }
                        for (int j = 0; j < indices.Length; j++)
                        {
                            sh4AttributionIndices[offset + j] = indices[j];
                            sh4AttributionOffsets[offset + j] = offsets[j];
                        }
                        regionSH4Base[i] = baseAddress;
                        regionSH4Head[i] = headIndex;
                        regionSH4Starts[i] = offset;
                        regionSH4Counts[i] = indices.Length;
                        return;
                    }
                }
            }

            public static bool InArena(long address) =>
                executableArenaBase != IntPtr.Zero &&
                address >= executableArenaBase.ToInt64() &&
                address < executableArenaBase.ToInt64() + ExecutableArenaSize;

            /// <summary>Describes the emitted block holding <paramref name="address"/>.</summary>
            public static string DescribeAddress(long address)
            {
                lock (AllocationLock)
                {
                    for (int i = regionCount - 1; i >= 0; i--)
                    {
                        if (address < regionStart[i] || address >= regionEnd[i])
                            continue;
                        long offset = address - regionStart[i];
                        int sh4Count = regionSH4Counts[i];
                        if (sh4Count != 0)
                        {
                            uint sh4Base = regionSH4Base[i];
                            string block = $"SH4 block 0x{((uint)regionSH4Head[i] << 1) + sh4Base:X8}";
                            int atStart = regionSH4Starts[i];
                            int best = -1, bestAt = -1;
                            for (int k = 0; k < sh4Count; k++)
                            {
                                int at = sh4AttributionOffsets[atStart + k];
                                if (at >= 0 && at <= offset && at > bestAt)
                                {
                                    best = k;
                                    bestAt = at;
                                }
                            }
                            if (best >= 0)
                                return $"{block} +0x{offset:X} (at 0x{((uint)sh4AttributionIndices[atStart + best] << 1) + sh4Base:X8} +0x{offset - bestAt:X})";
                            return $"{block} +0x{offset:X} (at block entry/exit code +0x0)";
                        }
                        string where = regionName[i] ??
                            (System.IO.Path.GetFileName(regionFile[i] ?? "?") + ":" + regionLine[i]);
                        int[] pairs = regionPairOffsets[i];
                        if (pairs != null)
                        {
                            int bestPair = -1, bestOffset = -1;
                            for (int p = 0; p < pairs.Length; p++)
                                if (pairs[p] >= 0 && pairs[p] <= offset && pairs[p] > bestOffset)
                                {
                                    bestPair = p;
                                    bestOffset = pairs[p];
                                }
                            if (bestPair >= 0 && regionLabelNames[i] != null)
                                return $"{where} +0x{offset:X} (at {regionLabelNames[i][bestPair]} +0x{offset - bestOffset:X})";
                            if (bestPair >= 0)
                                return $"{where} +0x{offset:X} (pair 0x{bestPair * 8:X4} +0x{offset - bestOffset:X})";
                        }
                        return $"{where} +0x{offset:X}";
                    }
                }
                return InArena(address) ? "JIT arena, unrecorded block" : $"0x{address:X}";
            }

            /// <summary>
            /// Profile-time only: the whole emitted region holding <paramref name="address"/> --
            /// its name, each pair's or label's offset, and its code bytes -- so a hot
            /// routine can be disassembled offline.
            /// </summary>
            public static void AppendRegionCode(System.Text.StringBuilder sb, long address)
            {
                lock (AllocationLock)
                {
                    for (int i = regionCount - 1; i >= 0; i--)
                    {
                        if (address < regionStart[i] || address >= regionEnd[i])
                            continue;
                        string where = regionName[i] ??
                            (System.IO.Path.GetFileName(regionFile[i] ?? "?") + ":" + regionLine[i]);
                        long length = regionEnd[i] - regionStart[i];
                        sb.AppendLine($"--- region {where} @0x{regionStart[i]:X}: {length} bytes");
                        int[] pairs = regionPairOffsets[i];
                        if (pairs != null)
                        {
                            var line = new System.Text.StringBuilder();
                            for (int p = 0; p < pairs.Length; p++)
                            {
                                if (pairs[p] < 0)
                                    continue;
                                string label = regionLabelNames[i] != null ? regionLabelNames[i][p] : $"0x{p * 8:X4}";
                                line.Append($" [{label}]=0x{pairs[p]:X}");
                                if (line.Length > 200) { sb.AppendLine("  labels" + line); line.Clear(); }
                            }
                            if (line.Length != 0) sb.AppendLine("  labels" + line);
                        }
                        unsafe
                        {
                            byte* code = (byte*)regionStart[i];
                            var hex = new System.Text.StringBuilder((int)length * 2);
                            for (long b = 0; b < length; b++)
                                hex.Append(code[b].ToString("X2"));
                            sb.AppendLine($"  code {hex}");
                        }
                        return;
                    }
                }
            }

            /// <summary>
            /// Profile-time only: the guest words of the compiled SH4 block the profile names
            /// <paramref name="block"/>, in emitted order with each one's x64 offset, so a
            /// hot block can be compiled offline without a RAM dump.
            /// </summary>
            public static void AppendSH4BlockWords(System.Text.StringBuilder sb, string block)
            {
                lock (AllocationLock)
                {
                    for (int i = regionCount - 1; i >= 0; i--)
                    {
                        int sh4Count = regionSH4Counts[i];
                        if (sh4Count == 0)
                            continue;
                        uint sh4Base = regionSH4Base[i];
                        if ($"SH4 block 0x{((uint)regionSH4Head[i] << 1) + sh4Base:X8}" != block)
                            continue;
                        bool inRam = (sh4Base & 0x1C000000u) == 0x0C000000u;
                        int atStart = regionSH4Starts[i];
                        sb.AppendLine($"--- {block}: {sh4Count} instructions, {regionEnd[i] - regionStart[i]} bytes x64");
                        for (int k = 0; k < sh4Count; k++)
                        {
                            int index = sh4AttributionIndices[atStart + k];
                            string word = inRam && (uint)index < (uint)(PX86.SEGADreamcastEmulator.Memory.RAM.SIZE_MAIN_RAM / 2)
                                ? ((ushort)(PX86.SEGADreamcastEmulator.Memory.RAM.MAIN_RAM[index >> 1] >> ((index & 1) * 16))).ToString("X4") : "----";
                            int at = sh4AttributionOffsets[atStart + k];
                            sb.AppendLine($"  {((uint)index << 1) + sh4Base:X8}  {word}  x64 +0x{at:X}");
                        }
                        unsafe
                        {
                            long codeLength = regionEnd[i] - regionStart[i];
                            byte* code = (byte*)regionStart[i];
                            var hex = new System.Text.StringBuilder((int)codeLength * 2);
                            for (long b = 0; b < codeLength; b++)
                                hex.Append(code[b].ToString("X2"));
                            sb.AppendLine($"  code @0x{regionStart[i]:X} {hex}");
                        }
                        return;
                    }
                }
            }

            [DllImport("kernel32", SetLastError = true)]
            private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocationType, uint protect);

            [DllImport("ntdll.dll")]
            private static extern int RtlAddGrowableFunctionTable(
                out IntPtr dynamicTable,
                IntPtr functionTable,
                uint entryCount,
                uint maximumEntryCount,
                ulong rangeBase,
                ulong rangeEnd);

            [DllImport("ntdll.dll")]
            private static extern void RtlGrowFunctionTable(IntPtr dynamicTable, uint newEntryCount);

            [DllImport("ntdll.dll")]
            private static extern void RtlDeleteGrowableFunctionTable(IntPtr dynamicTable);

            [DllImport("kernel32", SetLastError = true)]
            private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);

            private const uint MEM_DECOMMIT = 0x4000;

            [DllImport("libc", SetLastError = true)]
            private static extern IntPtr mmap(IntPtr address, UIntPtr length, int protect, int flags, int fd, IntPtr offset);

            [DllImport("libc", SetLastError = true)]
            private static extern int mprotect(IntPtr address, UIntPtr length, int protect);

            // Compatibility path for the legacy native chain emitter. Its prologue is:
            // push RBX/RBP/RSI/RDI/R12/R13/R14/R15; sub RSP, 0x28.
            public static IntPtr Allocate(byte[] code,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                return Allocate(code, LegacyChainWindowsUnwindInfo, file, line);
            }

            private static readonly byte[] LegacyChainWindowsUnwindInfo =
            {
                0x01, 0x10, 0x09, 0x00,
                0x10, 0x42,
                0x0C, 0xF0,
                0x0A, 0xE0,
                0x08, 0xD0,
                0x06, 0xC0,
                0x04, 0x70,
                0x03, 0x60,
                0x02, 0x50,
                0x01, 0x30,
                0x00, 0x00
            };


            public static IntPtr Allocate(X64Emitter emitter, int codeLength,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                return Allocate(emitter, codeLength, out _, file, line);
            }

            public static IntPtr Allocate(X64Emitter emitter, int codeLength, out int allocatedBytes,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                allocatedBytes = 0;
                if (emitter == null || codeLength <= 0)
                    return IntPtr.Zero;

                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                int unwindLength = windows ? emitter.WindowsUnwindInfoSize : 0;
                if (windows && unwindLength == 0)
                    throw new InvalidOperationException("JITx86 Windows block has no unwind metadata.");

                lock (AllocationLock)
                {
                    ExecutableSlab slab = AcquireSlab(codeLength, unwindLength, windows);
                    int codeOffset = AlignUp(slab.Used, CodeAlignment);
                    int unwindOffset = windows ? AlignUp(codeOffset + codeLength, MetadataAlignment) : 0;
                    int endOffset = windows
                        ? AlignUp(unwindOffset + unwindLength, CodeAlignment)
                        : AlignUp(codeOffset + codeLength, CodeAlignment);

                    IntPtr entry = IntPtr.Add(slab.Base, codeOffset);
                    emitter.PatchAbsoluteRel32(entry);
                    emitter.Code.CopyTo(entry);
                    RecordRegion(entry, codeLength, file, line);

                    if (windows)
                    {
                        emitter.CopyWindowsUnwindInfoTo(IntPtr.Add(slab.Base, unwindOffset));
                        PublishRuntimeFunction(slab, codeOffset, codeLength, unwindOffset);
                    }

                    slab.Used = endOffset;
                    allocatedBytes = endOffset - codeOffset;
                    return entry;
                }
            }

            public static IntPtr Allocate(X64Emitter.NativeCodeBuffer code, int codeLength, byte[] windowsUnwindInfo,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                if (code == null || codeLength <= 0)
                    return IntPtr.Zero;

                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                int unwindLength = windows ? windowsUnwindInfo?.Length ?? 0 : 0;
                if (windows && unwindLength == 0)
                    throw new InvalidOperationException("JITx86 Windows block has no unwind metadata.");

                lock (AllocationLock)
                {
                    ExecutableSlab slab = AcquireSlab(codeLength, unwindLength, windows);
                    int codeOffset = AlignUp(slab.Used, CodeAlignment);
                    int unwindOffset = windows ? AlignUp(codeOffset + codeLength, MetadataAlignment) : 0;
                    int endOffset = windows
                        ? AlignUp(unwindOffset + unwindLength, CodeAlignment)
                        : AlignUp(codeOffset + codeLength, CodeAlignment);

                    IntPtr entry = IntPtr.Add(slab.Base, codeOffset);
                    code.CopyTo(entry);
                    RecordRegion(entry, codeLength, file, line);

                    if (windows)
                    {
                        X86NativeHelpers.Copy(IntPtr.Add(slab.Base, unwindOffset), windowsUnwindInfo);
                        PublishRuntimeFunction(slab, codeOffset, codeLength, unwindOffset);
                    }

                    slab.Used = endOffset;
                    return entry;
                }
            }

            // Code that is not a function: no prologue, no epilogue, and no
            // RUNTIME_FUNCTION published for it. Compiled blocks are jumped to from
            // inside the chain entry's own frame and jump on to one another, so they
            // must not be described to Windows as functions of their own -- the frame
            // belongs to the entry block, whose record already covers it.
            // The compiler emits into a reusable fixed-size X64Emitter buffer.
            // Copy its live bytes straight into the native executable slab without
            // allocating a second managed byte[] for every compiled block.
            public static IntPtr AllocateRaw(X64Emitter.NativeCodeBuffer code, int codeLength, int group,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                if (code == null || codeLength <= 0)
                    return IntPtr.Zero;
                // NativeCodeBuffer.CopyTo copies its entire populated range.
                // Never reserve less space than the number of bytes it copies.
                if (codeLength != code.Count)
                    throw new ArgumentOutOfRangeException(nameof(codeLength));

                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                lock (AllocationLock)
                {
                    ExecutableSlab slab = AcquireSlab(codeLength, 0, windows, group);
                    int codeOffset = AlignUp(slab.Used, CodeAlignment);
                    IntPtr entry = IntPtr.Add(slab.Base, codeOffset);
                    code.CopyTo(entry);
                    RecordRegion(entry, codeLength, file, line);
                    slab.Used = AlignUp(codeOffset + codeLength, CodeAlignment);
                    return entry;
                }
            }

            public static IntPtr AllocateRaw(byte[] code,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                if (code == null || code.Length == 0)
                    return IntPtr.Zero;

                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                lock (AllocationLock)
                {
                    ExecutableSlab slab = AcquireSlab(code.Length, 0, windows);
                    int codeOffset = AlignUp(slab.Used, CodeAlignment);
                    IntPtr entry = IntPtr.Add(slab.Base, codeOffset);
                    X86NativeHelpers.Copy(entry, code);
                    RecordRegion(entry, code.Length, file, line);
                    slab.Used = AlignUp(codeOffset + code.Length, CodeAlignment);
                    return entry;
                }
            }

            public static IntPtr Allocate(byte[] code, byte[] windowsUnwindInfo,
                [System.Runtime.CompilerServices.CallerFilePath] string file = "",
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
            {
                if (code == null || code.Length == 0)
                    return IntPtr.Zero;

                bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                int unwindLength = windows ? windowsUnwindInfo?.Length ?? 0 : 0;
                if (windows && unwindLength == 0)
                    throw new InvalidOperationException("JITx86 Windows block has no unwind metadata.");

                lock (AllocationLock)
                {
                    ExecutableSlab slab = AcquireSlab(code.Length, unwindLength, windows);

                    int codeOffset = AlignUp(slab.Used, CodeAlignment);
                    int unwindOffset = windows
                        ? AlignUp(codeOffset + code.Length, MetadataAlignment)
                        : 0;
                    int endOffset = windows
                        ? AlignUp(unwindOffset + unwindLength, CodeAlignment)
                        : AlignUp(codeOffset + code.Length, CodeAlignment);

                    IntPtr entry = IntPtr.Add(slab.Base, codeOffset);
                    X86NativeHelpers.Copy(entry, code);
                    RecordRegion(entry, code.Length, file, line);

                    if (windows)
                    {
                        X86NativeHelpers.Copy(IntPtr.Add(slab.Base, unwindOffset), windowsUnwindInfo);

                        PublishRuntimeFunction(slab, codeOffset, code.Length, unwindOffset);
                    }

                    // Publish the consumed range only after code and unwind metadata are fully
                    // installed and the Windows function table has been accepted.
                    slab.Used = endOffset;
                    return entry;
                }
            }

            private static void PublishRuntimeFunction(ExecutableSlab slab, int codeOffset, int codeLength, int unwindOffset)
            {
                int functionIndex = slab.FunctionCount;
                if ((uint)functionIndex >= (uint)slab.MaximumFunctionCount)
                    throw new InvalidOperationException("JITx86 executable slab function table is full.");

                uint* runtimeFunction = (uint*)IntPtr.Add(slab.FunctionTable, functionIndex * RuntimeFunctionSize);
                runtimeFunction[0] = unchecked((uint)codeOffset);
                runtimeFunction[1] = unchecked((uint)(codeOffset + codeLength));
                runtimeFunction[2] = unchecked((uint)unwindOffset);

                uint newCount = unchecked((uint)(functionIndex + 1));
                if (slab.GrowableFunctionTable == IntPtr.Zero)
                {
                    ulong rangeBase = unchecked((ulong)slab.Base.ToInt64());
                    int status = RtlAddGrowableFunctionTable(
                        out slab.GrowableFunctionTable,
                        slab.FunctionTable,
                        newCount,
                        unchecked((uint)slab.MaximumFunctionCount),
                        rangeBase,
                        rangeBase + unchecked((uint)slab.Size));
                    if (status < 0 || slab.GrowableFunctionTable == IntPtr.Zero)
                        throw new InvalidOperationException("RtlAddGrowableFunctionTable failed for JITx86 slab.");
                }
                else
                {
                    RtlGrowFunctionTable(slab.GrowableFunctionTable, newCount);
                }

                slab.FunctionCount = functionIndex + 1;
            }

            private static ExecutableSlab AcquireSlab(int codeLength, int unwindLength, bool windows, int group = -1)
            {
                int maximumPadding = CodeAlignment - 1;
                int required = maximumPadding + codeLength;
                if (windows)
                    required += (MetadataAlignment - 1) + unwindLength + (CodeAlignment - 1);
                else
                    required += CodeAlignment - 1;

                ExecutableSlab slab = currentSlabs[group + 1];
                if (slab != null && slab.Size - slab.Used >= required && (!windows || slab.FunctionCount < slab.MaximumFunctionCount))
                    return slab;

                int tableReserve = windows ? AlignUp(MaxFunctionsPerSlab * RuntimeFunctionSize, CodeAlignment) : 0;
                int totalRequired = required + tableReserve;
                int slabSize = totalRequired > DefaultSlabSize ? AlignUp(totalRequired, AllocationGranularity) : DefaultSlabSize;

                // The lowest free one, so that every launch uses the same slabs again.
                slab = null;
                int free = -1;
                for (int i = 0; i < releasedSlabs.Count; i++)
                    if (releasedSlabs[i].Size >= slabSize && (free < 0 || releasedSlabs[i].Base.ToInt64() < releasedSlabs[free].Base.ToInt64()))
                        free = i;
                if (free >= 0)
                {
                    slab = releasedSlabs[free];
                    releasedSlabs[free] = releasedSlabs[releasedSlabs.Count - 1];
                    releasedSlabs.RemoveAt(releasedSlabs.Count - 1);
                    slab.Rearm(windows);
                    FlushWanted |= group == PoolGroupSH4 && releasedSlabs.Count == 0;
                }
                if (slab == null)
                    slab = new ExecutableSlab(AllocateArenaSlab(slabSize, windows), slabSize, windows);
                slab.Group = group;
                if (slabCount == slabs.Length)
                {
                    ExecutableSlab[] grown = new ExecutableSlab[slabs.Length << 1];
                    Array.Copy(slabs, grown, slabs.Length);
                    slabs = grown;
                }

                slabs[slabCount++] = slab;
                currentSlabs[group + 1] = slab;
                return slab;
            }


            private static IntPtr AllocateArenaSlab(int slabSize, bool windows)
            {
                slabSize = AlignUp(slabSize, AllocationGranularity);

                if (executableArenaBase == IntPtr.Zero)
                {
                    executableArenaBase = windows
                        ? VirtualAlloc(IntPtr.Zero, (UIntPtr)(uint)ExecutableArenaSize, MEM_RESERVE, PAGE_NOACCESS)
                        : mmap(IntPtr.Zero, (UIntPtr)(uint)ExecutableArenaSize, PROT_NONE, MAP_PRIVATE | MAP_ANON, -1, IntPtr.Zero);

                    if (executableArenaBase == IntPtr.Zero || executableArenaBase.ToInt64() == -1)
                        throw new InvalidOperationException("JITx86 executable arena reservation failed.");
                }

                int arenaOffset = AlignUp(executableArenaUsed, AllocationGranularity);
                if (arenaOffset > ExecutableArenaSize - slabSize)
                    throw new InvalidOperationException("JITx86 executable arena is full.");

                IntPtr address = IntPtr.Add(executableArenaBase, arenaOffset);
                if (windows)
                {
                    IntPtr committed = VirtualAlloc(address, (UIntPtr)(uint)slabSize, MEM_COMMIT, PAGE_EXECUTE_READWRITE);
                    if (committed != address)
                        throw new InvalidOperationException("JITx86 executable arena commit failed.");
                }
                else if (mprotect(address, (UIntPtr)(uint)slabSize, PROT_READ | PROT_WRITE | PROT_EXEC) != 0)
                {
                    throw new InvalidOperationException("JITx86 executable arena protection failed.");
                }

                executableArenaUsed = arenaOffset + slabSize;
                return address;
            }

            private static int AlignUp(int value, int alignment)
            {
                return (value + alignment - 1) & ~(alignment - 1);
            }

        // One-shot Ctrl+F10 memory snapshot. Arena reservation is NOT committed memory.
            internal static void AppendMemoryProfile(System.Text.StringBuilder sb)
            {
                lock (AllocationLock)
                {
                    long committed = 0, used = 0;
                    for (int i = 0; i < slabCount; i++)
                    {
                        committed += slabs[i].Size;
                        used += slabs[i].Used;
                    }
                    sb.AppendLine($"SH4 JIT x64 slabs: {slabCount:N0}; committed={committed / 1048576.0:N2} MiB; used={used / 1048576.0:N2} MiB; slack={(committed - used) / 1048576.0:N2} MiB");
                    sb.AppendLine($"SH4 JIT x64 arena: {(executableArenaBase == IntPtr.Zero ? 0 : ExecutableArenaSize) / 1048576.0:N2} MiB reserved VIRTUAL address space (not fully committed)");
                    sb.AppendLine($"SH4 JIT named native regions: {regionCount:N0} (metadata, not separate executable allocations)");
                    long live = 0, free = 0;
                    int liveCount = 0;
                    for (int i = 0; i < pooledCount; i++)
                    {
                        if (pooled[i].Key == ReleasedKey) continue;
                        if (pooled[i].Key == -1) free += pooled[i].Capacity;
                        else { live += pooled[i].Capacity; liveCount++; }
                    }
                    sb.AppendLine($"Pooled SH4 blocks: {pooledCount - freePooledSlotCount:N0} places ({liveCount:N0} live = {live / 1048576.0:N2} MiB, {pooledCount - freePooledSlotCount - liveCount:N0} free = {free / 1048576.0:N2} MiB, reused before any new memory)");
                }
            }

            // Individual blocks are carved from process-lifetime slabs and cannot be released
            // independently. Existing callers may retain this compatibility method; invalidated
            // code remains unreachable through the cache exactly as before.
            public static void Free(IntPtr mem, int size)
            {
            }

            /// <summary>
            /// Names code placed outside the slabs (a <see cref="ResettableArena"/>) for the
            /// hang report and the profile. A block at an address already named is renamed
            /// in place, so an arena that is reset and refilled does not grow the table.
            /// </summary>
            public static void NameArenaRegion(IntPtr entry, int length, string name, int[] pairOffsets)
            {
                lock (AllocationLock)
                {
                    long address = entry.ToInt64();
                    for (int i = regionCount - 1; i >= 0; i--)
                    {
                        if (regionStart[i] != address)
                            continue;
                        regionEnd[i] = address + length;
                        regionName[i] = name;
                        regionPairOffsets[i] = pairOffsets;
                        regionLabelNames[i] = null;
                        return;
                    }
                    // Naming is diagnostic: past the table's headroom a block simply goes
                    // unnamed rather than taking a slot the SH4's own blocks need.
                    if (regionCount >= MaximumNativeRegions - 4096)
                        return;
                    // A reused (released) record is not the last one: name the one returned.
                    int region = RecordRegion(entry, length, "", 0);
                    regionName[region] = name;
                    regionPairOffsets[region] = pairOffsets;
                }
            }

            /// <summary>
            /// A separately reserved executable range that a JIT fills front to back and
            /// drops as a whole. Nothing in it is released one block at a time: Reset makes
            /// the entire range reusable, and is called only once nothing can still run in
            /// it. Committed a step at a time as it fills; the reservation is address space.
            /// </summary>
            public sealed class ResettableArena
            {
                private const int CommitStep = 8 * 1024 * 1024;
                private readonly long size;
                private IntPtr reserved;
                // Native, so emitted code can test the room left (the smartV2 catalog's).
                private readonly unsafe long* usedCell = (long*)NativeMemory.AllocZeroed(8);
                private unsafe long used { get => *usedCell; set => *usedCell = value; }
                private long committed;

                public ResettableArena(long size)
                {
                    this.size = (size + AllocationGranularity - 1) & ~(long)(AllocationGranularity - 1);
                }

                public long Free => size - used;
                public long Used => used;
                public long Size => size;
                public unsafe long* UsedAddress => usedCell;

                public void Reset()
                {
                    used = 0;
                }

                // Reset, and every committed page goes back to the OS (the reservation, which
                // is only address space, stays for the next fill).
                public void Release()
                {
                    used = 0;
                    if (committed == 0)
                        return;
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                        VirtualFree(reserved, (UIntPtr)(ulong)committed, MEM_DECOMMIT);
                    else
                        mprotect(reserved, (UIntPtr)(ulong)committed, PROT_NONE);
                    committed = 0;
                }

                public IntPtr Take(int bytes)
                {
                    bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                    if (reserved == IntPtr.Zero)
                    {
                        reserved = windows
                            ? VirtualAlloc(IntPtr.Zero, (UIntPtr)(ulong)size, MEM_RESERVE, PAGE_NOACCESS)
                            : mmap(IntPtr.Zero, (UIntPtr)(ulong)size, PROT_NONE, MAP_PRIVATE | MAP_ANON, -1, IntPtr.Zero);
                        if (reserved == IntPtr.Zero || reserved.ToInt64() == -1)
                            throw new InvalidOperationException("JITx86 resettable arena reservation failed.");
                    }

                    long offset = (used + CodeAlignment - 1) & ~(long)(CodeAlignment - 1);
                    if (bytes <= 0 || offset + bytes > size)
                        throw new InvalidOperationException("JITx86 resettable arena is full.");

                    while (offset + bytes > committed)
                    {
                        long step = Math.Min(CommitStep, size - committed);
                        IntPtr address = IntPtr.Add(reserved, (int)committed);
                        if (windows)
                        {
                            if (VirtualAlloc(address, (UIntPtr)(ulong)step, MEM_COMMIT, PAGE_EXECUTE_READWRITE) != address)
                                throw new InvalidOperationException("JITx86 resettable arena commit failed.");
                        }
                        else if (mprotect(address, (UIntPtr)(ulong)step, PROT_READ | PROT_WRITE | PROT_EXEC) != 0)
                        {
                            throw new InvalidOperationException("JITx86 resettable arena protection failed.");
                        }
                        committed += step;
                    }

                    used = offset + bytes;
                    return IntPtr.Add(reserved, (int)offset);
                }
            }
        }
    }
}
