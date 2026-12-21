using PX86;
using PX86.PS2Emulator.VU.VU0;
using NativeVu0 = PX86.PS2Emulator.VU.VU0.VU0;

namespace PX86.PS2Emulator.HWController;

// ============================================================================
//  smartV2 (VU0 mode 3) programs: VU1 smartV2's catalog (SmartV2.cs) for VU0.
//
//  Code is compiled per UPLOAD REGION -- the pairs one upload batch wrote -- and a
//  program never extends into another region. Validity is the words: every program and
//  entry stub is kept with the words of the pairs it holds and published by pointer
//  whenever those words are in micro memory again; an upload withdraws only the
//  programs holding a pair whose words it actually CHANGED.
//
//  The row table is the only place smartV2 checks validity at run time: dispatch reads
//  a row when a jump leaves the code it is running, and a zero entry comes here
//  (SmartV2Vu0EnsureEntry). All of it lives in VU0_V2.SmartV2Arena; when a compile
//  would not fit, every program is dropped and the range starts over.
// ============================================================================
internal sealed unsafe partial class VifMicroProgramCache
{
    private sealed class SmartV2Vu0Program
    {
        internal required int Id;
        internal required bool Full;
        // The pairs the image holds code for, ascending, and their words as compiled.
        internal required int[] Pairs;
        internal required uint[] Words;
        // The pairs it gives an entry at.
        internal required int[] Entries;
        internal required VU0_V2.SmartV2Compiled Compiled;
        // Immutable compiler inputs retained solely for savestate reconstruction.
        internal required int RootPair;
        internal required int[] CompileRegions;
        internal required bool[]? CompileStops;
        internal required uint[] CompileImage;
        // Its native record (SmartV2Native): publication, image, entries, words.
        internal SmartV2Prog* N;
        internal bool Published => N != null && N->Published != 0;
        // Pairs as a bitmap and as ascending runs {start, length}, built on first use.
        private ulong[]? pairBits;
        private int[]? runs;
        internal ulong[] PairBits => pairBits ??= ProgramPairBits(Pairs, SmartV2Vu0PairCount);
        internal int[] Runs => runs ??= ProgramPairRuns(Pairs);
    }

    private const int SmartV2Vu0PairCount = 512;
    private const int SmartV2Vu0WordCount = SmartV2Vu0PairCount * 2;

    private readonly List<SmartV2Vu0Program> smartV2Vu0Programs = new List<SmartV2Vu0Program>(32);
    // Every cataloged FULL program holding code at the pair.
    private readonly List<SmartV2Vu0Program>?[] smartV2Vu0Coverers = new List<SmartV2Vu0Program>?[SmartV2Vu0PairCount];
    // The catalog's live state (each pair's entering programs, the published list, the
    // regions) and the emitted routines over it (SmartV2Native).
    private readonly SmartV2CatalogNative* smartV2Vu0Cat = SmartV2Native.NewCatalog(SmartV2Vu0PairCount);
    private SmartV2Native.Routines? smartV2Vu0Ops;

    // The upload region each pair belongs to, and micro memory as it was last seen, so
    // an upload knows which words it really changed. Pinned: the native catalog keeps both.
    private readonly int[] smartV2Vu0RegionOf = System.GC.AllocateArray<int>(SmartV2Vu0PairCount, pinned: true);
    // Pinned: the emitted VIF0 MPG compares an upload against it.
    private readonly uint[] smartV2Vu0Seen = System.GC.AllocateArray<uint>(SmartV2Vu0WordCount, pinned: true);
    internal uint* SmartV2Vu0SeenPointer => (uint*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref smartV2Vu0Seen[0]);
    private int smartV2Vu0NextRegion { get => smartV2Vu0Cat->NextRegion; set => smartV2Vu0Cat->NextRegion = value; }
    // Native so the emitted VIF0 MPG can end the batch as SmartV2Vu0CompleteUpload does.
    internal readonly int* SmartV2Vu0BatchRegionSlot = NewBatchRegionSlot();
    private int smartV2Vu0BatchRegion { get => *SmartV2Vu0BatchRegionSlot; set => *SmartV2Vu0BatchRegionSlot = value; }
    private int smartV2Vu0BatchEnd { get => smartV2Vu0Cat->BatchEnd; set => smartV2Vu0Cat->BatchEnd = value; }
    private readonly bool[] smartV2Vu0StopAt = new bool[SmartV2Vu0PairCount];

