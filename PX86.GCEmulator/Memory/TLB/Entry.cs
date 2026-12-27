using System.Runtime.InteropServices;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        // Overlapping views into one pinned backing, matching the PS2 map layout.
        // vBase translates a guest address to a byte offset within that backing.
        // hostBias = mem8 - vBase: a Gekko load addresses [hostBias + EA]
        // directly (Gekko maps; the DSP maps leave it unused). 32 bytes, the
        // stride compiled code indexes by page.
        [StructLayout(LayoutKind.Explicit, Pack = 4, Size = 32)]
        public struct MapEntry
        {
            [FieldOffset(0)] public uint vBase;
            [FieldOffset(4)] public long hostBias;
            [FieldOffset(12)] public byte* mem8;
            [FieldOffset(12)] public ushort* mem16;
            [FieldOffset(12)] public uint* mem32;
            [FieldOffset(12)] public ulong* mem64;
            [FieldOffset(20)] public uint pBase;
            [FieldOffset(24)] public uint flags;
            [FieldOffset(28)] public short ramType;
            [FieldOffset(30)] public short backingIndex;
        }

        public struct MapEntry2
        {
            public uint* backing32;
            public uint words;
            public uint pBase;
        }

        // Tables of one entry per 4 KiB page (MemoryLayout.GEKKO_PAGES). Emitted code indexes
        // them directly. A launch empties them and maps the physical pages again.
        private static MapEntry* PageTable(int index) =>
            (MapEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_PAGES + (nint)index * MemoryLayout.GEKKO_PAGE_TABLE_BYTES);
        internal static readonly MapEntry* ReservedStoreTable = PageTable(5);

        // The physical address space, as loads and as stores see it. A compiled load or store
        // compares the entry flags with the map tag EXACTLY; FLAG_SLOW makes
        // that compare fail so the access takes the software path (device
        // registers here; any page that needs per-access handling can use it).
        // Read views also drop the read-only bit, which does not apply to loads.
        public const uint FLAG_SLOW = 2;
        // The write view keeps every other property of the mapping (PhysicalEntry).
        private readonly MapEntry* physicalReadTable = PageTable(0), physicalWriteTable = PageTable(1);
        // The mapped physical pages, one range per backing (tableHandles order).
        private readonly (uint First, uint Count)[] physicalRanges = new (uint, uint)[5];

        // What a physical page maps to, without the views' per-access handling.
        internal MapEntry PhysicalEntry(uint page)
        {
            MapEntry entry = physicalWriteTable[page];
            entry.flags &= ~FLAG_SLOW;
            return entry;
        }

        // Physical pages holding compiled Gekko code (the JIT's dense byte map,
        // one byte per 4 KiB physical page). Their write-view entries carry
        // FLAG_SLOW: compiled stores to them take the out-of-line path that
        // invalidates the affected blocks; every other store skips that check.
        internal byte* CodePageMap;
        // Translated write entries filled per main RAM page (two aliases, e.g.
        // the cached and uncached BAT windows), so marking a page reaches them.
        // Marking any other physical page drops every translation instead.
        private readonly uint[] writeAliases = new uint[RAM.GX_RAM_PAGE_COUNT * 2];
        private readonly bool[] writeAliasOverflow = new bool[RAM.GX_RAM_PAGE_COUNT];

        internal void MarkCodePage(uint physicalPage)
        {
            HWController.CP.DisableFastBursts();
            physicalPage &= 0xFFFFF;
            physicalWriteTable[physicalPage].flags |= FLAG_SLOW;
            if (physicalPage >= RAM.GX_RAM_PAGE_COUNT) { InvalidateDataTranslations(); return; }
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
        // Pages awaiting a deferred GX copy stay slow.
        internal void ClearCodePages()
        {
            foreach (var (first, count) in physicalRanges)
                for (uint page = first; page < first + count && physicalWriteTable[page].ramType != RAM_TYPE_HW; page++)
                    if (!GpuPendingPage(page) && !WatchedPage(page, true))
                        physicalWriteTable[page].flags &= ~FLAG_SLOW;
            InvalidateDataTranslations();
        }

        // Main-RAM pages awaiting a deferred GX EFB-copy write (RAM.GpuPendingPages):
        // every data-view entry of the page carries FLAG_SLOW, so compiled loads
        // and stores take the software path, whose Translate() resolves the copy.
        private static bool GpuPendingPage(uint physicalPage) =>
            physicalPage < RAM.GX_RAM_PAGE_COUNT && RAM.GpuPendingPages[physicalPage] != 0;
        // A debugger memory watch covers bytes of this main RAM page (Debugger.MemoryWatches):
        // its views keep FLAG_SLOW, so every access takes Translate's watch test. A read watch
        // holds the write view too: a load sharing a store's translation goes through it.
        private static bool WatchedPage(uint physicalPage, bool write) =>
            physicalPage < Debugger.MemoryWatches.PageCount &&
            (Debugger.MemoryWatches.Pages[physicalPage] & (write ? Debugger.MemoryWatches.WritePage | Debugger.MemoryWatches.ReadPage : Debugger.MemoryWatches.ReadPage)) != 0;

        internal bool OnlyCodeSlowsStores(uint physicalPage) =>
            CodePageMap != null && CodePageMap[physicalPage & 0xFFFFF] != 0 && !GpuPendingPage(physicalPage) && !WatchedPage(physicalPage, true);

        // The watched bits of a main RAM page changed: its physical views again, from what keeps a
        // page slow (device, compiled code, pending EFB copy, watch). Translated entries are
        // refilled by the caller's InvalidateDataTranslations.
        internal void RefreshWatchPage(uint physicalPage)
        {
            ref MapEntry read = ref physicalReadTable[physicalPage];
            ref MapEntry write = ref physicalWriteTable[physicalPage];
            if (read.mem32 == null || read.ramType == RAM_TYPE_HW) return;
            bool pending = GpuPendingPage(physicalPage);
            bool code = CodePageMap != null && CodePageMap[physicalPage] != 0;
            read.flags = pending || WatchedPage(physicalPage, false) ? read.flags | FLAG_SLOW : read.flags & ~FLAG_SLOW;
            write.flags = pending || code || WatchedPage(physicalPage, true) ? write.flags | FLAG_SLOW : write.flags & ~FLAG_SLOW;
        }

        // Translated read entries filled per physical page, as for writes.
        private readonly uint[] readAliases = new uint[RAM.GX_RAM_PAGE_COUNT * 2];
        private readonly bool[] readAliasOverflow = new bool[RAM.GX_RAM_PAGE_COUNT];

        internal void MarkGpuPendingPage(uint physicalPage)
        {
            HWController.CP.DisableFastBursts();
            physicalPage &= 0xFFFFF;
            physicalReadTable[physicalPage].flags |= FLAG_SLOW;
            physicalWriteTable[physicalPage].flags |= FLAG_SLOW;
            SetAliasFlags(readAliases, table, physicalPage, true);
            SetAliasFlags(writeAliases, writeTable, physicalPage, true);
            if (readAliasOverflow[physicalPage] || writeAliasOverflow[physicalPage]) InvalidateDataTranslations();
            // A deferred GPU write is already a code dependency. Unpublish
            // owners now so a linked block or label cannot bypass the fetch
            // that resolves its pending instruction page.
            if (CodePageMap != null && CodePageMap[physicalPage] != 0)
                Gekko.JITx86_Gekko.InvalidateCodeWrite(0, physicalPage << 12, 0x1000);
        }

        internal void UnmarkGpuPendingPage(uint physicalPage)
        {
            physicalPage &= 0xFFFFF;
            bool code = CodePageMap != null && CodePageMap[physicalPage] != 0;
            bool readWatched = WatchedPage(physicalPage, false), writeSlow = code || WatchedPage(physicalPage, true);
            if (physicalReadTable[physicalPage].ramType != RAM_TYPE_HW)
            {
                if (!readWatched) physicalReadTable[physicalPage].flags &= ~FLAG_SLOW;
                if (!writeSlow) physicalWriteTable[physicalPage].flags &= ~FLAG_SLOW;
            }
            SetAliasFlags(readAliases, table, physicalPage, !readWatched, clear: true);
            SetAliasFlags(writeAliases, writeTable, physicalPage, !writeSlow, clear: true);
        }

        private void SetAliasFlags(uint[] aliases, MapEntry* view, uint physicalPage, bool apply, bool clear = false)
        {
            if (!apply) return;
            for (int slot = 0; slot < 2; slot++)
            {
                uint alias = aliases[physicalPage * 2 + slot];
                if (alias == 0) continue;
                uint page = alias - 1;
                ref MapEntry entry = ref view[page];
                if (entry.mem32 == null || entry.ramType == RAM_TYPE_HW ||
                    ((entry.pBase + ((page << 12) - entry.vBase)) >> 12) != physicalPage) continue;
                if (clear) entry.flags &= ~FLAG_SLOW;
                else entry.flags |= FLAG_SLOW;
            }
        }

        private void RecordReadAlias(uint physicalPage, uint page)
        {
            if (physicalPage >= RAM.GX_RAM_PAGE_COUNT) return;
            ref uint first = ref readAliases[physicalPage * 2];
            ref uint second = ref readAliases[physicalPage * 2 + 1];
            if (first == page + 1 || second == page + 1) return;
            if (first == 0) first = page + 1;
            else if (second == 0) second = page + 1;
            else readAliasOverflow[physicalPage] = true;
        }

        // A software access that reaches a page awaiting a deferred GX copy
        // completes the copies that write its bytes; data that only shares the
        // page waits for nothing. watch: the access's bytes, as for the memory
        // watches (Translate); 0 is the whole page.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void ResolveGpuPage(uint physical, int watch)
        {
            if (RAM.GpuPendingCopies != 0 && physical < RAM.SIZE_MAIN_RAM && RAM.GpuPendingPages[physical >> 12] != 0)
            {
                uint page = physical & ~0xFFFu, start = page, end = page + 0x1000;
                if (watch > 0) { start = physical; end = Math.Min(end, physical + (uint)watch); }
                else if (watch < 0) { end = physical + 1; start = Math.Max(page, end - (uint)-watch); }
                RAM.ResolveGpuWrites(start, end - start);
            }
        }

        private void RecordWriteAlias(uint physicalPage, uint page)
        {
            if (physicalPage >= RAM.GX_RAM_PAGE_COUNT) return;
            ref uint first = ref writeAliases[physicalPage * 2];
            ref uint second = ref writeAliases[physicalPage * 2 + 1];
            if (first == page + 1 || second == page + 1) return;
            if (first == 0) first = page + 1;
            else if (second == 0) second = page + 1;
            else writeAliasOverflow[physicalPage] = true;
        }
        // The translated address space: loads, instruction fetches, stores.
        internal readonly MapEntry* table = PageTable(2);
        private readonly MapEntry* instructionTable = PageTable(3), writeTable = PageTable(4);

        // Physical mappings are built once in InitializeTable(). Translated
        // mappings retain their entries in the three access-specific tables.
        // MapEntry.flags packs the configuration generation into bits 4..31;
        // bits 0, 2 and 3 remain valid, read-only, and user-mode respectively.
        // Checking one MapEntry avoids a second per-page version-array lookup
        // on every Gekko load/store and instruction-page resolution.
        private const nuint MapBytes = 32 << 20;
        private uint dataVersion = 1;
        private uint instructionVersion = 1;

        // Selected on MSR transitions. Ordinary integer RAM accesses use these
        // existing page maps directly; BAT/PTE misses still enter Translate().
        // The selected data maps and tag live in the CPU's RuntimeState, the
        // copy the JIT uses: compiled code switches them itself (exception
        // entry, RFI), so managed accesses read that same selection.
        internal MapEntry* readMap
        {
            get => cpu.runState == null ? null : (MapEntry*)cpu.runState->ReadMap;
            set { if (cpu.runState != null) cpu.runState->ReadMap = (nint)value; }
        }
        internal MapEntry* storeMap
        {
            get => cpu.runState == null ? null : (MapEntry*)cpu.runState->WriteMap;
            set { if (cpu.runState != null) cpu.runState->WriteMap = (nint)value; }
        }
        internal uint dataMapTag
        {
            get => cpu.runState == null ? 0 : cpu.runState->MapTag;
            set { if (cpu.runState != null) cpu.runState->MapTag = value; }
        }

        // The Gekko native dispatcher resolves instruction pages from these
        // tables directly; a miss (or stale version) calls Translate(). It
        // reads no flags of a physical entry.
        internal MapEntry* JitPhysicalMap => physicalWriteTable;
        internal MapEntry* JitInstructionMap => instructionTable;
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
            // Both selections, for the JIT's own switches (supervisor tag).
            state->PhysicalReadMap = (nint)physicalReadTable;
            state->PhysicalWriteMap = (nint)physicalWriteTable;
            state->TranslatedReadMap = (nint)table;
            state->TranslatedWriteMap = (nint)writeTable;
            state->TranslatedMapTag = (dataVersion << 4) | 1u;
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
                readMap = physicalReadTable;
                storeMap = physicalWriteTable;
                dataMapTag = 0;
            }
            else
            {
                readMap = table;
                storeMap = writeTable;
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
                NativeMemory.Clear(table, MapBytes);
                NativeMemory.Clear(writeTable, MapBytes);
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
                NativeMemory.Clear(instructionTable, MapBytes);
                instructionVersion = 1;
                Gekko.JITx86_Gekko.RecheckPageSelections();
            }
            if (cpu.runState == null) return;
            cpu.runState->InstructionVersion = instructionVersion;
            cpu.runState->CodeTag = Gekko.JITx86_Gekko.CodeTagNone;
        }

        // TLBIE. Gekko's TLBs are 2-way set associative with 64 sets indexed
        // by EA[14:19], the page number's low six bits, and tlbie invalidates
        // both ways of the EA's set whatever their segment. Software flushes
        // the TLB that way: a virtual memory handler remaps pages and
        // issues one tlbie per set with EAs 0x00000000-0x0003F000. The caches
        // here are per page, so each set keeps the pages cached since its last
        // tlbie (TLB.Translate notes them) and tlbie drops all of them.
        public const int TlbSets = 64;
        private const int SetPagesLimit = 4096;
        private readonly List<uint>[] setPages = CreateSetPages();
        private static List<uint>[] CreateSetPages()
        {
            var sets = new List<uint>[TlbSets];
            for (int i = 0; i < TlbSets; i++) sets[i] = new List<uint>();
            return sets;
        }
        private void NoteCachedTranslation(uint page)
        {
            List<uint> pages = setPages[page & (TlbSets - 1)];
            if (pages.Count < SetPagesLimit) { pages.Add(page); return; }
            // A set that cached this many pages since its last tlbie: drop
            // every cached translation instead (their tags go stale).
            foreach (List<uint> set in setPages) set.Clear();
            InvalidateDataTranslations();
            InvalidateInstructionTranslations();
        }

        // A physical main RAM page with ordinary write access: no compiled
        // code, no pending EFB copy (both keep FLAG_SLOW set).
        internal bool PlainRamPage(uint physicalPage) =>
            physicalPage < RAM.SIZE_MAIN_RAM >> 12 && physicalWriteTable[physicalPage].flags == 1;

        public void InvalidateTranslationPage(uint page)
        {
            List<uint> pages = setPages[page & (TlbSets - 1)];
            uint code = instructionTable[page].flags;
            foreach (uint cached in pages)
            {
                table[cached].flags = 0;
                writeTable[cached].flags = 0;
                code |= instructionTable[cached].flags;
                instructionTable[cached].flags = 0;
            }
            pages.Clear();
            table[page].flags = 0;
            writeTable[page].flags = 0;
            instructionTable[page].flags = 0;
            if (code != 0) Gekko.JITx86_Gekko.RecheckPageSelections();
        }

        // One entry per backing, shared by its physical pages and effective aliases.
        public readonly MapEntry2[] tableHandles = new MapEntry2[5];
        private GCHandle hardwareRegistersPin;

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
