using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;
using ICacheEntry = PX86.SH4.ICacheEntry;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        public struct XCacheEntry
        {
            public delegate* managed<SH4, ref ICacheEntry, int> Exec;
            // UBC instruction break armed on this opcode.
            public byte UserBreak;
            // The head block's pooled code place, plus one (0 = none), and its list of further
            // versions (other modes, JITx86.BlockVersions), plus one.
            public int PoolSlot;
            public int VersionList;
            // RuntimeState.Mode the active version was compiled for.
            public uint Mode;
            // The bits of it the version depends on.
            public uint ModeMask;
        }

        // UBC instruction breaks are armed.
        private bool userBreaksArmed;
        public bool UserBreaksArmed
        {
            get => userBreaksArmed;
            set { userBreaksArmed = value; runState->ChainStop = true; }
        }

        public ICacheEntry* ICache;
        public XCacheEntry* XCache;
        public BreakpointEntry* Breakpoints;
        // Opcodes with a breakpoint set: while there are none, nothing reads the breakpoint cache.
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        // An execution trace reads this CPU (Debugger.TraceExecution): it counts in
        // BreakpointCount, and the CPU interprets.
        internal bool Traced;
        // The traced instruction a memory watch stopped before its access (1 = none): it runs
        // again on resume, and is recorded once.
        internal uint TraceStop = 1;

        private void TraceInstruction()
        {
            uint pc = Position;
            if (pc != TraceStop) Program.instance?.Grpc.Executed(0, pc);
            TraceStop = 1;
        }
        internal ushort* execRAM;

        // One entry per halfword of each region, in UnifiedMemory.
        public readonly ICacheEntry* SH4_BIOS_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_ICACHE);
        public readonly ICacheEntry* SH4_FLASH_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_ICACHE) + RAM.SIZE_BIOS / 2;
        public readonly ICacheEntry* SH4_MAIN_RAM_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_ICACHE) + (RAM.SIZE_BIOS + RAM.SIZE_FLASH) / 2;
        public readonly ICacheEntry* SH4_AICA_RAM_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_ICACHE) + (RAM.SIZE_BIOS + RAM.SIZE_FLASH + RAM.SIZE_MAIN_RAM) / 2;

        public readonly XCacheEntry* SH4_BIOS_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_XCACHE);
        public readonly XCacheEntry* SH4_FLASH_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_XCACHE) + RAM.SIZE_BIOS / 2;
        public readonly XCacheEntry* SH4_MAIN_RAM_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_XCACHE) + (RAM.SIZE_BIOS + RAM.SIZE_FLASH) / 2;
        public readonly XCacheEntry* SH4_AICA_RAM_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_XCACHE) + (RAM.SIZE_BIOS + RAM.SIZE_FLASH + RAM.SIZE_MAIN_RAM) / 2;

        // Debugger breakpoints, one per halfword of each region (an opcode with one is the
        // interpreter's).
        public readonly BreakpointEntry* SH4_BIOS_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_BREAKPOINTS);
        public readonly BreakpointEntry* SH4_FLASH_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_BREAKPOINTS) + RAM.SIZE_BIOS / 2;
        public readonly BreakpointEntry* SH4_MAIN_RAM_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_BREAKPOINTS) + (RAM.SIZE_BIOS + RAM.SIZE_FLASH) / 2;
        public readonly BreakpointEntry* SH4_AICA_RAM_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.SH4_BREAKPOINTS) + (RAM.SIZE_BIOS + RAM.SIZE_FLASH + RAM.SIZE_MAIN_RAM) / 2;

        // By TLB region. Emitted code addresses the instruction caches by these pointers.
        public ICacheEntry*[] ICachePtrs = [];
        internal ICacheEntry*[] RegionCaches => ICachePtrs;
        internal XCacheEntry*[] RegionXCaches = [];
        internal BreakpointEntry*[] RegionBreakpoints = [];
        internal static readonly int[] RegionEntries =
            [0, RAM.SIZE_BIOS / 2, RAM.SIZE_FLASH / 2, RAM.SIZE_MAIN_RAM / 2, RAM.SIZE_AICA_RAM / 2];
        public long DecodeCount { get; private set; }

        private void InitICache()
        {
            ICachePtrs = [null, SH4_BIOS_Cache, SH4_FLASH_Cache, SH4_MAIN_RAM_Cache, SH4_AICA_RAM_Cache];
            RegionXCaches = [null, SH4_BIOS_XCache, SH4_FLASH_XCache, SH4_MAIN_RAM_XCache, SH4_AICA_RAM_XCache];
            RegionBreakpoints = [null, SH4_BIOS_Breakpoints, SH4_FLASH_Breakpoints, SH4_MAIN_RAM_Breakpoints, SH4_AICA_RAM_Breakpoints];
        }

        // Every page something was decoded in (pageMayHoldCode on its first entry); the rest are
        // still zero. Breakpoint and UBC marks outside them are released by their owners.
        public void ClearICache()
        {
            for (int region = 1; region < RegionCaches.Length; region++)
            {
                ICacheEntry* cache = RegionCaches[region];
                for (int page = 0; page < RegionEntries[region]; page += CachePageEntries)
                    if (cache[page].pageMayHoldCode != 0)
                    {
                        new Span<ICacheEntry>(cache + page, CachePageEntries).Clear();
                        new Span<XCacheEntry>(RegionXCaches[region] + page, CachePageEntries).Clear();
                    }
            }
            JITx86.ReleaseResetState();
            DecodeCount = 0;
        }

        // Entries per 4 KB page of guest code.
        public const int CachePageEntries = 2048;

        // Memory changed underneath the decoded code (DMA, a loader): entries and the blocks
        // that own them go. byteOffset is relative to the region's start.
        public void InvalidateCacheRange(int region, uint byteOffset, int byteCount) =>
            JITx86.InvalidateOverlappingBlocksForWrite(region, (int)(byteOffset >> 1), (int)((byteOffset & 1u) + (uint)byteCount + 1u >> 1));

        // Emitted register jumps change region by RuntimeState alone; managed code that
        // decodes or compiles takes the matching arrays up here.
        internal void SelectRegion()
        {
            int region = runState->Region;
            if (region == 0 || ICache == RegionCaches[region])
                return;
            ICache = RegionCaches[region];
            XCache = RegionXCaches[region];
            Breakpoints = RegionBreakpoints[region];
            execRAM = region switch
            {
                TLB.REGION_BIOS => tlb.physical[0x00000].mem16, TLB.REGION_FLASH => tlb.physical[0x00200].mem16,
                TLB.REGION_MAIN_RAM => tlb.physical[0x0C000].mem16, _ => tlb.physical[0x00800].mem16
            };
        }
    }
}
