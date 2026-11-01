using PX86;
using PX86.PS2Emulator.VU.VU0;
using NativeVu0 = PX86.PS2Emulator.VU.VU0.VU0;

namespace PX86.PS2Emulator.HWController;

// The VU0 half of the microprogram catalog. Identity, hashing and the upload
// bookkeeping are shared with VU1 in MicroProgramCache.cs; only the native
// publishing is per-VU, because the compiled pairs and their block pointers
// belong to one core's icache.
internal sealed partial class VifMicroProgramCache
{
    // A compiled microprogram: the cycle-dependent icache entries for its pairs,
    // each already carrying the address of its native block, plus where they belong
    // in micro memory. Selecting this program again is a copy of these entries into
    // the VU's live icache -- the next inter-pair jump reads the new pointers, so no
    // code is recompiled and nothing is patched.
    private sealed class NativeProgramVu0
    {
        internal required int[] PairIndices;
        internal required NativeVu0.VU_CD_ICacheEntry[] Pairs;
        internal CacheRange[] Ranges = Array.Empty<CacheRange>();

        // Everything this program reaches that it does not own. A straight-line link
        // out of the program is a cached block address and has to be re-resolved; a
        // branch out of it is read live by the chain and only needs to exist. Both
        // are recorded when the program is compiled, because the pairs they land on
        // belong to whatever upload happens to be resident there at the time.
        internal VU0_JITx86.ExternalLink[] ExternalLinks = Array.Empty<VU0_JITx86.ExternalLink>();
        internal int[] ExternalBranchTargets = Array.Empty<int>();
        internal bool ReportedMissingTarget;
    }

    private readonly NativeVu0? nativeVu0;
    private NativeProgramVu0? residentProgramVu0;
    internal int NativeProgramVu0Compilations { get; private set; }
    internal int NativeProgramVu0Swaps { get; private set; }

    private void PublishNativeVu0(Entry entry)
    {
        if (!Vif.instance.vu0CdChainMode || nativeVu0 == null || !VU0_JITx86.Initialized)
            return;
        // MPG uploads whole pairs; a half-written one is never published.
        if ((touchedCount & 1) != 0)
            return;

        int pairCount = touchedCount / 2;
        for (int i = 0; i < pairCount; i++)
            if ((touchedIndices[i * 2] & 1) != 0 || touchedIndices[i * 2 + 1] != touchedIndices[i * 2] + 1)
                return;

        NativeProgramVu0? program = null;
        if (entry.NativeProgramsVu0 != null)
        {
            for (int candidate = 0; candidate < entry.NativeProgramsVu0.Count; candidate++)
            {
                NativeProgramVu0 existing = entry.NativeProgramsVu0[candidate];
                bool samePlacement = existing.PairIndices.Length == pairCount;
                for (int i = 0; samePlacement && i < pairCount; i++)
                    samePlacement = existing.PairIndices[i] == touchedIndices[i * 2] / 2;
                if (samePlacement) { program = existing; break; }
            }
        }

        if (program == null)
        {
            long compileStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            program = new NativeProgramVu0
            {
                PairIndices = new int[pairCount],
                Pairs = new NativeVu0.VU_CD_ICacheEntry[pairCount]
            };
            for (int i = 0; i < pairCount; i++)
                program.PairIndices[i] = touchedIndices[i * 2] / 2;

            // Most programs never read MAC/STATUS, and producing them is the most
            // expensive thing a pair does, so the whole program is analysed once here
            // and each pair is told whether it has to.
            bool[] needsMacStatus = new bool[pairCount];
            VU0_JITx86.AnalyzeProgramFlagNeeds(program.PairIndices, pairCount, needsMacStatus);

            // The RAW interlock is the most expensive thing left in a pair. Resolve it
            // here for the straight-line case; the emitted guard falls back to the scan
            // for any other way in.
            int[] linearStalls = new int[pairCount];
            VU0_JITx86.AnalyzeProgramStalls(program.PairIndices, pairCount, linearStalls);

            List<int> branchTargets = new List<int>(4);
            for (int i = 0; i < pairCount; i++)
            {
                int pairIndex = program.PairIndices[i];
                VU0_JITx86.CompilePair(pairIndex, ref program.Pairs[i], out int branchTarget,
                    needsMacStatus[i], linearStalls[i]);
                if (branchTarget >= 0)
                    branchTargets.Add(branchTarget);
            }
            program.ExternalLinks = VU0_JITx86.LinkProgram(program.Pairs, program.PairIndices);

            // A branch that stays inside the program always lands on a pair this
            // upload just compiled; only the ones that leave it are worth keeping.
            List<int> external = new List<int>(2);
            for (int i = 0; i < branchTargets.Count; i++)
            {
                int target = branchTargets[i];
                if (external.Contains(target))
                    continue;
                bool inside = false;
                for (int j = 0; j < pairCount && !inside; j++)
                    inside = program.PairIndices[j] == target;
                if (!inside)
                    external.Add(target);
            }
            program.ExternalBranchTargets = external.ToArray();

            // Contiguous runs copy as one block on every later selection.
            List<CacheRange> ranges = new List<CacheRange>(2);
            for (int first = 0; first < pairCount;)
            {
                int end = first + 1;
                while (end < pairCount && program.PairIndices[end] == program.PairIndices[end - 1] + 1) end++;
                ranges.Add(new CacheRange(first, program.PairIndices[first], end - first));
                first = end;
            }
            program.Ranges = ranges.ToArray();

            (entry.NativeProgramsVu0 ??= new List<NativeProgramVu0>()).Add(program);
            NativeProgramVu0Compilations++;
            // Every compile says so, as smartV2's do: a silent one is indistinguishable
            // from any other stall.
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[CDI VU0] compiled upload: {pairCount} pairs " +
                $"({System.Diagnostics.Stopwatch.GetElapsedTime(compileStarted).TotalMilliseconds:F1} ms)");
            // One upload, one chunk in the trace.
            VU0_JITx86.FlushTrace();
        }
        else
        {
            NativeProgramVu0Swaps++;
        }

