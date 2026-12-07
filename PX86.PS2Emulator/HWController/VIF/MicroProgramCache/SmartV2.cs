using PX86;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.VU.VU1;

namespace PX86.PS2Emulator.HWController;

// ============================================================================
//  smartV2 (VU1 mode 3) programs.
//
//  Code is compiled per UPLOAD REGION: the pairs one upload batch wrote (consecutive
//  MPGs that continue each other with no program start between them are one batch).
//  A program never extends into another region, so an overlay swapped into one slot
//  only ever touches the code compiled for that slot.
//
//  Compiling a region once gives it every entry it can be entered at without a
//  computed jump the compiler cannot see (VU1_JITx86.CompileSmartV2Program). A pair
//  that is entered anyway with no entry -- a JR through a table in data memory -- gets
//  an ENTRY STUB: the code from that pair to the first pair that already has an entry,
//  never a second copy of the region.
//
//  Validity is the words. The catalog keeps every program and stub it compiled with
//  the words of the pairs it holds; whenever those words are in micro memory again it
//  is published by pointer, never compiled again. An upload withdraws only the
//  programs holding a pair whose words it actually CHANGED: re-sending identical code
//  invalidates nothing.
//
//  The row table is the only place smartV2 checks validity at run time: the chain's
//  dispatch reads a row when a jump leaves the code it is running, and a zero entry
//  comes here (SmartV2EnsureEntry).
//
//  Code is compiled once per PROGRAM, not per address: a game that loads the same
//  microcode at another address (a streaming overlay manager) gets a copy of the code
//  compiled the first time, with its VU addresses moved (SmartV2Master,
//  VU1_JITx86.RelocateSmartV2Program) -- a memcpy and a patch list, never a compile. A
//  copy lives only while it is published: withdrawn, its memory goes back to its
//  master's free copies and it is placed again if its words return.
//
//  All smartV2 code lives in VU1_JITx86.SmartV2Arena. When a compile would not fit,
//  every program is dropped and the range starts over -- nothing smartV2 compiles can
//  exhaust the EE/IOP executable memory.
// ============================================================================
internal sealed unsafe partial class VifMicroProgramCache
{
    private sealed class SmartV2Program
    {
        internal required int Id;
        internal required bool Full;
        // The pairs the image holds code for, ascending, and their words as compiled.
        internal required int[] Pairs;
        internal required uint[] Words;
        // The pairs it gives an entry at.
        internal required int[] Entries;
        // The compiled program this is, and how many pairs past the master's base it sits.
        // Compiled is the master's own image at delta 0, else a copy -- null while the
        // program is withdrawn (its copy went back to the master).
        internal required SmartV2Master Master;
        internal required int Delta;
        internal VU1_JITx86.SmartV2Compiled? Compiled;
        internal bool Published;
        // Its place in smartV2Published while published.
        internal int PublishedIndex = -1;
        // Pairs as a bitmap and as ascending runs {start, length}, built on first use.
        private ulong[]? pairBits;
        private int[]? runs;
        internal ulong[] PairBits => pairBits ??= ProgramPairBits(Pairs, SmartV2PairCount);
        internal int[] Runs => runs ??= ProgramPairRuns(Pairs);
    }

    // One compile, and every placement of the same program shares it (SmartV2MasterFor).
    private sealed class SmartV2Master
    {
        internal required int[] Key;
        internal required VU1_JITx86.SmartV2Compiled Compiled;
        // The lowest pair of its program, where Compiled sits.
        internal required int BasePair;
        // Copyable to other bases (VU1_JITx86.SmartV2PlanKey).
        internal required bool Plain;
        // Immutable compile inputs: a state rebuilds the master from them rather than
        // serializing process-local executable addresses.
        internal required int RootPair;
        internal required int[] CompileRegions;
        internal required bool[]? CompileStops;
        internal required uint[] CompileImage;
        // Copies no program holds any more, each ImageBytes long, ready for the next one.
        internal readonly Stack<IntPtr> FreeCopies = new Stack<IntPtr>();
    }

    private const int SmartV2PairCount = 2048;
    private const int SmartV2WordCount = SmartV2PairCount * 2;