    internal int SmartV2Vu0ProgramCount => smartV2Vu0Programs.Count;
    internal long SmartV2Vu0Hits { get => smartV2Vu0Cat->Hits; private set => smartV2Vu0Cat->Hits = value; }

    // The native catalog's routines, built once the unit's row table exists.
    private SmartV2Native.Routines? SmartV2Vu0Ops()
    {
        if (smartV2Vu0Ops != null)
            return smartV2Vu0Ops;
        NativeVu0.SmartV2_IndexEntry* rows = nativeVu0 != null ? nativeVu0.SmartV2_Table : null;
        if (rows == null || nativeVu0!.CodeMem == null)
            return null;
        SmartV2CatalogNative* c = smartV2Vu0Cat;
        c->RegionOf = (int*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref smartV2Vu0RegionOf[0]);
        c->Seen = SmartV2Vu0SeenPointer;
        c->Code = (uint*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref nativeVu0.CodeMem[0]);   // static, pinned
        c->Rows = (byte*)rows;
        c->BatchRegion = SmartV2Vu0BatchRegionSlot;
        c->SmartResume = &nativeVu0.runState->SmartResume;
        c->SmartCarry = &nativeVu0.runState->SmartGateRow;
        smartV2Vu0Ops = SmartV2Native.Build(c, SmartV2Vu0PairCount, vu1: false, "VU0 smartV2 catalog");
        return smartV2Vu0Ops;
    }

    // int EnsureFast(int pair) for emitted callers (0 until the row table exists).
    internal nint SmartV2Vu0EnsureFastEntry => SmartV2Vu0Ops()?.EnsureFastEntry ?? 0;
    internal long SmartV2Vu0Misses { get; private set; }
    internal long SmartV2Vu0Resets { get; private set; }

    // The EE changed this word of micro memory (Vif.EeStoreVuCodeWord) while its upload is
    // still open: every published program holding the pair is withdrawn now. The upload
    // itself completes through CompleteUpload like any MPG, which still sees the word as
    // changed (the seen words move only there).
    internal void SmartV2Vu0WithdrawChanged(uint wordIndex)
    {
        int pair = (int)((wordIndex & (SmartV2Vu0WordCount - 1)) >> 1);
        for (int i = smartV2Vu0Cat->PublishedCount - 1; i >= 0; i--)
        {
            SmartV2Vu0Program program = smartV2Vu0Programs[smartV2Vu0Cat->Published[i]];
            if ((program.PairBits[pair >> 6] & (1UL << (pair & 63))) != 0)
                SmartV2Vu0Unpublish(program);
        }
    }

    // VU0 micro memory over [startWord, startWord + wordCount) was written (an MPG, an SPR
    // transfer, an EE copy loop). The range joins the upload batch it continues, or starts
    // a region of its own; every published program holding a pair whose words changed is
    // withdrawn.
    internal void SmartV2Vu0CompleteUpload(uint startWord, uint wordCount)
    {
        uint[]? code = nativeVu0?.CodeMem;
        if (wordCount == 0 || code == null)
            return;
        SmartV2Native.Routines? ops = SmartV2Vu0Ops();
        if (ops == null || ops.CompleteUpload(startWord, wordCount) == 0)
            return;
        if (wordCount > SmartV2Vu0WordCount)
            wordCount = SmartV2Vu0WordCount;
        int firstWord = (int)(startWord & (SmartV2Vu0WordCount - 1));
        int firstPair = firstWord >> 1;
        int endPair = (firstWord + (int)wordCount + 1) >> 1;      // unwrapped, exclusive

        // The EE gate's touch distances follow the words (an upload that wraps refreshes
        // all of micro memory): the analysis of the new code.
        if (endPair <= SmartV2Vu0PairCount)
            VU0_V2.RefreshTouchDistance(firstPair, endPair);
        else
            VU0_V2.RefreshTouchDistance(0, SmartV2Vu0PairCount);
    }

