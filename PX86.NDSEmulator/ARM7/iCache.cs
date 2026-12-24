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
        // Debugger breakpoints by the same region index; read only while any is set.
        public BreakpointEntry*[] RegionBreakpoints = null!;
        internal int BreakpointCount;
        // The breakpoint this processor paused at (null = none): arriving there again on resume
        // runs its opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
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
        public static readonly BreakpointEntry* ARM7_RAM_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.ARM7_BREAKPOINTS);
        public static readonly BreakpointEntry* ARM7_SHARED_WRAM_Breakpoints = ARM7_RAM_Breakpoints + RAM.SIZE_MAIN_RAM / 2;
        public static readonly BreakpointEntry* ARM7_WRAM_Breakpoints = ARM7_SHARED_WRAM_Breakpoints + RAM.SIZE_SHARED_WRAM / 2;
        public static readonly BreakpointEntry* ARM7_BIOS7_Breakpoints = ARM7_WRAM_Breakpoints + RAM.SIZE_ARM7_WRAM / 2;
        public static readonly ICacheEntry* ARM7_VRAM_Cache = ARM7_BIOS7_Cache + RAM.SIZE_ARM7_BIOS / 2;
        public static readonly XCacheEntry* ARM7_VRAM_XCache = ARM7_BIOS7_XCache + RAM.SIZE_ARM7_BIOS / 2;
        public static readonly BreakpointEntry* ARM7_VRAM_Breakpoints = ARM7_BIOS7_Breakpoints + RAM.SIZE_ARM7_BIOS / 2;
        internal static readonly int[] RegionEntries =
        [
            RAM.SIZE_MAIN_RAM / 2, RAM.SIZE_SHARED_WRAM / 2, RAM.SIZE_ARM7_WRAM / 2, 0, RAM.SIZE_ARM7_BIOS / 2, 0, 0, 0, 0, RAM.SIZE_ARM7_VRAM / 2
        ];

        private void InitICache()
        {
            RegionCaches = [ARM7_RAM_Cache, ARM7_SHARED_WRAM_Cache, ARM7_WRAM_Cache, null, ARM7_BIOS7_Cache, null, null, null, null, ARM7_VRAM_Cache];
            RegionXCaches = [ARM7_RAM_XCache, ARM7_SHARED_WRAM_XCache, ARM7_WRAM_XCache, null, ARM7_BIOS7_XCache, null, null, null, null, ARM7_VRAM_XCache];
            RegionBreakpoints = [ARM7_RAM_Breakpoints, ARM7_SHARED_WRAM_Breakpoints, ARM7_WRAM_Breakpoints, null, ARM7_BIOS7_Breakpoints, null, null, null, null, ARM7_VRAM_Breakpoints];
            DecodedPages = new bool[RegionEntries.Length][];
            for (int i = 0; i < RegionEntries.Length; i++)
                DecodedPages[i] = new bool[(RegionEntries[i] + 2047) >> 11];
        }

        private void ClearICache()
        {
            new Span<ICacheEntry>(ARM7_RAM_Cache, MemoryLayout.ARM7_ICACHE_ENTRIES).Clear();
            new Span<XCacheEntry>(ARM7_RAM_XCache, MemoryLayout.ARM7_ICACHE_ENTRIES).Clear();
            ForgetICache();
        }

        // On a reset: the launch cleared the console's memory, and with it every entry. Writing
        // them again would only bring in pages the game may never use.
        private void ForgetICache()
        {
            foreach (bool[] pages in DecodedPages) Array.Clear(pages);
            CacheCounter = RecacheCounter = 0;
        }

        // The ARM7's VRAM banks were remapped: drops what was decoded in them.
        internal void InvalidateICacheVRAM()
        {
            bool[] pages = DecodedPages[TLB.VRAM];
            for (int page = 0; page < pages.Length; page++)
            {
                if (!pages[page]) continue;
                new Span<ICacheEntry>(ARM7_VRAM_Cache + page * 2048, 2048).Clear();
                new Span<XCacheEntry>(ARM7_VRAM_XCache + page * 2048, 2048).Clear();
                pages[page] = false;
            }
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