    // Every master, by key hash.
    private readonly Dictionary<ulong, List<SmartV2Master>> smartV2Masters = new Dictionary<ulong, List<SmartV2Master>>();

    private readonly List<SmartV2Program> smartV2Programs = new List<SmartV2Program>(64);
    // Every cataloged program giving an entry at the pair.
    private readonly List<SmartV2Program>?[] smartV2ByEntry = new List<SmartV2Program>?[SmartV2PairCount];
    // Every cataloged FULL program holding code at the pair.
    private readonly List<SmartV2Program>?[] smartV2Coverers = new List<SmartV2Program>?[SmartV2PairCount];
    // The published programs, in no particular order (each knows its index).
    private readonly List<SmartV2Program> smartV2Published = new List<SmartV2Program>(64);

    // The upload region each pair belongs to, and micro memory as it was last seen, so
    // an upload knows which words it really changed.
    private readonly int[] smartV2RegionOf = new int[SmartV2PairCount];
    private readonly uint[] smartV2Seen = new uint[SmartV2WordCount];
    private int smartV2NextRegion = 1;
    // Native so the emitted VIF launch can drop the batch at a program start, as
    // SmartV2ProgramStart does. Process-lifetime, starts at -1.
    internal readonly int* SmartV2BatchRegionSlot = NewBatchRegionSlot();
    private int smartV2BatchRegion { get => *SmartV2BatchRegionSlot; set => *SmartV2BatchRegionSlot = value; }

    private static int* NewBatchRegionSlot()
    {
        int* slot = (int*)System.Runtime.InteropServices.NativeMemory.Alloc(4);
        *slot = -1;
        return slot;
    }
    private int smartV2BatchEnd = -1;
    private readonly bool[] smartV2StopAt = new bool[SmartV2PairCount];

    internal int SmartV2ProgramCount => smartV2Programs.Count;
    internal long SmartV2Hits { get; private set; }
    internal long SmartV2Misses { get; private set; }
    internal long SmartV2Resets { get; private set; }
    // Programs placed as a copy of one already compiled (no compile).
    internal long SmartV2Placements { get; private set; }

    // Micro memory over [startWord, startWord + wordCount) was written (an MPG, an SPR
    // transfer). The range joins the upload batch it continues, or starts a region of its
    // own; every published program holding a pair whose words changed is withdrawn.
    internal void SmartV2CompleteUpload(uint startWord, uint wordCount)
    {
        uint[]? code = nativeVu?.CodeMem;
        if (wordCount == 0 || code == null)
            return;
        if (wordCount > SmartV2WordCount)
            wordCount = SmartV2WordCount;

        int firstWord = (int)(startWord & (SmartV2WordCount - 1));
        int firstPair = firstWord >> 1;
        int endPair = (firstWord + (int)wordCount + 1) >> 1;      // unwrapped, exclusive

        // Identical code re-sent changes nothing: the pairs keep the region they were
        // compiled in, and the batch stops here, so a game re-sending its whole image with
        // one slot changed gets a region boundary exactly around that slot.
        Span<ulong> changedPairs = stackalloc ulong[SmartV2PairCount / 64];
        changedPairs.Clear();
        if (!TakeChangedWords(code, smartV2Seen, firstWord, (int)wordCount, changedPairs))
        {
            smartV2BatchRegion = -1;
            return;
        }

        int region = smartV2BatchRegion >= 0 && firstPair == smartV2BatchEnd
            ? smartV2BatchRegion
            : smartV2NextRegion++;
        smartV2BatchRegion = region;
        smartV2BatchEnd = endPair;
        for (int p = firstPair; p < endPair; p++)
            smartV2RegionOf[p & (SmartV2PairCount - 1)] = region;

        // Every published program holding a pair whose words changed is withdrawn.
        for (int i = smartV2Published.Count - 1; i >= 0; i--)
        {
            SmartV2Program program = smartV2Published[i];
            if (PairBitsIntersect(program.PairBits, changedPairs))
                SmartV2Unpublish(program);
        }
    }

    // A program is about to start at startPair (MSCAL, MSCALF, MSCNT, CMSAR1). The next
    // upload begins a new batch.
    internal void SmartV2ProgramStart(uint[] code, int startPair)
    {
        smartV2BatchRegion = -1;
        SmartV2EnsureEntry(code, startPair);
    }