    // A program is about to start at startPair (MSCAL, MSCALF, MSCNT, VCALLMS, VCALLMSR).
    // The next upload begins a new batch.
    internal void SmartV2Vu0ProgramStart(uint[] code, int startPair)
    {
        smartV2Vu0BatchRegion = -1;
        SmartV2Vu0EnsureEntry(code, startPair);
    }

    // The chain needs an entry at pair (a launch, a jump out of the code it was running,
    // a resume after a savestate). Returns whether the pair has an entry now.
    //   1. A cataloged program giving an entry here whose words are in micro memory
    //      again is published by pointer.
    //   2. A cataloged program of this region holding the pair whose words still match is
    //      published (it brings the region's code back), and gives the entry if it can.
    //   3. Otherwise this pair is compiled: the region's program when nothing published
    //      holds the region's code, an entry stub into it when something does.
    internal bool SmartV2Vu0EnsureEntry(uint[] code, int pair)
    {
        pair &= SmartV2Vu0PairCount - 1;
        NativeVu0.SmartV2_IndexEntry* rows = nativeVu0 != null ? nativeVu0.SmartV2_Table : null;
        if (rows == null)
            return false;
        if (rows[pair].Entry != IntPtr.Zero)
            return true;
        // A republish by pointer (SmartV2Native's EnsureFast); what it leaves is the rest.
        SmartV2Native.Routines? ops = SmartV2Vu0Ops();
        if (ops != null && ops.EnsureFast(pair) != 0)
            return true;

        List<SmartV2Vu0Program>? entering = null;
        SmartV2IdList* enteringIds = smartV2Vu0Cat->ByEntry + pair;
        if (enteringIds->Count != 0)
        {
            entering = new List<SmartV2Vu0Program>(enteringIds->Count);
            for (int c = 0; c < enteringIds->Count; c++)
                entering.Add(smartV2Vu0Programs[enteringIds->Ids[c]]);
            for (int c = entering.Count - 1; c >= 0; c--)
            {
                SmartV2Vu0Program candidate = entering[c];
                if (candidate.Published || !SmartV2Vu0Matches(candidate, code))
                    continue;
                SmartV2Vu0Publish(candidate);
                if (rows[pair].Entry != IntPtr.Zero)
                {
                    SmartV2Vu0Hits++;
                    return true;
                }
            }
        }

        List<SmartV2Vu0Program>? covering = smartV2Vu0Coverers[pair];
        if (covering != null)
        {
            for (int c = covering.Count - 1; c >= 0; c--)
            {
                SmartV2Vu0Program candidate = covering[c];
                if (candidate.Published || !SmartV2Vu0Matches(candidate, code))
                    continue;
                SmartV2Vu0Publish(candidate);
                break;
            }
            if (rows[pair].Entry != IntPtr.Zero)
            {
                SmartV2Vu0Hits++;
                return true;
            }
        }

        // Out of room for one more compile: everything compiled goes, and the range
        // starts over. Nothing runs in it now -- the chain asks from dispatch, with the
        // run's registers flushed, or a program is about to start.
        if (VU0_V2.SmartV2Arena.Free < VU0_V2.SmartV2CompileReserve)
        {
            SmartV2Vu0DropAll();
            SmartV2Vu0Resets++;
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[smartV2 VU0] code range full: every program dropped (reset {SmartV2Vu0Resets})");
        }

        SmartV2Vu0Misses++;
        {
            List<SmartV2Vu0Program>? seen = entering ?? covering;
            int stalePair = -1;
            if (seen != null && seen.Count != 0)
            {
                SmartV2Vu0Program newest = seen[seen.Count - 1];
                for (int k = 0; k < newest.Pairs.Length && stalePair < 0; k++)
                {
                    int p = newest.Pairs[k];
                    if (code[p * 2] != newest.Words[k * 2] || code[p * 2 + 1] != newest.Words[k * 2 + 1])
                        stalePair = p;
                }
            }
            VU0_V2.SmartV2CompileReason = stalePair >= 0
                ? $"{seen!.Count} older version(s) stale, first changed pair 0x{stalePair * 8:X4}"
                : seen != null && seen.Count != 0 ? $"{seen.Count} version(s) held elsewhere" : "first time";
        }
        int region = smartV2Vu0RegionOf[pair];
        bool regionHeld = false;
        for (int q = pair; q >= 0 && smartV2Vu0RegionOf[q] == region && !regionHeld; q--)
            regionHeld = SmartV2Vu0HeldByFull(q);
        for (int q = pair + 1; q < SmartV2Vu0PairCount && smartV2Vu0RegionOf[q] == region && !regionHeld; q++)
            regionHeld = SmartV2Vu0HeldByFull(q);

        bool[]? stopAt = null;
        if (regionHeld)
        {
            stopAt = smartV2Vu0StopAt;
            for (int q = 0; q < SmartV2Vu0PairCount; q++)
                stopAt[q] = rows[q].Entry != IntPtr.Zero;
        }

        VU0_V2.SmartV2Compiled? compiled = VU0_V2.CompileSmartV2Program(pair, smartV2Vu0RegionOf, stopAt);
        if (compiled == null)
            return false;

        int count = 0;
        int entryCount = 0;
        for (int p = 0; p < SmartV2Vu0PairCount; p++)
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
        for (int p = 0; p < SmartV2Vu0PairCount; p++)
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

        SmartV2Vu0Program program = new SmartV2Vu0Program
        {
            Id = smartV2Vu0Programs.Count,
            Full = stopAt == null,
            Pairs = pairs,
            Words = words,
            Entries = entries,
            Compiled = compiled,
            RootPair = pair,
            CompileRegions = (int[])smartV2Vu0RegionOf.Clone(),
            CompileStops = stopAt == null ? null : (bool[])stopAt.Clone(),
            CompileImage = (uint[])code.Clone(),
        };
        SmartV2Vu0Register(program);
        SmartV2Vu0Publish(program);
        return rows[pair].Entry != IntPtr.Zero;
    }

