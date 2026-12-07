using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using PX86.PS2Emulator.VU.VU0;
using PX86.PS2Emulator.VU.VU1;

namespace PX86.PS2Emulator.HWController;

// Only logical program descriptors are saved. Executable allocations and entry
// addresses are rebuilt against each program's original micro-memory image.
internal sealed unsafe partial class VifMicroProgramCache
{
    private sealed class SavedV2Program
    {
        internal bool Full;
        internal bool Published;
        internal int Root;
        internal int[] Pairs = Array.Empty<int>();
        internal uint[] Words = Array.Empty<uint>();
        internal int[] Entries = Array.Empty<int>();
        internal int[] Regions = Array.Empty<int>();
        internal bool[]? Stops;
        internal uint[] Image = Array.Empty<uint>();
    }

    private static void StateWriteInts(BinaryWriter writer, int[] values)
    {
        writer.Write(values.Length);
        for (int i = 0; i < values.Length; i++) writer.Write(values[i]);
    }

    private static void StateWriteUints(BinaryWriter writer, uint[] values)
    {
        writer.Write(values.Length);
        for (int i = 0; i < values.Length; i++) writer.Write(values[i]);
    }

    private static void StateWriteBools(BinaryWriter writer, bool[]? values)
    {
        writer.Write(values != null);
        if (values == null) return;
        writer.Write(values.Length);
        for (int i = 0; i < values.Length; i++) writer.Write(values[i]);
    }

    private static int[] StateReadInts(BinaryReader reader, int max)
    {
        int size = reader.ReadInt32();
        if (size < 0 || size > max) throw new InvalidDataException("Invalid VU program index array size.");
        int[] result = new int[size];
        for (int i = 0; i < size; i++) result[i] = reader.ReadInt32();
        return result;
    }

    private static uint[] StateReadUints(BinaryReader reader, int max)
    {
        int size = reader.ReadInt32();
        if (size < 0 || size > max) throw new InvalidDataException("Invalid VU program word array size.");
        uint[] result = new uint[size];
        for (int i = 0; i < size; i++) result[i] = reader.ReadUInt32();
        return result;
    }

    private static bool[]? StateReadBools(BinaryReader reader, int max)
    {
        if (!reader.ReadBoolean()) return null;
        int size = reader.ReadInt32();
        if (size < 0 || size > max) throw new InvalidDataException("Invalid VU program stop-mask size.");
        bool[] result = new bool[size];
        for (int i = 0; i < size; i++) result[i] = reader.ReadBoolean();
        return result;
    }

    private static void StateWriteProgram(BinaryWriter writer, bool full, bool published,
        int root, int[] pairs, uint[] words, int[] entries, int[] regions,
        bool[]? stops, uint[] image)
    {
        writer.Write(full);
        writer.Write(published);
        writer.Write(root);
        StateWriteInts(writer, pairs);
        StateWriteUints(writer, words);
        StateWriteInts(writer, entries);
        StateWriteInts(writer, regions);
        StateWriteBools(writer, stops);
        StateWriteUints(writer, image);
    }

    private static SavedV2Program StateReadProgram(BinaryReader reader, int pairCount)
    {
        SavedV2Program saved = new SavedV2Program
        {
            Full = reader.ReadBoolean(),
            Published = reader.ReadBoolean(),
            Root = reader.ReadInt32(),
            Pairs = StateReadInts(reader, pairCount),
            Words = StateReadUints(reader, pairCount * 2),
            Entries = StateReadInts(reader, pairCount),
            Regions = StateReadInts(reader, pairCount),
            Stops = StateReadBools(reader, pairCount),
            Image = StateReadUints(reader, pairCount * 2)
        };
        if ((uint)saved.Root >= pairCount || saved.Words.Length != saved.Pairs.Length * 2 ||
            saved.Regions.Length != pairCount || saved.Image.Length != pairCount * 2 ||
            (saved.Stops != null && saved.Stops.Length != pairCount) || saved.Full != (saved.Stops == null))
            throw new InvalidDataException("Invalid saved smartV2 program descriptor.");
        for (int i = 0; i < saved.Pairs.Length; i++)
            if ((uint)saved.Pairs[i] >= pairCount) throw new InvalidDataException("Invalid saved smartV2 pair.");
        for (int i = 0; i < saved.Entries.Length; i++)
            if ((uint)saved.Entries[i] >= pairCount) throw new InvalidDataException("Invalid saved smartV2 entry.");
        return saved;
    }

