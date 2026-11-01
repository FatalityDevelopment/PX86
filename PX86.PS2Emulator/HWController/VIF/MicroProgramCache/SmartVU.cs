using PX86;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController;

// ============================================================================
//  smartVU program states.
//
//  A state is one whole micro-memory image -- all 16KB of VU1's, all 4KB of
//  VU0's. Any upload that actually changes a word lands the unit in a different
//  state, and the program start that follows (MSCAL, MSCALF, MSCNT, CMSAR1, or
//  VCALLMS/CMSAR0 on VU0) runs inside whatever state is current.
//
//  An upload's result is fully determined by the state it was applied to plus
//  where it went and what it wrote, so every state remembers where each upload
//  it has seen took it. Swapping back to an image already seen is a lookup in
//  that short list plus a compare of the uploaded words -- the rest of the image
//  is equal by construction -- and never a hash or compare of the whole image.
//
//  The whole-image hash is only for the ways into a state that are not an MPG:
//  an SPR transfer into micro memory, a savestate load, the very first program.
//  It is kept current one written word at a time (Vif.WriteVu1CodeWord /
//  WriteVu0CodeWord fold the old and new word in), so resolving one of those is
//  one dictionary read and a single full compare to confirm.
//
//  Each state owns a SmartVU_Cache table: one native entry per pair, zeroed
//  until code for that pair has been compiled under this image. Selecting a
//  state is a store of the VU's SmartVU_Cache pointer -- nothing is copied and
//  nothing is relinked.
// ============================================================================
internal sealed unsafe partial class VifMicroProgramCache
{
    private sealed class SmartVuState
    {
        internal required int Id;
        internal required ulong ImageHash;
        internal required uint[] Snapshot;
        internal required nint Table;
        // VU1 owns one dense [2048 pairs][3096 exact budgets] pointer slab. Every
        // SmartVU_CacheEntry.Requested points at its row in this slab. VU0 leaves it 0.
        internal nint RequestedTable;
        // Next state whose image hashes to the same value -- only walked on a
        // cold resolve.
        internal SmartVuState? NextSameHash;
        internal SmartVuTransition[] Transitions = new SmartVuTransition[4];
        internal int TransitionCount;
    }

    private struct SmartVuTransition
    {
        internal uint StartWord;
        internal uint WordCount;
        internal ulong PayloadHash;
        internal SmartVuState Target;
    }

    private readonly Dictionary<ulong, SmartVuState> smartVuByImageHash = new Dictionary<ulong, SmartVuState>(64);
    private readonly List<SmartVuState> smartVuStates = new List<SmartVuState>(64);
    private SmartVuState? smartVuCurrent;

    // Live hash of the unit's micro memory: XOR over every word of a mix of its
    // index and value, so one changed word updates it with two mixes. Invalid
    // whenever something wrote micro memory without folding the old word out.
    internal ulong smartVuImageHash;
    internal bool smartVuImageHashValid;

    internal int SmartVuStateCount => smartVuStates.Count;
    internal long SmartVuTransitionHits { get; private set; }
    internal long SmartVuTransitionMisses { get; private set; }
    internal long SmartVuColdResolves { get; private set; }

    // A completed upload moves the unit to the state it produced. `code` is the
    // unit's micro memory with the upload already written into it.
    internal void SmartVuCompleteUpload(uint[] code, uint startWord, uint wordCount)
    {
        uint mask = (uint)code.Length - 1u;
        uint start = startWord & mask;
        if (wordCount > (uint)code.Length)
            wordCount = (uint)code.Length;

        // The uploaded range as at most two contiguous runs: micro memory wraps.
        int firstCount = (int)Math.Min(wordCount, (uint)code.Length - start);
        int secondCount = (int)wordCount - firstCount;
        ReadOnlySpan<uint> firstRun = new ReadOnlySpan<uint>(code, (int)start, firstCount);
        ReadOnlySpan<uint> secondRun = new ReadOnlySpan<uint>(code, 0, secondCount);

        ulong payloadHash = FnvOffset;
        for (int i = 0; i < firstRun.Length; i++)
            payloadHash = Mix(payloadHash, firstRun[i]);
        for (int i = 0; i < secondRun.Length; i++)
            payloadHash = Mix(payloadHash, secondRun[i]);

        SmartVuState? from = smartVuCurrent;
        if (from != null)
        {
            for (int t = 0; t < from.TransitionCount; t++)
            {
                SmartVuTransition transition = from.Transitions[t];
                if (transition.StartWord != start || transition.WordCount != wordCount ||
                    transition.PayloadHash != payloadHash)
                    continue;

                // Everything outside the upload already equals the target's image,
                // because the target was produced from this same state by an upload
                // to this same range. Only the uploaded words need confirming.
                SmartVuState target = transition.Target;
                if (firstRun.SequenceEqual(new ReadOnlySpan<uint>(target.Snapshot, (int)start, firstCount)) &&
                    secondRun.SequenceEqual(new ReadOnlySpan<uint>(target.Snapshot, 0, secondCount)))
                {
                    smartVuCurrent = target;
                    SmartVuTransitionHits++;
                    return;
                }
                break;
            }
        }

        SmartVuTransitionMisses++;
        SmartVuState to = SmartVuResolveImage(code);
        smartVuCurrent = to;
        if (from == null)
            return;

        // Remember where this upload took the state it was applied to. A key that
        // is already present failed its confirm above, so it is repointed rather
        // than duplicated.
        for (int t = 0; t < from.TransitionCount; t++)
        {
            ref SmartVuTransition existing = ref from.Transitions[t];
            if (existing.StartWord == start && existing.WordCount == wordCount &&
                existing.PayloadHash == payloadHash)
            {
                existing.Target = to;
                return;
            }
        }
        if (from.TransitionCount == from.Transitions.Length)
            Array.Resize(ref from.Transitions, from.Transitions.Length * 2);
        from.Transitions[from.TransitionCount++] = new SmartVuTransition
        {
            StartWord = start,
            WordCount = wordCount,
            PayloadHash = payloadHash,
            Target = to
        };
    }

