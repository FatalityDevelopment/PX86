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

        public ICacheEntry[][] RegionCaches = null!;
        public XCacheEntry[][] RegionXCaches = null!;
        public int CacheCounter, RecacheCounter;
        public bool[][] DecodedPages = null!;

        public readonly ICacheEntry[] ARM7_RAM_Cache = new ICacheEntry[RAM.SIZE_MAIN_RAM / 2];
        public readonly XCacheEntry[] ARM7_RAM_XCache = new XCacheEntry[RAM.SIZE_MAIN_RAM / 2];
        public readonly ICacheEntry[] ARM7_SHARED_WRAM_Cache = new ICacheEntry[RAM.SIZE_SHARED_WRAM / 2];
        public readonly XCacheEntry[] ARM7_SHARED_WRAM_XCache = new XCacheEntry[RAM.SIZE_SHARED_WRAM / 2];
        public readonly ICacheEntry[] ARM7_WRAM_Cache = new ICacheEntry[RAM.SIZE_ARM7_WRAM / 2];
        public readonly XCacheEntry[] ARM7_WRAM_XCache = new XCacheEntry[RAM.SIZE_ARM7_WRAM / 2];
        public readonly ICacheEntry[] ARM7_BIOS7_Cache = new ICacheEntry[RAM.SIZE_ARM7_BIOS / 2];
        public readonly XCacheEntry[] ARM7_BIOS7_XCache = new XCacheEntry[RAM.SIZE_ARM7_BIOS / 2];

        private void InitICache()
        {
            RegionCaches = [ARM7_RAM_Cache, ARM7_SHARED_WRAM_Cache, ARM7_WRAM_Cache, [], ARM7_BIOS7_Cache];
            RegionXCaches = [ARM7_RAM_XCache, ARM7_SHARED_WRAM_XCache, ARM7_WRAM_XCache, [], ARM7_BIOS7_XCache];
            DecodedPages = new bool[RegionCaches.Length][];
            for (int i = 0; i < RegionCaches.Length; i++)
                DecodedPages[i] = new bool[(RegionCaches[i].Length + 2047) >> 11];
        }

        public void InvalidateICacheWrite(int region, int offset)
        {
            if (!DecodedPages[region][offset >> 12]) return;
            int index = (offset & ~3) >> 1;
            ICacheEntry[] instructions = RegionCaches[region];
            XCacheEntry[] execution = RegionXCaches[region];
            // Preserve the decoded operands of a currently executing store.
            instructions[index].Width = 0;
            instructions[index + 1].Width = 0;
            execution[index] = default;
            execution[index + 1] = default;
        }
    }
}