    // The chain needs an entry at pair (a launch, a jump out of the code it was running,
    // a resume after a savestate). Returns whether the pair has an entry now.
    //   1. A cataloged program giving an entry here whose words are in micro memory
    //      again is published by pointer.
    //   2. A cataloged program of this region holding the pair whose words still match is
    //      published (it brings the region's code back), and gives the entry if it can.
    //   3. Otherwise this pair is compiled: the region's program when nothing published
    //      holds the region's code, an entry stub into it when something does.
    internal bool SmartV2EnsureEntry(uint[] code, int pair)
    {
        pair &= SmartV2PairCount - 1;
        VU1.SmartV2_IndexEntry* rows = nativeVu != null ? nativeVu.SmartV2_Table : null;
        if (rows == null)
            return false;
        if (rows[pair].Entry != IntPtr.Zero)
            return true;

        // Out of room for one more compile or copy: everything smartV2 compiled goes, and
        // the range starts over. Nothing runs in it now -- the chain asks from dispatch,
        // with the run's registers flushed, or a program is about to start.
        if (VU1_JITx86.SmartV2Arena.Free < VU1_JITx86.SmartV2CompileReserve)
        {
            SmartV2DropAll();
            SmartV2Resets++;
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[smartV2] code range full: every program dropped (reset {SmartV2Resets})");
        }

        List<SmartV2Program>? entering = smartV2ByEntry[pair];
        if (entering != null)
        {
            for (int c = entering.Count - 1; c >= 0; c--)
            {
                SmartV2Program candidate = entering[c];
                if (candidate.Published || !SmartV2Matches(candidate, code))
                    continue;
                SmartV2Publish(candidate);
                if (rows[pair].Entry != IntPtr.Zero)
                {
                    SmartV2Hits++;
                    return true;
                }
            }
        }

        List<SmartV2Program>? covering = smartV2Coverers[pair];
        if (covering != null)
        {
            for (int c = covering.Count - 1; c >= 0; c--)
            {
                SmartV2Program candidate = covering[c];
                if (candidate.Published || !SmartV2Matches(candidate, code))
                    continue;
                SmartV2Publish(candidate);
                break;
            }
            if (rows[pair].Entry != IntPtr.Zero)
            {
                SmartV2Hits++;
                return true;
            }
        }

        SmartV2Misses++;
        // Why: no code was ever compiled for this pair, or every version compiled for it
        // has words that changed since (the newest one's first changed pair is named).
        {
            List<SmartV2Program>? seen = entering ?? covering;
            int stalePair = -1;
            if (seen != null && seen.Count != 0)
            {
                SmartV2Program newest = seen[seen.Count - 1];
                for (int k = 0; k < newest.Pairs.Length && stalePair < 0; k++)
                {
                    int p = newest.Pairs[k];
                    if (code[p * 2] != newest.Words[k * 2] || code[p * 2 + 1] != newest.Words[k * 2 + 1])
                        stalePair = p;
                }
            }
            VU1_JITx86.SmartV2CompileReason = stalePair >= 0
                ? $"{seen!.Count} older version(s) stale, first changed pair 0x{stalePair * 8:X4}"
                : seen != null && seen.Count != 0 ? $"{seen.Count} version(s) held elsewhere" : "first time";
        }
        int region = smartV2RegionOf[pair];
        bool regionHeld = false;
        for (int q = pair; q >= 0 && smartV2RegionOf[q] == region && !regionHeld; q--)
            regionHeld = SmartV2HeldByFull(q);
        for (int q = pair + 1; q < SmartV2PairCount && smartV2RegionOf[q] == region && !regionHeld; q++)
            regionHeld = SmartV2HeldByFull(q);

        bool[]? stopAt = null;
        if (regionHeld)
        {
            stopAt = smartV2StopAt;
            for (int q = 0; q < SmartV2PairCount; q++)
                stopAt[q] = rows[q].Entry != IntPtr.Zero;
        }

        VU1_JITx86.SmartV2Plan? plan = VU1_JITx86.DiscoverSmartV2Program(pair, smartV2RegionOf, stopAt);
        if (plan == null)
            return false;
        SmartV2Master master = SmartV2MasterFor(plan, pair, smartV2RegionOf, stopAt, code, true, out int delta);
        VU1_JITx86.SmartV2Compiled compiled = SmartV2Place(master, delta);

        int count = 0;
        int entryCount = 0;
        for (int p = 0; p < SmartV2PairCount; p++)
        {
            if (compiled.InProgram[p])
                count++;
            if (compiled.EntryOffset[p] >= 0)
                entryCount++;
        }
        int[] pairs = new int[count];
        uint[] words = new uint[count * 2];
        int[] entries = new int[entryCount];
        int n = 0;
        int e = 0;
        for (int p = 0; p < SmartV2PairCount; p++)
        {
            if (compiled.EntryOffset[p] >= 0)
                entries[e++] = p;
            if (!compiled.InProgram[p])
                continue;
            pairs[n] = p;
            words[n * 2] = code[p * 2];
            words[n * 2 + 1] = code[p * 2 + 1];
            n++;
        }

        SmartV2Program program = new SmartV2Program
        {
            Id = smartV2Programs.Count,
            Full = stopAt == null,
            Pairs = pairs,
            Words = words,
            Entries = entries,
            Master = master,
            Delta = delta,
            Compiled = compiled,
        };
        smartV2Programs.Add(program);
        for (int k = 0; k < entries.Length; k++)
            (smartV2ByEntry[entries[k]] ??= new List<SmartV2Program>(2)).Add(program);
        if (program.Full)
            for (int k = 0; k < pairs.Length; k++)
                (smartV2Coverers[pairs[k]] ??= new List<SmartV2Program>(2)).Add(program);
        SmartV2Publish(program);
        return rows[pair].Entry != IntPtr.Zero;
    }

