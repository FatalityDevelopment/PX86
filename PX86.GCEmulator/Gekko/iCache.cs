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

        public ICacheEntry[] ICache = null!;
        public XCacheEntry[] XCache = null!;

        // Instruction and dispatch caches are pinned once during Init(). The
        // currently mapped backing selects these pointers on page transitions;
        // no managed-array lookup is required for ordinary instruction fetch.
        private GCHandle ramInstructionPin, romInstructionPin, lockedInstructionPin;
        private GCHandle ramExecutionPin, romExecutionPin, lockedExecutionPin;
        private ICacheEntry* ramInstructionPointer, romInstructionPointer, lockedInstructionPointer;
        private XCacheEntry* ramExecutionPointer, romExecutionPointer, lockedExecutionPointer;
        private uint* selectedCodePointer;
        private ICacheEntry* selectedInstructionPointer;
        private XCacheEntry* selectedExecutionPointer;
        private uint selectedCodeLength;

        internal nint NativeICachePointer(int backingIndex) => backingIndex switch
        {
            0 => (nint)ramInstructionPointer,
            1 => (nint)romInstructionPointer,
            4 => (nint)lockedInstructionPointer,
            _ => 0
        };

        public ICacheEntry[][] RegionCaches = null!;
        public XCacheEntry[][] RegionXCaches = null!;

        // One decoded entry and execution pointer per physical instruction word.
        // Effective-address aliases select these same arrays after translation.
        public readonly ICacheEntry[] GEKKO_RAM_Cache = new ICacheEntry[RAM.SIZE_MAIN_RAM / 4];
        public readonly ICacheEntry[] GEKKO_ROM_Cache = new ICacheEntry[RAM.SIZE_IPL / 4];
        public readonly ICacheEntry[] GEKKO_LOCKED_Cache = new ICacheEntry[RAM.SIZE_LOCKED_CACHE / 4];

        public readonly XCacheEntry[] GEKKO_RAM_XCache = new XCacheEntry[RAM.SIZE_MAIN_RAM / 4];
        public readonly XCacheEntry[] GEKKO_ROM_XCache = new XCacheEntry[RAM.SIZE_IPL / 4];
        public readonly XCacheEntry[] GEKKO_LOCKED_XCache = new XCacheEntry[RAM.SIZE_LOCKED_CACHE / 4];
    }
}