    // A published FULL program holds the pair (the coverers are every full one that does).
    private bool SmartV2Vu0HeldByFull(int pair)
    {
        List<SmartV2Vu0Program>? coverers = smartV2Vu0Coverers[pair];
        if (coverers == null)
            return false;
        for (int k = 0; k < coverers.Count; k++)
            if (coverers[k].Published)
                return true;
        return false;
    }

    // The program's pairs still hold the words it was compiled from.
    private static bool SmartV2Vu0Matches(SmartV2Vu0Program program, uint[] code) =>
        ProgramWordsMatch(program.Runs, program.Words, code);

    // A cataloged program: its native record and entry lists, the coverers it joins.
    private void SmartV2Vu0Register(SmartV2Vu0Program program)
    {
        program.N = SmartV2Native.AddProgram(smartV2Vu0Cat, program.Id, program.Pairs, program.Words, program.Entries,
            program.Runs, program.PairBits, -1, program.Compiled.Image);
        SmartV2Native.SetImage(program.N, program.Compiled.Image, program.Compiled.ImageBytes, program.Compiled.EntryOffset);
        smartV2Vu0Programs.Add(program);
        if (program.Full)
            for (int k = 0; k < program.Pairs.Length; k++)
                (smartV2Vu0Coverers[program.Pairs[k]] ??= new List<SmartV2Vu0Program>(2)).Add(program);
    }

    // Writes the rows of the program's entry pairs and registers it as holding its
    // pairs, so an upload changing any of them withdraws it (SmartV2Native's Publish).
    private void SmartV2Vu0Publish(SmartV2Vu0Program program)
    {
        if (program.Published)
            return;
        SmartV2Vu0Ops()?.Publish(program.Id);
    }

    // The rows it owns cleared, off the published list, a run that left off inside it
    // resuming through dispatch (SmartV2Native's Unpublish).
    private void SmartV2Vu0Unpublish(SmartV2Vu0Program program)
    {
        if (!program.Published)
            return;
        SmartV2Vu0Ops()?.Unpublish(program.Id);
    }