    // The master a discovered program is: one already compiled with the same key (the
    // plan is then dropped, and delta says how far from it this one sits), or the plan
    // compiled now (delta 0). A program that is not plain is shared only at its own base:
    // its key carries the base.
    private SmartV2Master SmartV2MasterFor(VU1_JITx86.SmartV2Plan plan, int rootPair, int[] regionOf,
        bool[]? stopAt, uint[] code, bool cloneInputs, out int delta)
    {
        int[] key = VU1_JITx86.SmartV2PlanKey(plan, out int basePair, out bool plain);
        if (!plain)
        {
            Array.Resize(ref key, key.Length + 2);
            key[^2] = -4;
            key[^1] = basePair;
        }
        ulong hash = 14695981039346656037UL;
        for (int k = 0; k < key.Length; k++)
        {
            hash ^= (uint)key[k];
            hash *= 1099511628211UL;
        }
        List<SmartV2Master>? sameHash = null;
        if (smartV2Masters.TryGetValue(hash, out sameHash))
        {
            for (int m = 0; m < sameHash.Count; m++)
            {
                if (!sameHash[m].Key.AsSpan().SequenceEqual(key))
                    continue;
                delta = basePair - sameHash[m].BasePair;
                return sameHash[m];
            }
        }

        SmartV2Master master = new SmartV2Master
        {
            Key = key,
            Compiled = VU1_JITx86.EmitSmartV2Program(plan),
            BasePair = basePair,
            Plain = plain,
            RootPair = rootPair,
            CompileRegions = cloneInputs ? (int[])regionOf.Clone() : regionOf,
            CompileStops = stopAt == null ? null : cloneInputs ? (bool[])stopAt.Clone() : stopAt,
            CompileImage = cloneInputs ? (uint[])code.Clone() : code,
        };
        if (sameHash == null)
            smartV2Masters[hash] = sameHash = new List<SmartV2Master>(1);
        sameHash.Add(master);
        delta = 0;
        return master;
    }

    // The master's code delta pairs past its base: its own image at 0, else a copy, in a
    // block a withdrawn copy gave back when there is one.
    private VU1_JITx86.SmartV2Compiled SmartV2Place(SmartV2Master master, int delta)
    {
        if (delta == 0)
            return master.Compiled;
        IntPtr block = master.FreeCopies.Count != 0
            ? master.FreeCopies.Pop()
            : VU1_JITx86.SmartV2Arena.Take(master.Compiled.ImageBytes);
        SmartV2Placements++;
        return VU1_JITx86.RelocateSmartV2Program(master.Compiled, delta, block);
    }

