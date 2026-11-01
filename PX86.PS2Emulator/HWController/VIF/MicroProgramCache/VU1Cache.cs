using PX86;
using PX86.PS2Emulator.VU.VU1;
using NativeVu = PX86.PS2Emulator.VU.VU1.VU1;

namespace PX86.PS2Emulator.HWController;

internal sealed partial class VifMicroProgramCache
{
    // A compiled microprogram: the cycle-dependent icache entries for its pairs,
    // each already carrying the address of its native block, plus where they belong
    // in micro memory. Selecting this program again is a copy of these entries into
    // the VU's live icache -- the next inter-pair jump reads the new pointers, so no
    // code is recompiled and nothing is patched.
    private sealed class NativeProgram
    {
        internal required int[] PairIndices;
        internal required NativeVu.VU_CD_ICacheEntry[] Pairs;
        internal CacheRange[] Ranges = Array.Empty<CacheRange>();

        // Everything this program reaches that it does not own. A straight-line link
        // out of the program is a cached block address and has to be re-resolved; a
        // branch out of it is read live by the chain and only needs to exist. Both
        // are recorded when the program is compiled, because the pairs they land on
        // belong to whatever upload happens to be resident there at the time.
        internal VU1_JITx86.ExternalLink[] ExternalLinks = Array.Empty<VU1_JITx86.ExternalLink>();
        internal int[] ExternalBranchTargets = Array.Empty<int>();
        internal bool ReportedMissingTarget;
    }


    private readonly NativeVu? nativeVu;
    private NativeProgram? residentProgram;
    internal int NativeProgramCompilations { get; private set; }
    internal int NativeProgramSwaps { get; private set; }

    private void PublishNative(Entry entry)
    {
        if (!Vif.instance.vu1CdMode || nativeVu == null || !VU1_JITx86.Initialized)
            return;
        // MPG uploads whole pairs; a half-written one is never published.
        if ((touchedCount & 1) != 0)
            return;

        int pairCount = touchedCount / 2;
        for (int i = 0; i < pairCount; i++)
            if ((touchedIndices[i * 2] & 1) != 0 || touchedIndices[i * 2 + 1] != touchedIndices[i * 2] + 1)
                return;

        NativeProgram? program = null;
        if (entry.NativePrograms != null)
        {
            for (int candidate = 0; candidate < entry.NativePrograms.Count; candidate++)
            {
                NativeProgram existing = entry.NativePrograms[candidate];
                bool samePlacement = existing.PairIndices.Length == pairCount;
                for (int i = 0; samePlacement && i < pairCount; i++)
                    samePlacement = existing.PairIndices[i] == touchedIndices[i * 2] / 2;
                if (samePlacement) { program = existing; break; }
            }
        }

        if (program == null)
        {
            long compileStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            program = new NativeProgram
            {
                PairIndices = new int[pairCount],
                Pairs = new NativeVu.VU_CD_ICacheEntry[pairCount]
            };
            for (int i = 0; i < pairCount; i++)
                program.PairIndices[i] = touchedIndices[i * 2] / 2;

            // Most programs never read MAC/STATUS, and producing them is the most
            // expensive thing a pair does, so the whole program is analysed once here
            // and each pair is told whether it has to.
            bool[] needsMacStatus = new bool[pairCount];
            VU1_JITx86.AnalyzeProgramFlagNeeds(program.PairIndices, pairCount, needsMacStatus);

            // The RAW interlock is the most expensive thing left in a pair. Resolve it
            // here for the straight-line case; the emitted guard falls back to the scan
            // for any other way in.
            int[] linearStalls = new int[pairCount];
            VU1_JITx86.AnalyzeProgramStalls(program.PairIndices, pairCount, linearStalls);

            List<int> branchTargets = new List<int>(4);
            for (int i = 0; i < pairCount; i++)
            {
                int pairIndex = program.PairIndices[i];
                VU1_JITx86.CompilePair(pairIndex, ref program.Pairs[i], out int branchTarget,
                    needsMacStatus[i], linearStalls[i]);
                if (branchTarget >= 0)
                    branchTargets.Add(branchTarget);
            }
            program.ExternalLinks = VU1_JITx86.LinkProgram(program.Pairs, program.PairIndices);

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

            (entry.NativePrograms ??= new List<NativeProgram>()).Add(program);
            NativeProgramCompilations++;
            // Every compile says so, as smartV2's do: a silent one is indistinguishable
            // from any other stall.
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[CDI VU1] compiled upload: {pairCount} pairs " +
                $"({System.Diagnostics.Stopwatch.GetElapsedTime(compileStarted).TotalMilliseconds:F1} ms)");
            // One upload, one chunk in the trace.
            VU1_JITx86.FlushTrace();
        }
        else
        {
            NativeProgramSwaps++;
        }