    private static bool StateMatchesCompiled(bool[] inProgram, int[] entryOffsets,
        int[] pairs, int[] entries)
    {
        int pi = 0, ei = 0;
        for (int i = 0; i < inProgram.Length; i++)
        {
            if (inProgram[i] && (pi >= pairs.Length || pairs[pi++] != i)) return false;
            if (entryOffsets[i] >= 0 && (ei >= entries.Length || entries[ei++] != i)) return false;
        }
        return pi == pairs.Length && ei == entries.Length;
    }

    // A state holds only the programs published when it was saved -- the code in micro
    // memory then, which the rows point into. The rest of the catalog is a cache, not
    // machine state: after a load it is compiled again on demand, as after a range reset.
    // A state saved with the whole catalog still loads; its unpublished programs are
    // skipped. Writes the published ones and returns each program's saved index (-1 for
    // one not written), so the rows' owners can be written in the same numbering.
    private static int[] StateWritePublished(BinaryWriter writer, int count, Func<int, bool> published,
        Action<int> write)
    {
        int[] savedIndex = new int[count];
        int written = 0;
        for (int i = 0; i < count; i++)
            savedIndex[i] = published(i) ? written++ : -1;
        writer.Write(written);
        for (int i = 0; i < count; i++)
            if (savedIndex[i] >= 0)
                write(i);
        return savedIndex;
    }

    private static int StateOwner(int[] savedIndex, int owner) =>
        (uint)owner < (uint)savedIndex.Length ? savedIndex[owner] : -1;