    // A withdrawn copy's memory goes back to its master; the program keeps its words and
    // is placed again when they return. Nothing runs in it (an upload or a withdrawal is
    // never mid-run), but a resume point left in it is dropped all the same: the run
    // would continue through dispatch.
    private void SmartV2ReleaseCopy(SmartV2Program program)
    {
        VU1_JITx86.SmartV2Compiled? compiled = program.Compiled;
        if (compiled == null || ReferenceEquals(compiled, program.Master.Compiled))
            return;
        if (nativeVu != null)
        {
            ulong start = (ulong)compiled.Image, end = start + (ulong)compiled.ImageBytes;
            if (nativeVu.runState->SmartResume - start < end - start ||
                nativeVu.runState->SmartCarryOn - start < end - start)
            {
                nativeVu.runState->SmartResume = 0;
                nativeVu.runState->SmartCarryOn = 0;
            }
        }
        program.Master.FreeCopies.Push(compiled.Image);
        program.Compiled = null;
    }

    // A published FULL program holds the pair (the coverers are every full one that does).
    private bool SmartV2HeldByFull(int pair)
    {
        List<SmartV2Program>? coverers = smartV2Coverers[pair];
        if (coverers == null)
            return false;
        for (int k = 0; k < coverers.Count; k++)
            if (coverers[k].Published)
                return true;
        return false;
    }

    // The program's pairs still hold the words it was compiled from.
    private static bool SmartV2Matches(SmartV2Program program, uint[] code) =>
        ProgramWordsMatch(program.Runs, program.Words, code);

    // ---- shared by the VU1 and VU0 catalogs ----

    // The pairs (ascending) as a bitmap of pairCount bits.
    private static ulong[] ProgramPairBits(int[] pairs, int pairCount)
    {
        ulong[] bits = new ulong[pairCount / 64];
        for (int k = 0; k < pairs.Length; k++)
            bits[pairs[k] >> 6] |= 1UL << (pairs[k] & 63);
        return bits;
    }

    // The pairs (ascending) as runs {start, length}.
    private static int[] ProgramPairRuns(int[] pairs)
    {
        var runs = new List<int>(4);
        for (int k = 0; k < pairs.Length;)
        {
            int start = pairs[k], end = k + 1;
            while (end < pairs.Length && pairs[end] == pairs[end - 1] + 1)
                end++;
            runs.Add(start);
            runs.Add(end - k);
            k = end;
        }
        return runs.ToArray();
    }

    // Words holds each run's pair words back to back, in pair order.
    private static bool ProgramWordsMatch(int[] runs, uint[] words, uint[] code)
    {
        int offset = 0;
        for (int r = 0; r < runs.Length; r += 2)
        {
            int length = runs[r + 1] * 2;
            if (!code.AsSpan(runs[r] * 2, length).SequenceEqual(words.AsSpan(offset, length)))
                return false;
            offset += length;
        }
        return true;
    }

    private static bool PairBitsIntersect(ulong[] bits, ReadOnlySpan<ulong> changed)
    {
        for (int k = 0; k < changed.Length; k++)
            if ((bits[k] & changed[k]) != 0)
                return true;
        return false;
    }

    // Brings seen up to code over [firstWord, firstWord + wordCount) (wrapping at seen's
    // length), marking the pair of every word that differed. Returns whether any did.
    private static bool TakeChangedWords(uint[] code, uint[] seen, int firstWord, int wordCount, Span<ulong> changedPairs)
    {
        bool any = false;
        int size = seen.Length;
        int head = Math.Min(wordCount, size - firstWord);
        any |= TakeChangedSegment(code, seen, firstWord, head, changedPairs);
        if (wordCount > head)
            any |= TakeChangedSegment(code, seen, 0, wordCount - head, changedPairs);
        return any;
    }

