using PX86.NDSEmulator.Memory;
using ICacheEntry = PX86.ARM7TDMI.ICacheEntry;

namespace PX86.NDSEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        public struct XCacheEntry
        {
            public delegate* managed<ARM7, ref ICacheEntry, int> Exec;
        }

        public ICacheEntry*[] RegionCaches = null!;
        public XCacheEntry*[] RegionXCaches = null!;
        public int CacheCounter, RecacheCounter;
        public bool[][] DecodedPages = null!;

        // This processor's entries in UnifiedMemory: one per halfword of each region.
        public static readonly ICacheEntry* ARM7_RAM_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.ARM7_ICACHE);
        public static readonly XCacheEntry* ARM7_RAM_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.ARM7_XCACHE);
        public static readonly ICacheEntry* ARM7_SHARED_WRAM_Cache = ARM7_RAM_Cache + RAM.SIZE_MAIN_RAM / 2;
        public static readonly XCacheEntry* ARM7_SHARED_WRAM_XCache = ARM7_RAM_XCache + RAM.SIZE_MAIN_RAM / 2;
        public static readonly ICacheEntry* ARM7_WRAM_Cache = ARM7_SHARED_WRAM_Cache + RAM.SIZE_SHARED_WRAM / 2;
        public static readonly XCacheEntry* ARM7_WRAM_XCache = ARM7_SHARED_WRAM_XCache + RAM.SIZE_SHARED_WRAM / 2;
        public static readonly ICacheEntry* ARM7_BIOS7_Cache = ARM7_WRAM_Cache + RAM.SIZE_ARM7_WRAM / 2;
        public static readonly XCacheEntry* ARM7_BIOS7_XCache = ARM7_WRAM_XCache + RAM.SIZE_ARM7_WRAM / 2;
        private static readonly int[] RegionEntries =
        [
            RAM.SIZE_MAIN_RAM / 2, RAM.SIZE_SHARED_WRAM / 2, RAM.SIZE_ARM7_WRAM / 2, 0, RAM.SIZE_ARM7_BIOS / 2
        ];

        private void InitICache()
        {
            RegionCaches = [ARM7_RAM_Cache, ARM7_SHARED_WRAM_Cache, ARM7_WRAM_Cache, null, ARM7_BIOS7_Cache];
            RegionXCaches = [ARM7_RAM_XCache, ARM7_SHARED_WRAM_XCache, ARM7_WRAM_XCache, null, ARM7_BIOS7_XCache];
            DecodedPages = new bool[RegionEntries.Length][];
            for (int i = 0; i < RegionEntries.Length; i++)
                DecodedPages[i] = new bool[(RegionEntries[i] + 2047) >> 11];
        }

        private void ClearICache()
        {
            new Span<ICacheEntry>(ARM7_RAM_Cache, MemoryLayout.ARM7_ICACHE_ENTRIES).Clear();
            new Span<XCacheEntry>(ARM7_RAM_XCache, MemoryLayout.ARM7_ICACHE_ENTRIES).Clear();
            foreach (bool[] pages in DecodedPages) Array.Clear(pages);
            CacheCounter = RecacheCounter = 0;
        }

        public void InvalidateICacheWrite(int region, int offset)
        {
            if (!DecodedPages[region][offset >> 12]) return;
            int index = (offset & ~3) >> 1;
            ICacheEntry* instructions = RegionCaches[region];
            XCacheEntry* execution = RegionXCaches[region];
            // Preserve the decoded operands of a currently executing store.
            instructions[index].Width = 0;
            instructions[index + 1].Width = 0;
            execution[index] = default;
            execution[index + 1] = default;
        }
    }
}