    // Version 2: each VU1 program is saved as its master's compile inputs and how far from
    // the master's base it sits (version 1 saved every program at delta 0).
    internal byte[] DumpSmartV2State()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(2);
        writer.Write(smartV2NextRegion);
        writer.Write(smartV2BatchRegion);
        writer.Write(smartV2BatchEnd);
        StateWriteInts(writer, smartV2RegionOf);
        StateWriteUints(writer, smartV2Seen);
        int[] savedIndex = StateWritePublished(writer, smartV2Programs.Count, i => smartV2Programs[i].Published, i =>
        {
            SmartV2Program p = smartV2Programs[i];
            SmartV2Master m = p.Master;
            StateWriteProgram(writer, p.Full, p.Published, m.RootPair, p.Pairs, p.Words,
                p.Entries, m.CompileRegions, m.CompileStops, m.CompileImage);
            writer.Write(p.Delta);
        });
        VU1.SmartV2_IndexEntry* rows = nativeVu != null ? nativeVu.SmartV2_Table : null;
        for (int i = 0; i < SmartV2PairCount; i++)
            writer.Write(rows == null || rows[i].Entry == IntPtr.Zero ? -1 : StateOwner(savedIndex, rows[i].Owner));
        return stream.ToArray();
    }

    internal void LoadSmartV2State(byte[] data)
    {
        if (nativeVu == null || nativeVu.SmartV2_Table == null) return;
        using var stream = new MemoryStream(data, false);
        using var reader = new BinaryReader(stream);
        int version = reader.ReadInt32();
        if (version is not (1 or 2)) throw new InvalidDataException("Unsupported VU1 smartV2 state.");
        int nextRegion = reader.ReadInt32();
        int batchRegion = reader.ReadInt32();
        int batchEnd = reader.ReadInt32();
        int[] regions = StateReadInts(reader, SmartV2PairCount);
        uint[] seen = StateReadUints(reader, SmartV2WordCount);
        if (regions.Length != SmartV2PairCount || seen.Length != SmartV2WordCount)
            throw new InvalidDataException("Invalid VU1 smartV2 region state.");
        int count = reader.ReadInt32();
        if (count < 0 || count > 65536) throw new InvalidDataException("Invalid VU1 smartV2 program count.");
        SavedV2Program[] saved = new SavedV2Program[count];
        int[] savedDelta = new int[count];
        for (int i = 0; i < count; i++)
        {
            saved[i] = StateReadProgram(reader, SmartV2PairCount);
            savedDelta[i] = version >= 2 ? reader.ReadInt32() : 0;
            if (savedDelta[i] <= -SmartV2PairCount || savedDelta[i] >= SmartV2PairCount)
                throw new InvalidDataException("Invalid VU1 smartV2 program placement.");
        }
        int[] owners = new int[SmartV2PairCount];
        for (int i = 0; i < owners.Length; i++)
        {
            owners[i] = reader.ReadInt32();
            if (owners[i] < -1 || owners[i] >= count) throw new InvalidDataException("Invalid VU1 smartV2 owner.");
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected VU1 smartV2 state tail.");

        uint[] code = nativeVu.CodeMem;
        uint[] live = (uint[])code.Clone();
        SmartV2ResetCatalog();
        VU1_JITx86.SmartV2Compiled?[] rebuilt = new VU1_JITx86.SmartV2Compiled?[saved.Length];
        SmartV2Master?[] rebuiltMaster = new SmartV2Master?[saved.Length];
        int[] rebuiltDelta = new int[saved.Length];
        try
        {
            for (int i = 0; i < saved.Length; i++)
            {
                SavedV2Program s = saved[i];
                if (!s.Published)
                    continue;
                if (VU1_JITx86.SmartV2Arena.Free < VU1_JITx86.SmartV2CompileReserve)
                    throw new InvalidDataException("VU1 smartV2 published programs exceed the code range.");
                // The master from its own inputs (or one already rebuilt with the same key),
                // then this program's place relative to it.
                Array.Copy(s.Image, code, code.Length);
                VU1_JITx86.SmartV2Plan plan = VU1_JITx86.DiscoverSmartV2Program(s.Root, s.Regions, s.Stops)
                    ?? throw new InvalidDataException("VU1 smartV2 recompile failed.");
                SmartV2Master master = SmartV2MasterFor(plan, s.Root, s.Regions, s.Stops, s.Image, false, out int found);
                int delta = found + savedDelta[i];
                if (delta != 0 && !master.Plain)
                    throw new InvalidDataException("VU1 smartV2 saved program cannot be placed.");
                VU1_JITx86.SmartV2Compiled compiled = SmartV2Place(master, delta);
                if (!StateMatchesCompiled(compiled.InProgram, compiled.EntryOffset, s.Pairs, s.Entries))
                    throw new InvalidDataException("VU1 smartV2 recompile differed from saved program.");
                rebuilt[i] = compiled;
                rebuiltMaster[i] = master;
                rebuiltDelta[i] = delta;
            }
        }
        finally { Array.Copy(live, code, code.Length); }

        // The rebuilt programs keep their saved order; ids are their places in the catalog.
        int[] newId = new int[saved.Length];
        for (int i = 0; i < saved.Length; i++)
        {
            newId[i] = -1;
            VU1_JITx86.SmartV2Compiled? compiled = rebuilt[i];
            if (compiled == null)
                continue;
            SavedV2Program s = saved[i];
            newId[i] = smartV2Programs.Count;
            var p = new SmartV2Program
            {
                Id = newId[i], Full = s.Full, Pairs = s.Pairs, Words = s.Words,
                Entries = s.Entries, Master = rebuiltMaster[i]!, Delta = rebuiltDelta[i], Compiled = compiled
            };
            smartV2Programs.Add(p);
            foreach (int entry in p.Entries)
                (smartV2ByEntry[entry] ??= new List<SmartV2Program>(2)).Add(p);
            if (p.Full)
                foreach (int pair in p.Pairs)
                    (smartV2Coverers[pair] ??= new List<SmartV2Program>(2)).Add(p);
        }

        for (int i = 0; i < saved.Length; i++)
            if (saved[i].Published) SmartV2Publish(smartV2Programs[newId[i]]);
        VU1.SmartV2_IndexEntry* rows = nativeVu.SmartV2_Table;
        for (int i = 0; i < owners.Length; i++)
        {
            int owner = owners[i];
            if (owner < 0)
            {
                rows[i].Entry = IntPtr.Zero;
                rows[i].Owner = -1;
                rows[i].Resume = IntPtr.Zero;
                rows[i].Carry = IntPtr.Zero;
                rows[i].Flags = 0;
                continue;
            }
            owner = newId[owner];
            if (owner < 0) throw new InvalidDataException("Invalid VU1 smartV2 saved entry ownership.");
            SmartV2Program p = smartV2Programs[owner];
            int displacement = p.Compiled!.EntryOffset[i];
            if (!p.Published || displacement < 0) throw new InvalidDataException("Invalid VU1 smartV2 saved entry ownership.");
            rows[i].Entry = p.Compiled.Image + displacement;
            rows[i].Owner = owner;
            rows[i].Resume = IntPtr.Zero;
            rows[i].Carry = IntPtr.Zero;
            rows[i].Flags = 0;
        }
        Array.Copy(regions, smartV2RegionOf, regions.Length);
        Array.Copy(seen, smartV2Seen, seen.Length);
        smartV2NextRegion = nextRegion;
        smartV2BatchRegion = batchRegion;
        smartV2BatchEnd = batchEnd;
    }

    internal byte[] DumpSmartV2Vu0State()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(1);
        writer.Write(smartV2Vu0NextRegion);
        writer.Write(smartV2Vu0BatchRegion);
        writer.Write(smartV2Vu0BatchEnd);
        StateWriteInts(writer, smartV2Vu0RegionOf);
        StateWriteUints(writer, smartV2Vu0Seen);
        int[] savedIndex = StateWritePublished(writer, smartV2Vu0Programs.Count, i => smartV2Vu0Programs[i].Published, i =>
        {
            SmartV2Vu0Program p = smartV2Vu0Programs[i];
            StateWriteProgram(writer, p.Full, p.Published, p.RootPair, p.Pairs, p.Words,
                p.Entries, p.CompileRegions, p.CompileStops, p.CompileImage);
        });
        VU0.SmartV2_IndexEntry* rows = nativeVu0 != null ? nativeVu0.SmartV2_Table : null;
        for (int i = 0; i < SmartV2Vu0PairCount; i++)
            writer.Write(rows == null || rows[i].Entry == IntPtr.Zero ? -1 : StateOwner(savedIndex, rows[i].Owner));
        return stream.ToArray();
    }

    internal void LoadSmartV2Vu0State(byte[] data)
    {
        if (nativeVu0 == null || nativeVu0.SmartV2_Table == null) return;
        using var stream = new MemoryStream(data, false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadInt32() != 1) throw new InvalidDataException("Unsupported VU0 smartV2 state.");
        int nextRegion = reader.ReadInt32();
        int batchRegion = reader.ReadInt32();
        int batchEnd = reader.ReadInt32();
        int[] regions = StateReadInts(reader, SmartV2Vu0PairCount);
        uint[] seen = StateReadUints(reader, SmartV2Vu0WordCount);
        if (regions.Length != SmartV2Vu0PairCount || seen.Length != SmartV2Vu0WordCount)
            throw new InvalidDataException("Invalid VU0 smartV2 region state.");
        int count = reader.ReadInt32();
        if (count < 0 || count > 65536) throw new InvalidDataException("Invalid VU0 smartV2 program count.");
        SavedV2Program[] saved = new SavedV2Program[count];
        for (int i = 0; i < count; i++) saved[i] = StateReadProgram(reader, SmartV2Vu0PairCount);
        int[] owners = new int[SmartV2Vu0PairCount];
        for (int i = 0; i < owners.Length; i++)
        {
            owners[i] = reader.ReadInt32();
            if (owners[i] < -1 || owners[i] >= count) throw new InvalidDataException("Invalid VU0 smartV2 owner.");
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected VU0 smartV2 state tail.");

        uint[] code = nativeVu0.CodeMem;
        uint[] live = (uint[])code.Clone();
        SmartV2Vu0ResetCatalog();
        VU0_V2.SmartV2Compiled?[] rebuilt = new VU0_V2.SmartV2Compiled?[saved.Length];
        try
        {
            for (int i = 0; i < saved.Length; i++)
            {
                SavedV2Program s = saved[i];
                if (!s.Published)
                    continue;
                if (VU0_V2.SmartV2Arena.Free < VU0_V2.SmartV2CompileReserve)
                    throw new InvalidDataException("VU0 smartV2 published programs exceed the code range.");
                Array.Copy(s.Image, code, code.Length);
                VU0_V2.SmartV2Compiled compiled = VU0_V2.CompileSmartV2Program(s.Root, s.Regions, s.Stops);
                if (compiled == null || !StateMatchesCompiled(compiled.InProgram, compiled.EntryOffset, s.Pairs, s.Entries))
                    throw new InvalidDataException("VU0 smartV2 recompile differed from saved program.");
                rebuilt[i] = compiled;
            }
        }
        finally { Array.Copy(live, code, code.Length); }

        // The rebuilt programs keep their saved order; ids are their places in the catalog.
        int[] newId = new int[saved.Length];
        for (int i = 0; i < saved.Length; i++)
        {
            newId[i] = -1;
            VU0_V2.SmartV2Compiled? compiled = rebuilt[i];
            if (compiled == null)
                continue;
            SavedV2Program s = saved[i];
            newId[i] = smartV2Vu0Programs.Count;
            var p = new SmartV2Vu0Program
            {
                Id = newId[i], Full = s.Full, Pairs = s.Pairs, Words = s.Words,
                Entries = s.Entries, Compiled = compiled, RootPair = s.Root,
                CompileRegions = s.Regions, CompileStops = s.Stops, CompileImage = s.Image
            };
            smartV2Vu0Programs.Add(p);
            foreach (int entry in p.Entries)
                (smartV2Vu0ByEntry[entry] ??= new List<SmartV2Vu0Program>(2)).Add(p);
            if (p.Full)
                foreach (int pair in p.Pairs)
                    (smartV2Vu0Coverers[pair] ??= new List<SmartV2Vu0Program>(2)).Add(p);
        }

        for (int i = 0; i < saved.Length; i++)
            if (saved[i].Published) SmartV2Vu0Publish(smartV2Vu0Programs[newId[i]]);
        VU0.SmartV2_IndexEntry* rows = nativeVu0.SmartV2_Table;
        for (int i = 0; i < owners.Length; i++)
        {
            int owner = owners[i];
            if (owner < 0)
            {
                rows[i].Entry = IntPtr.Zero;
                rows[i].Owner = -1;
                continue;
            }
            owner = newId[owner];
            if (owner < 0) throw new InvalidDataException("Invalid VU0 smartV2 saved entry ownership.");
            SmartV2Vu0Program p = smartV2Vu0Programs[owner];
            int displacement = p.Compiled.EntryOffset[i];
            if (!p.Published || displacement < 0) throw new InvalidDataException("Invalid VU0 smartV2 saved entry ownership.");
            rows[i].Entry = p.Compiled.Image + displacement;
            rows[i].Owner = owner;
        }
        Array.Copy(regions, smartV2Vu0RegionOf, regions.Length);
        Array.Copy(seen, smartV2Vu0Seen, seen.Length);
        smartV2Vu0NextRegion = nextRegion;
        smartV2Vu0BatchRegion = batchRegion;
        smartV2Vu0BatchEnd = batchEnd;
    }
}