    private static bool TakeChangedSegment(uint[] code, uint[] seen, int start, int count, Span<ulong> changedPairs)
    {
        if (code.AsSpan(start, count).SequenceEqual(seen.AsSpan(start, count)))
            return false;
        bool any = false;
        for (int w = start, end = start + count; w < end; w++)
        {
            uint value = code[w];
            if (seen[w] == value)
                continue;
            seen[w] = value;
            changedPairs[w >> 7] |= 1UL << ((w >> 1) & 63);
            any = true;
        }
        return any;
    }

    // Writes the rows of the program's entry pairs and registers it as holding its
    // pairs, so an upload changing any of them withdraws it.
    private void SmartV2Publish(SmartV2Program program)
    {
        VU1.SmartV2_IndexEntry* rows = nativeVu != null ? nativeVu.SmartV2_Table : null;
        if (rows == null || program.Published)
            return;

        program.Compiled ??= SmartV2Place(program.Master, program.Delta);
        int[] entryOffset = program.Compiled.EntryOffset;
        IntPtr image = program.Compiled.Image;
        int[] entries = program.Entries;
        for (int k = 0; k < entries.Length; k++)
        {
            int p = entries[k];
            // A row another published program already gives is left as it is: both are
            // valid for the code in micro memory now.
            if (rows[p].Entry != IntPtr.Zero)
                continue;
            rows[p].Entry = image + entryOffset[p];
            rows[p].Owner = program.Id;
        }
        program.PublishedIndex = smartV2Published.Count;
        smartV2Published.Add(program);
        program.Published = true;
    }

    private void SmartV2Unpublish(SmartV2Program program)
    {
        if (!program.Published)
            return;
        VU1.SmartV2_IndexEntry* rows = nativeVu != null ? nativeVu.SmartV2_Table : null;
        if (rows != null)
        {
            int[] entries = program.Entries;
            for (int k = 0; k < entries.Length; k++)
            {
                int p = entries[k];
                if (rows[p].Owner != program.Id)
                    continue;
                rows[p].Entry = IntPtr.Zero;
                rows[p].Resume = IntPtr.Zero;
                rows[p].Carry = IntPtr.Zero;
                rows[p].Flags = 0;
                rows[p].Owner = -1;
            }
        }
        int last = smartV2Published.Count - 1;
        SmartV2Program moved = smartV2Published[last];
        smartV2Published[program.PublishedIndex] = moved;
        moved.PublishedIndex = program.PublishedIndex;
        smartV2Published.RemoveAt(last);
        program.PublishedIndex = -1;
        program.Published = false;
        SmartV2ReleaseCopy(program);
    }

    // Everything published is withdrawn (mode switch, savestate). The catalog stays: a
    // program whose code is in micro memory again comes back by pointer. Micro memory may
    // have been replaced without an upload being seen, so it is taken as it is now, one
    // region, until uploads shape it again.
    internal void SmartV2Withdraw()
    {
        for (int i = 0; i < smartV2Programs.Count; i++)
            SmartV2Unpublish(smartV2Programs[i]);
        if (nativeVu == null)
            return;
        nativeVu.runState->SmartResume = 0;
        uint[]? code = nativeVu.CodeMem;
        if (code != null)
            Array.Copy(code, smartV2Seen, SmartV2WordCount);
        Array.Clear(smartV2RegionOf);
        smartV2BatchRegion = -1;
    }

    // Every program goes and the code range starts over. Only called with nothing running
    // in it; the cached-register map the chain holds points into the range, so it goes too
    // (the registers are already flushed whenever the cache is asked for an entry).
    private void SmartV2DropAll()
    {
        for (int i = 0; i < smartV2Programs.Count; i++)
            SmartV2Unpublish(smartV2Programs[i]);
        smartV2Programs.Clear();
        Array.Clear(smartV2ByEntry);
        Array.Clear(smartV2Coverers);
        smartV2Published.Clear();
        smartV2Masters.Clear();
        VU1_JITx86.SmartV2Arena.Reset();
        if (nativeVu != null)
        {
            nativeVu.runState->SmartCacheMap = 0;
            nativeVu.runState->SmartResume = 0;
        }
    }

    internal void SmartV2ResetCatalog()
    {
        SmartV2Withdraw();
        SmartV2DropAll();
        // A reset (not a full code range): the compiled programs' pages go back to the OS.
        VU1_JITx86.SmartV2Arena.Release();
    }
}
