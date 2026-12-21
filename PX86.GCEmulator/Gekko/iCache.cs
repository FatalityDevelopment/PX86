using PX86.GCEmulator.Memory;
using System.Runtime.InteropServices;
using ICacheEntry = PX86.Gekko.ICacheEntry;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        public struct XCacheEntry
        {
            public delegate* managed<Gekko, ref ICacheEntry, int> Exec;
        }

        public ICacheEntry* ICache;
        public XCacheEntry* XCache;

        // The currently mapped backing selects these pointers on page transitions.
        private uint* selectedCodePointer;
        private ICacheEntry* selectedInstructionPointer;
        private XCacheEntry* selectedExecutionPointer;
        private uint selectedCodeLength;

        internal nint NativeICachePointer(int backingIndex) => backingIndex switch
        {
            0 => (nint)GEKKO_RAM_Cache,
            1 => (nint)GEKKO_ROM_Cache,
            4 => (nint)GEKKO_LOCKED_Cache,
            _ => 0
        };

        public ICacheEntry*[] RegionCaches = null!;
        public XCacheEntry*[] RegionXCaches = null!;

        // One decoded entry and execution pointer per physical instruction word.
        // Effective-address aliases select these same arrays after translation.
        public readonly ICacheEntry* GEKKO_RAM_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_ICACHE);
        public readonly ICacheEntry* GEKKO_ROM_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_ICACHE) + RAM.SIZE_MAIN_RAM / 4;
        public readonly ICacheEntry* GEKKO_LOCKED_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_ICACHE) + (RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL) / 4;

        public readonly XCacheEntry* GEKKO_RAM_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_XCACHE);
        public readonly XCacheEntry* GEKKO_ROM_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_XCACHE) + RAM.SIZE_MAIN_RAM / 4;
        public readonly XCacheEntry* GEKKO_LOCKED_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_XCACHE) + (RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL) / 4;

        // Every compiled head and decoded instruction goes (the three caches are one range).
        internal void ClearInstructionCaches() =>
            new Span<ICacheEntry>(GEKKO_RAM_Cache, MemoryLayout.GEKKO_ICACHE_ENTRIES).Clear();
    }
}