    // A program is about to start: returns the SmartVU_Cache table of the image it
    // runs in. The state is already known after any MPG, so this is a field read;
    // only a start after an untracked write resolves the image here.
    internal nint SmartVuProgramStart(uint[] code)
    {
        SmartVuState? current = smartVuCurrent;
        if (current == null)
        {
            current = SmartVuResolveImage(code);
            smartVuCurrent = current;
        }
        return current.Table;
    }


    // Micro memory was written by something that did not fold its old words out of
    // the live hash, or the whole unit was restored. The current state is unknown
    // until the next upload or program start resolves it.
    internal void SmartVuForgetCurrent()
    {
        smartVuCurrent = null;
        smartVuImageHashValid = false;
        // The table the VU holds belongs to an image micro memory no longer is, and
        // so does the code a paused run would resume in.
        if (nativeVu != null)
        {
            nativeVu.SmartVU_Cache = null;
            nativeVu.runState->SmartResume = 0;
            nativeVu.runState->SmartRequestedStallLeft = 0;
        }
        if (nativeVu0 != null)
            nativeVu0.SmartVU_Cache = null;
    }

    internal void SmartVuResetCatalog()
    {
        for (int i = 0; i < smartVuStates.Count; i++)
        {
            nint table = smartVuStates[i].Table;
            if (vifId == 1 && table != 0)
            {
                // One dense requested-budget slab belongs to this exact micro-memory
                // image. The per-pair Requested pointers are only row views into it.
                if (smartVuStates[i].RequestedTable != 0)
                    NativeMemory.Free((void*)smartVuStates[i].RequestedTable);
                PX86.PS2Emulator.VU.VU1.VU1_JITx86.ForgetSmartBudgetPlans(table);
            }
            NativeMemory.Free((void*)table);
        }
        smartVuStates.Clear();
        smartVuByImageHash.Clear();
        smartVuCurrent = null;
        smartVuImageHashValid = false;
        if (nativeVu != null)
        {
            nativeVu.SmartVU_Cache = null;
            nativeVu.runState->SmartResume = 0;
            nativeVu.runState->SmartRequestedStallLeft = 0;
        }
        if (nativeVu0 != null)
            nativeVu0.SmartVU_Cache = null;
    }

    // The cold path: find the state whose image equals micro memory right now, or
    // create it. One dictionary read on the live hash and one full compare.
    private SmartVuState SmartVuResolveImage(uint[] code)
    {
        SmartVuColdResolves++;

        if (!smartVuImageHashValid)
        {
            ulong hash = 0;
            for (int i = 0; i < code.Length; i++)
            {
                ulong k = (((ulong)(uint)i << 32) | code[i]) + 0x9E3779B97F4A7C15UL;
                k = (k ^ (k >> 30)) * 0xBF58476D1CE4E5B9UL;
                k = (k ^ (k >> 27)) * 0x94D049BB133111EBUL;
                hash ^= k ^ (k >> 31);
            }
            smartVuImageHash = hash;
            smartVuImageHashValid = true;
        }

        SmartVuState? head = smartVuByImageHash.GetValueOrDefault(smartVuImageHash);
        for (SmartVuState? state = head; state != null; state = state.NextSameHash)
        {
            if (new ReadOnlySpan<uint>(code).SequenceEqual(state.Snapshot))
                return state;
        }

        int pairCount = code.Length / 2;
        nuint entrySize = vifId == 1
            ? (nuint)sizeof(PX86.PS2Emulator.VU.VU1.VU1.SmartVU_CacheEntry)
            : (nuint)sizeof(nint);
        nint table = (nint)NativeMemory.AllocZeroed((nuint)pairCount, entrySize);
        nint requestedTable = 0;
        if (vifId == 1)
        {
            int requestedCount = PX86.PS2Emulator.VU.VU1.VU1_JITx86.SmartRequestedSlotCount;
            requestedTable = (nint)NativeMemory.AllocZeroed(
                (nuint)pairCount * (nuint)requestedCount, (nuint)sizeof(nint));
            var entries = (PX86.PS2Emulator.VU.VU1.VU1.SmartVU_CacheEntry*)table;
            nint* requested = (nint*)requestedTable;
            for (int p = 0; p < pairCount; p++)
                entries[p].Requested = (nint)(requested + p * requestedCount);
        }

        SmartVuState created = new SmartVuState
        {
            Id = smartVuStates.Count,
            ImageHash = smartVuImageHash,
            Snapshot = (uint[])code.Clone(),
            Table = table,
            RequestedTable = requestedTable,
            NextSameHash = head
        };
        smartVuByImageHash[smartVuImageHash] = created;
        smartVuStates.Add(created);

        ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
            $"[smartVU{vifId}] image state #{created.Id} (hash {created.ImageHash:X16}) -- " +
            $"states={smartVuStates.Count} transitions hit={SmartVuTransitionHits} miss={SmartVuTransitionMisses} cold={SmartVuColdResolves}");
        return created;
    }
}
