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

        public ICacheEntry*[] RegionCaches = null!;
        public XCacheEntry*[] RegionXCaches = null!;
        // Debugger breakpoints by the same region index; read only while any is set.
        public BreakpointEntry*[] RegionBreakpoints = null!;
        internal int BreakpointCount;
        // The breakpoint this processor paused at (null = none): arriving there again on resume
        // runs its opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        public int CacheCounter, RecacheCounter;
        public bool[][] DecodedPages = null!;

        // This processor's entries in UnifiedMemory: one per halfword of each region.
        public static readonly ICacheEntry* ARM9_RAM_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.ARM9_ICACHE);
        public static readonly XCacheEntry* ARM9_RAM_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.ARM9_XCACHE);
        public static readonly ICacheEntry* ARM9_SHARED_WRAM_Cache = ARM9_RAM_Cache + RAM.SIZE_MAIN_RAM / 2;
        public static readonly XCacheEntry* ARM9_SHARED_WRAM_XCache = ARM9_RAM_XCache + RAM.SIZE_MAIN_RAM / 2;
        public static readonly ICacheEntry* ARM9_BIOS9_Cache = ARM9_SHARED_WRAM_Cache + RAM.SIZE_SHARED_WRAM / 2;
        public static readonly XCacheEntry* ARM9_BIOS9_XCache = ARM9_SHARED_WRAM_XCache + RAM.SIZE_SHARED_WRAM / 2;
        public static readonly ICacheEntry* ARM9_ITCM_Cache = ARM9_BIOS9_Cache + RAM.SIZE_ARM9_BIOS / 2;
        public static readonly XCacheEntry* ARM9_ITCM_XCache = ARM9_BIOS9_XCache + RAM.SIZE_ARM9_BIOS / 2;
        public static readonly BreakpointEntry* ARM9_RAM_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.ARM9_BREAKPOINTS);
        public static readonly BreakpointEntry* ARM9_SHARED_WRAM_Breakpoints = ARM9_RAM_Breakpoints + RAM.SIZE_MAIN_RAM / 2;
        public static readonly BreakpointEntry* ARM9_BIOS9_Breakpoints = ARM9_SHARED_WRAM_Breakpoints + RAM.SIZE_SHARED_WRAM / 2;
        public static readonly BreakpointEntry* ARM9_ITCM_Breakpoints = ARM9_BIOS9_Breakpoints + RAM.SIZE_ARM9_BIOS / 2;
        internal static readonly int[] RegionEntries =
        [
            RAM.SIZE_MAIN_RAM / 2, RAM.SIZE_SHARED_WRAM / 2, 0, RAM.SIZE_ARM9_BIOS / 2, 0, 0, 0, RAM.SIZE_ITCM / 2, 0
        ];

        private void InitICache()
        {
            RegionCaches = [ARM9_RAM_Cache, ARM9_SHARED_WRAM_Cache, null, ARM9_BIOS9_Cache, null, null, null, ARM9_ITCM_Cache, null];
            RegionXCaches = [ARM9_RAM_XCache, ARM9_SHARED_WRAM_XCache, null, ARM9_BIOS9_XCache, null, null, null, ARM9_ITCM_XCache, null];
            RegionBreakpoints = [ARM9_RAM_Breakpoints, ARM9_SHARED_WRAM_Breakpoints, null, ARM9_BIOS9_Breakpoints, null, null, null, ARM9_ITCM_Breakpoints, null];
            DecodedPages = new bool[RegionEntries.Length][];
            for (int i = 0; i < RegionEntries.Length; i++)
                DecodedPages[i] = new bool[(RegionEntries[i] + 2047) >> 11];
        }

        private void ClearICache()
        {
            new Span<ICacheEntry>(ARM9_RAM_Cache, MemoryLayout.ARM9_ICACHE_ENTRIES).Clear();
            new Span<XCacheEntry>(ARM9_RAM_XCache, MemoryLayout.ARM9_ICACHE_ENTRIES).Clear();
            ForgetICache();
        }

        // On a reset: the launch cleared the console's memory, and with it every entry. Writing
        // them again would only bring in pages the game may never use.
        private void ForgetICache()
        {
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
