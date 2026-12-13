using PX86.NDSEmulator.Memory;
using ICacheEntry = PX86.ARM946ES.ICacheEntry;

namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        public struct XCacheEntry
        {
            public delegate* managed<ARM9, ref ICacheEntry, int> Exec;
        }

        public ICacheEntry[][] RegionCaches = null!;
        public XCacheEntry[][] RegionXCaches = null!;
        public int CacheCounter, RecacheCounter;
        public bool[][] DecodedPages = null!;

        public readonly ICacheEntry[] ARM9_RAM_Cache = new ICacheEntry[RAM.SIZE_MAIN_RAM / 2];
        public readonly XCacheEntry[] ARM9_RAM_XCache = new XCacheEntry[RAM.SIZE_MAIN_RAM / 2];
        public readonly ICacheEntry[] ARM9_SHARED_WRAM_Cache = new ICacheEntry[RAM.SIZE_SHARED_WRAM / 2];
        public readonly XCacheEntry[] ARM9_SHARED_WRAM_XCache = new XCacheEntry[RAM.SIZE_SHARED_WRAM / 2];
        public readonly ICacheEntry[] ARM9_BIOS9_Cache = new ICacheEntry[RAM.SIZE_ARM9_BIOS / 2];
        public readonly XCacheEntry[] ARM9_BIOS9_XCache = new XCacheEntry[RAM.SIZE_ARM9_BIOS / 2];

        public readonly ICacheEntry[] ARM9_ITCM_Cache = new ICacheEntry[RAM.SIZE_ITCM / 2];
        public readonly XCacheEntry[] ARM9_ITCM_XCache = new XCacheEntry[RAM.SIZE_ITCM / 2];

        private void InitICache()
        {
            RegionCaches = [ARM9_RAM_Cache, ARM9_SHARED_WRAM_Cache, [], ARM9_BIOS9_Cache, [], [], [], ARM9_ITCM_Cache, []];
            RegionXCaches = [ARM9_RAM_XCache, ARM9_SHARED_WRAM_XCache, [], ARM9_BIOS9_XCache, [], [], [], ARM9_ITCM_XCache, []];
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
