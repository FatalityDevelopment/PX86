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
        internal required VU1_JITx86.SmartV2Compiled Compiled;
        // Immutable compile inputs. State restoration recompiles this image rather
        // than serializing process-local executable addresses.
        internal required int RootPair;
        internal required int[] CompileRegions;
        internal required bool[]? CompileStops;
        internal required uint[] CompileImage;
        internal bool Published;
    }

    private const int SmartV2PairCount = 2048;
    private const int SmartV2WordCount = SmartV2PairCount * 2;

    private readonly List<SmartV2Program> smartV2Programs = new List<SmartV2Program>(64);
    // Every cataloged program giving an entry at the pair.
    private readonly List<SmartV2Program>?[] smartV2ByEntry = new List<SmartV2Program>?[SmartV2PairCount];
    // Every cataloged FULL program holding code at the pair.
    private readonly List<SmartV2Program>?[] smartV2Coverers = new List<SmartV2Program>?[SmartV2PairCount];
    // The published programs holding code at each pair.
    private readonly List<SmartV2Program>?[] smartV2Holders = new List<SmartV2Program>?[SmartV2PairCount];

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
        bool changed = false;
        for (int k = 0; k < (int)wordCount && !changed; k++)
        {
            int w = (firstWord + k) & (SmartV2WordCount - 1);
            changed = smartV2Seen[w] != code[w];
        }
        if (!changed)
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

        for (int k = 0; k < (int)wordCount; k++)
        {
            int w = (firstWord + k) & (SmartV2WordCount - 1);
            uint value = code[w];
            if (smartV2Seen[w] == value)
                continue;
            smartV2Seen[w] = value;
            List<SmartV2Program>? holders = smartV2Holders[w >> 1];
            while (holders != null && holders.Count != 0)
                SmartV2Unpublish(holders[holders.Count - 1]);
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

        // Out of room for one more compile: everything smartV2 compiled goes, and the
        // range starts over. Nothing runs in it now -- the chain asks from dispatch, with
        // the run's registers flushed, or a program is about to start.
        if (VU1_JITx86.SmartV2Arena.Free < VU1_JITx86.SmartV2CompileReserve)
        {
            SmartV2DropAll();
            SmartV2Resets++;
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[smartV2] code range full: every program dropped (reset {SmartV2Resets})");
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

        VU1_JITx86.SmartV2Compiled? compiled = VU1_JITx86.CompileSmartV2Program(pair, smartV2RegionOf, stopAt);
        if (compiled == null)
            return false;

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
            Compiled = compiled,
            RootPair = pair,
            CompileRegions = (int[])smartV2RegionOf.Clone(),
            CompileStops = stopAt == null ? null : (bool[])stopAt.Clone(),
            CompileImage = (uint[])code.Clone(),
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

    private bool SmartV2HeldByFull(int pair)
    {
        List<SmartV2Program>? holders = smartV2Holders[pair];
        if (holders == null)
            return false;
        for (int k = 0; k < holders.Count; k++)
            if (holders[k].Full)
                return true;
        return false;
    }

    // The program's pairs still hold the words it was compiled from.
    private static bool SmartV2Matches(SmartV2Program program, uint[] code)
    {
        int[] pairs = program.Pairs;
        uint[] words = program.Words;
        for (int k = 0; k < pairs.Length; k++)
        {
            int p = pairs[k];
            if (code[p * 2] != words[k * 2] || code[p * 2 + 1] != words[k * 2 + 1])
                return false;
        }
        return true;
    }

    // Writes the rows of the program's entry pairs and registers it as holding its
    // pairs, so an upload changing any of them withdraws it.
    private void SmartV2Publish(SmartV2Program program)
    {
        VU1.SmartV2_IndexEntry* rows = nativeVu != null ? nativeVu.SmartV2_Table : null;
        if (rows == null || program.Published)
            return;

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
        int[] pairs = program.Pairs;
        for (int k = 0; k < pairs.Length; k++)
            (smartV2Holders[pairs[k]] ??= new List<SmartV2Program>(2)).Add(program);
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
        int[] pairs = program.Pairs;
        for (int k = 0; k < pairs.Length; k++)
            smartV2Holders[pairs[k]]?.Remove(program);
        program.Published = false;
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
        Array.Clear(smartV2Holders);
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