    // Everything published is withdrawn (mode switch, savestate). The catalog stays: a
    // program whose code is in micro memory again comes back by pointer. Micro memory may
    // have been replaced without an upload being seen, so it is taken as it is now, one
    // region, until uploads shape it again.
    internal void SmartV2Vu0Withdraw()
    {
        for (int i = 0; i < smartV2Vu0Programs.Count; i++)
            SmartV2Vu0Unpublish(smartV2Vu0Programs[i]);
        if (nativeVu0 == null)
            return;
        nativeVu0.runState->SmartResume = 0;
        nativeVu0.runState->SmartGateRow = 0;
        uint[]? code = nativeVu0.CodeMem;
        if (code != null)
            Array.Copy(code, smartV2Vu0Seen, SmartV2Vu0WordCount);
        // Micro memory may have been replaced without an upload: every touch distance is
        // taken from it as it is now.
        VU0_V2.RefreshTouchDistance(0, SmartV2Vu0PairCount);
        Array.Clear(smartV2Vu0RegionOf);
        smartV2Vu0BatchRegion = -1;
    }

    // Every program goes and the code range starts over. Only called with nothing running
    // in it; the cached-register map the chain holds points into the range, so it goes too.
    private void SmartV2Vu0DropAll()
    {
        for (int i = 0; i < smartV2Vu0Programs.Count; i++)
            SmartV2Vu0Unpublish(smartV2Vu0Programs[i]);
        smartV2Vu0Programs.Clear();
        SmartV2Native.ClearEntryLists(smartV2Vu0Cat, SmartV2Vu0PairCount);
        Array.Clear(smartV2Vu0Coverers);
        VU0_V2.SmartV2Arena.Reset();
        if (nativeVu0 != null)
        {
            nativeVu0.runState->SmartCacheMap = 0;
            nativeVu0.runState->SmartResume = 0;
            nativeVu0.runState->SmartGateRow = 0;
        }
    }

    // F10 frame capture only: words of micro memory the catalog has not seen written, and
    // whether the published programs (the start pair's above all) still hold their words.
    internal string SmartV2Vu0Audit(uint[] code, int pair)
    {
        pair &= SmartV2Vu0PairCount - 1;
        int unseen = 0;
        int firstUnseen = -1;
        for (int w = 0; w < SmartV2Vu0WordCount; w++)
        {
            if (smartV2Vu0Seen[w] == code[w])
                continue;
            if (firstUnseen < 0)
                firstUnseen = w;
            unseen++;
        }
        int staleTotal = 0;
        for (int i = 0; i < smartV2Vu0Programs.Count; i++)
            if (smartV2Vu0Programs[i].Published && !SmartV2Vu0Matches(smartV2Vu0Programs[i], code))
                staleTotal++;
        NativeVu0.SmartV2_IndexEntry* rows = nativeVu0 != null ? nativeVu0.SmartV2_Table : null;
        string entry = "no entry";
        if (rows != null && rows[pair].Entry != IntPtr.Zero)
        {
            int owner = rows[pair].Owner;
            entry = $"entry owner={owner}";
            if (owner >= 0 && owner < smartV2Vu0Programs.Count)
            {
                SmartV2Vu0Program program = smartV2Vu0Programs[owner];
                int stale = -1;
                for (int k = 0; k < program.Pairs.Length && stale < 0; k++)
                {
                    int p = program.Pairs[k];
                    if (code[p * 2] != program.Words[k * 2] || code[p * 2 + 1] != program.Words[k * 2 + 1])
                        stale = p;
                }
                entry += $" root=0x{program.RootPair * 8:X4} pairs={program.Pairs.Length} full={(program.Full ? 1 : 0)}"
                    + (stale < 0 ? " words match" : $" STALE first=0x{stale * 8:X4}");
            }
        }
        return $"unseenWords={unseen}" + (firstUnseen >= 0 ? $" firstUnseen=0x{firstUnseen * 4:X4}" : "")
            + $" programs={smartV2Vu0Programs.Count} publishedStale={staleTotal} {entry}";
    }

    internal void SmartV2Vu0ResetCatalog()
    {
        SmartV2Vu0Withdraw();
        SmartV2Vu0DropAll();
        // A reset (not a full code range): the compiled programs' pages go back to the OS.
        VU0_V2.SmartV2Arena.Release();
    }
}