        // Only the uploaded range is replaced: other resident programs keep their
        // own compiled pairs, and an inbound native jump sees the new pointers.
        for (int i = 0; i < program.Ranges.Length; i++)
        {
            CacheRange range = program.Ranges[i];
            Array.Copy(program.Pairs, range.Source, nativeVu.VU_CD_ICache, range.Destination, range.Count);
            // Whatever pair sits in front of the range now has a new successor. Its
            // own block is untouched, so nothing but that one cached pointer moves.
            VU1_JITx86.RelinkPredecessor(range.Destination);
        }

        // The copy just put this program's compile-time view of the outside world
        // back into the icache. Re-resolve it against what is actually published.
        VU1_JITx86.RelinkExternal(program.Pairs, program.PairIndices, program.ExternalLinks);
        residentProgram = program;
    }

    // Called as a microprogram is about to start (MSCAL, MSCALF, MSCNT or a CMSAR1
    // from VU0). Everything the resident program reaches outside itself is settled
    // here, once, before the chain can follow a pointer an upload has since replaced.
    internal void PrepareProgramStart()
    {
        if (!Vif.instance.vu1CdMode || nativeVu == null || !VU1_JITx86.Initialized)
            return;

        NativeProgram? program = residentProgram;
        if (program == null)
            return;

        VU1_JITx86.RelinkExternal(program.Pairs, program.PairIndices, program.ExternalLinks);

        // A branch leaving the program lands on whatever is published for that pair.
        // Nothing has to be written for it -- the chain reads it live -- but if there
        // is no block there the program silently stops the moment it branches, which
        // is worth one line the first time it is seen.
        if (program.ReportedMissingTarget)
            return;
        for (int i = 0; i < program.ExternalBranchTargets.Length; i++)
        {
            int target = program.ExternalBranchTargets[i];
            if (VU1_JITx86.IsPublished(target))
                continue;
            program.ReportedMissingTarget = true;
            ConsoleOutput.PrintLine(ConsoleColor.Red,
                $"[VIF{vifId}] VU1 program branches to pair 0x{target * 8:X4}, which no upload has published");
            return;
        }
    }

    // A word landing in micro memory retires the pair it belongs to until the
    // upload completes and the catalog publishes a compiled replacement.
    internal void WithdrawPair(int pairIndex)
    {
        if (!Vif.instance.vu1CdMode || nativeVu == null || !VU1_JITx86.Initialized)
            return;
        if ((uint)pairIndex >= (uint)nativeVu.VU_CD_ICache.Length)
            return;
        VU1_JITx86.InvalidatePair(pairIndex);
        if (residentProgram != null)
            for (int i = 0; i < residentProgram.PairIndices.Length; i++)
                if (residentProgram.PairIndices[i] == pairIndex) { residentProgram = null; break; }
    }

    // Drop stale CDI entries before the mode-switch caller publishes the current
    // micro-memory image. Missing entries stop the chain; they never compile on entry.
    internal void DiscardResident(NativeVu vu)
    {
        if (!Vif.instance.vu1CdMode || nativeVu == null ||
            !ReferenceEquals(vu, nativeVu) || !VU1_JITx86.Initialized)
            return;
        for (int pairIndex = 0; pairIndex < vu.VU_CD_ICache.Length; pairIndex++)
            VU1_JITx86.InvalidatePair(pairIndex);
        residentProgram = null;
    }

}
