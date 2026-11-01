using PX86;
using System;
using System.IO;
using PX86.PS2Emulator.VU.VU0;
using PX86.PS2Emulator.VU.VU1;

namespace PX86.PS2Emulator.HWController;

internal sealed unsafe partial class VifMicroProgramCache
{
    private sealed class SavedSmartImage
    {
        internal ulong Hash;
        internal uint[] Words = Array.Empty<uint>();
        internal SavedSmartTransition[] Transitions = Array.Empty<SavedSmartTransition>();
        internal bool[] Entries = Array.Empty<bool>();
        internal int[] MaxCycles = Array.Empty<int>();
        internal int[] Modes = Array.Empty<int>();
        internal int[][] Requested = Array.Empty<int[]>();
    }

    private struct SavedSmartTransition
    {
        internal uint Start;
        internal uint Count;
        internal ulong Hash;
        internal int Target;
    }

    internal byte[] DumpSmartVuState()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(1);
        writer.Write(smartVuStates.Count);
        writer.Write(smartVuCurrent?.Id ?? -1);
        writer.Write(smartVuImageHash);
        writer.Write(smartVuImageHashValid);

        int pairs = vifId == 0 ? 512 : 2048;
        for (int s = 0; s < smartVuStates.Count; s++)
        {
            SmartVuState state = smartVuStates[s];
            writer.Write(state.ImageHash);
            StateWriteUints(writer, state.Snapshot);
            writer.Write(state.TransitionCount);
            for (int t = 0; t < state.TransitionCount; t++)
            {
                SmartVuTransition x = state.Transitions[t];
                writer.Write(x.StartWord);
                writer.Write(x.WordCount);
                writer.Write(x.PayloadHash);
                writer.Write(x.Target.Id);
            }

            if (vifId != 1) continue;
            var table = (VU1.SmartVU_CacheEntry*)state.Table;
            int budgetSlots = VU1_JITx86.SmartRequestedSlotCount;
            for (int p = 0; p < pairs; p++)
            {
                ref VU1.SmartVU_CacheEntry entry = ref table[p];
                writer.Write(entry.Entry != IntPtr.Zero);
                writer.Write(entry.MaxCycle);
                writer.Write(entry.RequestedMode);
                long countPosition = stream.Position;
                writer.Write(0);
                int saved = 0;
                if (entry.Requested != IntPtr.Zero)
                {
                    IntPtr* slots = (IntPtr*)entry.Requested;
                    for (int budget = 1; budget < budgetSlots; budget++)
                    {
                        if (slots[budget] == IntPtr.Zero) continue;
                        writer.Write(budget);
                        saved++;
                    }
                }
                long end = stream.Position;
                stream.Position = countPosition;
                writer.Write(saved);
                stream.Position = end;
            }
        }
        return stream.ToArray();
    }

    internal void LoadSmartVuState(byte[] data)
    {
        using var stream = new MemoryStream(data, false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadInt32() != 1) throw new InvalidDataException("Unsupported smartVU state.");
        int count = reader.ReadInt32();
        if (count < 0 || count > 4096) throw new InvalidDataException("Invalid smartVU image count.");
        int currentId = reader.ReadInt32();
        if (currentId < -1 || currentId >= count) throw new InvalidDataException("Invalid smartVU current image.");
        ulong imageHash = reader.ReadUInt64();
        bool hashValid = reader.ReadBoolean();
        int pairs = vifId == 0 ? 512 : 2048;
        int words = pairs * 2;

        SavedSmartImage[] images = new SavedSmartImage[count];
        for (int s = 0; s < count; s++)
        {
            SavedSmartImage saved = new SavedSmartImage();
            saved.Hash = reader.ReadUInt64();
            saved.Words = StateReadUints(reader, words);
            if (saved.Words.Length != words) throw new InvalidDataException("Invalid smartVU image length.");
            int transitions = reader.ReadInt32();
            if (transitions < 0 || transitions > 65536) throw new InvalidDataException("Invalid smartVU transition count.");
            saved.Transitions = new SavedSmartTransition[transitions];
            for (int t = 0; t < transitions; t++)
            {
                SavedSmartTransition transition = new SavedSmartTransition
                {
                    Start = reader.ReadUInt32(), Count = reader.ReadUInt32(),
                    Hash = reader.ReadUInt64(), Target = reader.ReadInt32()
                };
                if ((uint)transition.Target >= count || transition.Count > words)
                    throw new InvalidDataException("Invalid smartVU transition.");
                saved.Transitions[t] = transition;
            }

            if (vifId == 1)
            {
                saved.Entries = new bool[pairs];
                saved.MaxCycles = new int[pairs];
                saved.Modes = new int[pairs];
                saved.Requested = new int[pairs][];
                for (int p = 0; p < pairs; p++)
                {
                    saved.Entries[p] = reader.ReadBoolean();
                    saved.MaxCycles[p] = reader.ReadInt32();
                    saved.Modes[p] = reader.ReadInt32();
                    int requestCount = reader.ReadInt32();
                    if (requestCount < 0 || requestCount >= VU1_JITx86.SmartRequestedSlotCount)
                        throw new InvalidDataException("Invalid smartVU budget count.");
                    int[] requests = new int[requestCount];
                    for (int r = 0; r < requestCount; r++)
                    {
                        requests[r] = reader.ReadInt32();
                        if (requests[r] <= 0 || requests[r] >= VU1_JITx86.SmartRequestedSlotCount)
                            throw new InvalidDataException("Invalid smartVU requested budget.");
                    }
                    saved.Requested[p] = requests;
                }
            }
            images[s] = saved;
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected smartVU state tail.");

        uint[]? code = vifId == 0 ? nativeVu0?.CodeMem : nativeVu?.CodeMem;
        if (code == null) return;
        uint[] live = (uint[])code.Clone();
        int requestedStallLeft = nativeVu != null ? nativeVu.runState->SmartRequestedStallLeft : 0;
        SmartVuResetCatalog();
        try
        {
            // Resolve each serialized image to a fresh native cache table. The
            // pointers from the original process are never reused.
            for (int s = 0; s < images.Length; s++)
            {
                SmartVuState state = SmartVuResolveImage(images[s].Words);
                if (state.Id != s || state.ImageHash != images[s].Hash)
                    throw new InvalidDataException("Invalid smartVU image catalog.");
                smartVuImageHashValid = false;
            }
            for (int s = 0; s < images.Length; s++)
            {
                SmartVuState state = smartVuStates[s];
                foreach (SavedSmartTransition x in images[s].Transitions)
                {
                    if (state.TransitionCount == state.Transitions.Length)
                        Array.Resize(ref state.Transitions, state.Transitions.Length * 2);
                    state.Transitions[state.TransitionCount++] = new SmartVuTransition
                    {
                        StartWord = x.Start, WordCount = x.Count,
                        PayloadHash = x.Hash, Target = smartVuStates[x.Target]
                    };
                }
                if (vifId != 1) continue;

                Array.Copy(state.Snapshot, code, code.Length);
                var table = (VU1.SmartVU_CacheEntry*)state.Table;
                SavedSmartImage saved = images[s];
                for (int p = 0; p < pairs; p++)
                {
                    if (saved.Entries[p]) VU1_JITx86.CompileSmartProgram(table, p);
                    foreach (int budget in saved.Requested[p])
                        VU1_JITx86.CompileSmartRequested(table, p, budget);
                    if (saved.MaxCycles[p] > 0 && table[p].MaxPtr == IntPtr.Zero)
                        VU1_JITx86.CompileSmartRequested(table, p, saved.MaxCycles[p]);
                    table[p].RequestedMode = saved.Modes[p];
                }
            }
        }
        finally { Array.Copy(live, code, code.Length); }

        smartVuCurrent = currentId < 0 ? null : smartVuStates[currentId];
        smartVuImageHash = imageHash;
        smartVuImageHashValid = hashValid;
        if (nativeVu != null)
        {
            nativeVu.SmartVU_Cache = smartVuCurrent == null ? null : (VU1.SmartVU_CacheEntry*)smartVuCurrent.Table;
            nativeVu.runState->SmartRequestedStallLeft = requestedStallLeft;
        }
        if (nativeVu0 != null)
            nativeVu0.SmartVU_Cache = smartVuCurrent == null ? null : (VU0.SmartVU_CacheEntry*)smartVuCurrent.Table;
    }
}
