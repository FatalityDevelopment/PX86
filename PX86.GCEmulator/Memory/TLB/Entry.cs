using System.Runtime.InteropServices;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        // Overlapping views into one pinned backing, matching the PS2 map layout.
        // vBase translates a guest address to a byte offset within that backing.
        [StructLayout(LayoutKind.Explicit, Pack = 4, Size = 32)]
        public struct MapEntry
        {
            [FieldOffset(0)] public uint vBase;
            [FieldOffset(4)] public uint size;
            [FieldOffset(8)] public int ramType;
            [FieldOffset(12)] public byte* mem8;
            [FieldOffset(12)] public ushort* mem16;
            [FieldOffset(12)] public uint* mem32;
            [FieldOffset(12)] public ulong* mem64;
            [FieldOffset(20)] public uint pBase;
            [FieldOffset(24)] public uint flags;
            [FieldOffset(28)] public int backingIndex;
        }

        public struct MapEntry2
        {
            public uint[] backing32;
            public GCHandle handle;
        }

        public readonly MapEntry[] physicalTable = new MapEntry[1 << 20];
        // Native data-access views of physicalTable. A compiled load or store
        // compares the entry flags with the map tag EXACTLY; FLAG_SLOW makes
        // that compare fail so the access takes the software path (device
        // registers here; any page that needs per-access handling can use it).
        // Read views also drop the read-only bit, which does not apply to loads.
        public const uint FLAG_SLOW = 2;
        public readonly MapEntry[] physicalReadTable = new MapEntry[1 << 20];
        public readonly MapEntry[] physicalWriteTable = new MapEntry[1 << 20];

        // Physical pages holding compiled Gekko code (the JIT's dense byte map,
        // one byte per 4 KiB physical page). Their write-view entries carry
        // FLAG_SLOW: compiled stores to them take the out-of-line path that
        // invalidates the affected blocks; every other store skips that check.
        internal byte* CodePageMap;
        // Translated write entries filled per physical page (two aliases, e.g.
        // the cached and uncached BAT windows), so marking a page reaches them.
        private readonly uint[] writeAliases = new uint[(1 << 20) * 2];
        private readonly bool[] writeAliasOverflow = new bool[1 << 20];

        internal void MarkCodePage(uint physicalPage)
        {
            physicalPage &= 0xFFFFF;
            physicalWriteTable[physicalPage].flags |= FLAG_SLOW;
            for (int slot = 0; slot < 2; slot++)
            {
                uint alias = writeAliases[physicalPage * 2 + slot];
                if (alias == 0) continue;
                uint page = alias - 1;
                ref MapEntry entry = ref writeTable[page];
                if (entry.mem32 != null && ((entry.pBase + ((page << 12) - entry.vBase)) >> 12) == physicalPage)
                    entry.flags |= FLAG_SLOW;
            }
            if (writeAliasOverflow[physicalPage]) InvalidateDataTranslations();
        }

        // After the code cache is cleared: no page holds compiled code.
        internal void ClearCodePages()
        {
            for (int page = 0; page < physicalWriteTable.Length; page++)
                if (physicalWriteTable[page].mem32 != null && physicalWriteTable[page].ramType != RAM_TYPE_HW)
                    physicalWriteTable[page].flags &= ~FLAG_SLOW;
            InvalidateDataTranslations();
        }

        private void RecordWriteAlias(uint physicalPage, uint page)
        {
            physicalPage &= 0xFFFFF;
            ref uint first = ref writeAliases[physicalPage * 2];
            ref uint second = ref writeAliases[physicalPage * 2 + 1];
            if (first == page + 1 || second == page + 1) return;
            if (first == 0) first = page + 1;
            else if (second == 0) second = page + 1;
            else writeAliasOverflow[physicalPage] = true;
        }
        public readonly MapEntry[] table = new MapEntry[1 << 20];
        public readonly MapEntry[] instructionTable = new MapEntry[1 << 20];
        public readonly MapEntry[] writeTable = new MapEntry[1 << 20];

        // Physical mappings are built once in InitializeTable(). Translated
        // mappings retain their entries in the three access-specific tables.
        // MapEntry.flags packs the configuration generation into bits 4..31;
        // bits 0, 2 and 3 remain valid, read-only, and user-mode respectively.
        // Checking one MapEntry avoids a second per-page version-array lookup
        // on every Gekko load/store and instruction-page resolution.
        private uint dataVersion = 1;
        private uint instructionVersion = 1;

        // Selected on MSR transitions. Ordinary integer RAM accesses use these
        // existing page maps directly; BAT/PTE misses still enter Translate().
        // Permanent pins allow direct page-index access in Gekko's normal
        // load/store path. The arrays retain ownership and remain available
        // to Translate() and targeted TLB invalidation on the miss path.
        private GCHandle physicalMapPin, readMapPin, writeMapPin;
        private MapEntry* physicalMapPointer, translatedReadPointer, translatedWritePointer;
        private GCHandle physicalReadPin, physicalWritePin;
        private MapEntry* physicalReadPointer, physicalWritePointer;
        internal MapEntry* readMap, storeMap;
        internal uint dataMapTag;

        // The Gekko native dispatcher resolves instruction pages from these
        // pinned tables directly; a miss (or stale version) calls Translate().
        private GCHandle instructionMapPin;
        private MapEntry* instructionMapPointer;
        internal MapEntry* JitPhysicalMap => physicalMapPointer;
        internal MapEntry* JitInstructionMap => instructionMapPointer;
        internal uint InstructionVersion => instructionVersion;

        // The native chain reads the selected data maps from the CPU runtime
        // state; every change of the selection or its tag is published there.
        private void PublishDataMap()
        {
            Processor.RuntimeState* state = cpu.runState;
            if (state == null) return;
            state->ReadMap = (nint)readMap;
            state->WriteMap = (nint)storeMap;
            state->PublishStoreMap();
            state->MapTag = dataMapTag;
            state->MapAccessTag = dataMapTag | 1u;
        }

        public MapEntry* JitReadMap => readMap;
        public MapEntry* JitWriteMap => storeMap;
        public uint JitMapTag => dataMapTag;

        public void SelectDataMap()
        {
            uint msr = *cpu.MSR;
            if ((msr & 0x10) == 0)
            {
                readMap = physicalReadPointer;
                storeMap = physicalWritePointer;
                dataMapTag = 0;
            }
            else
            {
                readMap = translatedReadPointer;
                storeMap = translatedWritePointer;
                dataMapTag = (dataVersion << 4) | ((msr & 0x4000) != 0 ? 9u : 1u);
            }
            PublishDataMap();
        }

        public void InvalidateDataTranslations()
        {
            if (++dataVersion == 0x10000000)
            {
                // Epoch reuse requires invalidating old tags. This can only
                // occur after 268,435,455 translation-configuration changes.
                Array.Clear(table);
                Array.Clear(writeTable);
                dataVersion = 1;
            }
            // A translation-configuration change invalidates tags, not the
            // 32 MiB mapping arrays. The next miss repopulates the same slot.
            if (dataMapTag != 0)
                dataMapTag = (dataVersion << 4) | ((*cpu.MSR & 0x4000) != 0 ? 9u : 1u);
            PublishDataMap();
        }

        public void InvalidateInstructionTranslations()
        {
            if (++instructionVersion == 0x10000000)
            {
                Array.Clear(instructionTable);
                instructionVersion = 1;
            }
            if (cpu.runState != null) cpu.runState->InstructionVersion = instructionVersion;
        }

        public void InvalidateTranslationPage(uint page)
        {
            table[page].flags = 0;
            writeTable[page].flags = 0;
            instructionTable[page].flags = 0;
        }

        // One pin per backing, shared by its physical pages and effective aliases.
        public readonly MapEntry2[] tableHandles = new MapEntry2[5];

        // DSP page indices and bases are in 16-bit words, not Gekko bytes.
        // Instruction and data buses have independent maps of 256-word pages.
        public readonly MapEntry[] dspInstructionTable = new MapEntry[256];
        public readonly MapEntry[] dspDataTable = new MapEntry[256];
        private GCHandle dspInstructionMapPin, dspDataMapPin;
        public MapEntry* dspInstructionMapPointer, dspDataMapPointer;
        public readonly GCHandle[] dspHandles = new GCHandle[5];
        public readonly ushort[][] dspBackings =
            [RAM.DSP_IRAM, RAM.DSP_IROM, RAM.DSP_DRAM, RAM.DSP_DROM, RAM.DSP_HW_REGS];
    }
}