        // Only the uploaded range is replaced: other resident programs keep their
        // own compiled pairs, and an inbound native jump sees the new pointers.
        for (int i = 0; i < program.Ranges.Length; i++)
        {
            CacheRange range = program.Ranges[i];
            Array.Copy(program.Pairs, range.Source, nativeVu0.VU_CD_ICache, range.Destination, range.Count);
            // Whatever pair sits in front of the range now has a new successor. Its
            // own block is untouched, so nothing but that one cached pointer moves.
            VU0_JITx86.RelinkPredecessor(range.Destination);
        }

        // The copy just put this program's compile-time view of the outside world
        // back into the icache. Re-resolve it against what is actually published.
        VU0_JITx86.RelinkExternal(program.Pairs, program.PairIndices, program.ExternalLinks);
        residentProgramVu0 = program;
    }

    // Called as a microprogram is about to start (MSCAL, MSCALF, MSCNT or a CMSAR1
    // from VU0). Everything the resident program reaches outside itself is settled
    // here, once, before the chain can follow a pointer an upload has since replaced.
    internal void PrepareProgramStartVu0()
    {
        if (!Vif.instance.vu0CdChainMode || nativeVu0 == null || !VU0_JITx86.Initialized)
            return;

        NativeProgramVu0? program = residentProgramVu0;
        if (program == null)
            return;

        VU0_JITx86.RelinkExternal(program.Pairs, program.PairIndices, program.ExternalLinks);

        // A branch leaving the program lands on whatever is published for that pair.
        // Nothing has to be written for it -- the chain reads it live -- but if there
        // is no block there the program silently stops the moment it branches, which
        // is worth one line the first time it is seen.
        if (program.ReportedMissingTarget)
            return;
        for (int i = 0; i < program.ExternalBranchTargets.Length; i++)
        {
            int target = program.ExternalBranchTargets[i];
            if (VU0_JITx86.IsPublished(target))
                continue;
            program.ReportedMissingTarget = true;
            ConsoleOutput.PrintLine(ConsoleColor.Red,
                $"[VIF{vifId}] VU0 program branches to pair 0x{target * 8:X4}, which no upload has published");
            return;
        }
    }

    // A word landing in micro memory retires the pair it belongs to until the
    // upload completes and the catalog publishes a compiled replacement.
    internal void WithdrawPairVu0(int pairIndex)
    {
        if (!Vif.instance.vu0CdChainMode || nativeVu0 == null || !VU0_JITx86.Initialized)
            return;
        if ((uint)pairIndex >= (uint)nativeVu0.VU_CD_ICache.Length)
            return;
        VU0_JITx86.InvalidatePair(pairIndex);
        if (residentProgramVu0 != null)
            for (int i = 0; i < residentProgramVu0.PairIndices.Length; i++)
                if (residentProgramVu0.PairIndices[i] == pairIndex) { residentProgramVu0 = null; break; }
    }

    // Core selection: every block currently published belongs to whatever program
    // was resident before, so they are dropped. Each pair compiles again the first
    // time the chain reaches it -- the chain never interprets a pair it is missing.
    internal void DiscardResidentVu0(NativeVu0 vu)
    {
        if (!Vif.instance.vu0CdChainMode || nativeVu0 == null ||
            !ReferenceEquals(vu, nativeVu0) || !VU0_JITx86.Initialized)
            return;
        for (int pairIndex = 0; pairIndex < vu.VU_CD_ICache.Length; pairIndex++)
            VU0_JITx86.InvalidatePair(pairIndex);
        residentProgramVu0 = null;
    }

}
