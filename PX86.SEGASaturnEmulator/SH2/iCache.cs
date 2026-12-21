using PX86.SEGASaturnEmulator.Memory;
using ICacheEntry = PX86.SH2.ICacheEntry;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        public struct XCacheEntry
        {
            public delegate* managed<SH2, ref ICacheEntry, int> Exec;
        }

        public ICacheEntry* ICache;
        public XCacheEntry* XCache;
        private ushort* execRAM;

        // This processor's entries in UnifiedMemory: one per halfword of each region.
        private ICacheEntry* SH2_BIOS_Cache, SH2_LOW_RAM_Cache, SH2_HIGH_RAM_Cache, SH2_SCSP_RAM_Cache, SH2_DATA_RAM_Cache;
        private XCacheEntry* SH2_BIOS_XCache, SH2_LOW_RAM_XCache, SH2_HIGH_RAM_XCache, SH2_SCSP_RAM_XCache, SH2_DATA_RAM_XCache;

        private ICacheEntry*[] RegionCaches = [];
        private XCacheEntry*[] RegionXCaches = [];
        private static readonly int[] RegionEntries =
        [
            0, RAM.SIZE_BIOS / 2, RAM.SIZE_LOW_RAM / 2, RAM.SIZE_HIGH_RAM / 2, RAM.SIZE_SCSP_RAM / 2, RAM.SIZE_SH2_DATA_RAM / 2
        ];
        public long DecodeCount { get; private set; }

        private void InitICache()
        {
            SH2_BIOS_Cache = (ICacheEntry*)(UnifiedMemory.Base + (slave ? MemoryLayout.SH2_SLAVE_ICACHE : MemoryLayout.SH2_MASTER_ICACHE));
            SH2_LOW_RAM_Cache = SH2_BIOS_Cache + RAM.SIZE_BIOS / 2;
            SH2_HIGH_RAM_Cache = SH2_LOW_RAM_Cache + RAM.SIZE_LOW_RAM / 2;
            SH2_SCSP_RAM_Cache = SH2_HIGH_RAM_Cache + RAM.SIZE_HIGH_RAM / 2;
            SH2_DATA_RAM_Cache = SH2_SCSP_RAM_Cache + RAM.SIZE_SCSP_RAM / 2;
            SH2_BIOS_XCache = (XCacheEntry*)(UnifiedMemory.Base + (slave ? MemoryLayout.SH2_SLAVE_XCACHE : MemoryLayout.SH2_MASTER_XCACHE));
            SH2_LOW_RAM_XCache = SH2_BIOS_XCache + RAM.SIZE_BIOS / 2;
            SH2_HIGH_RAM_XCache = SH2_LOW_RAM_XCache + RAM.SIZE_LOW_RAM / 2;
            SH2_SCSP_RAM_XCache = SH2_HIGH_RAM_XCache + RAM.SIZE_HIGH_RAM / 2;
            SH2_DATA_RAM_XCache = SH2_SCSP_RAM_XCache + RAM.SIZE_SCSP_RAM / 2;
            RegionCaches = [null, SH2_BIOS_Cache, SH2_LOW_RAM_Cache, SH2_HIGH_RAM_Cache, SH2_SCSP_RAM_Cache, SH2_DATA_RAM_Cache];
            RegionXCaches = [null, SH2_BIOS_XCache, SH2_LOW_RAM_XCache, SH2_HIGH_RAM_XCache, SH2_SCSP_RAM_XCache, SH2_DATA_RAM_XCache];
        }

        public void ClearICache()
        {
            new Span<ICacheEntry>(SH2_BIOS_Cache, MemoryLayout.SH2_ICACHE_ENTRIES).Clear();
            new Span<XCacheEntry>(SH2_BIOS_XCache, MemoryLayout.SH2_ICACHE_ENTRIES).Clear();
            DecodeCount = 0;
        }
    }
}
