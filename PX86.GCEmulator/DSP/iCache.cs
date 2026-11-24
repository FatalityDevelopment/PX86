using PX86.GCEmulator.Memory;
using System.Runtime.InteropServices;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        public struct XCacheEntry
        {
            public delegate* managed<DSP, ref ICacheEntry, int> Exec;
            public delegate* managed<DSP, ref ICacheEntry, ref ExtensionResult, int> ExtensionExec;
        }

        // Separate physical instruction RAM and ROM caches. Data RAM has no
        // executable aliases on the DSP's Harvard buses.
        public readonly ICacheEntry[] DSP_RAM_Cache = new ICacheEntry[RAM.SIZE_DSP_IRAM / 2];
        public readonly ICacheEntry[] DSP_ROM_Cache = new ICacheEntry[RAM.SIZE_DSP_IROM / 2];
        public readonly XCacheEntry[] DSP_RAM_XCache = new XCacheEntry[RAM.SIZE_DSP_IRAM / 2];
        public readonly XCacheEntry[] DSP_ROM_XCache = new XCacheEntry[RAM.SIZE_DSP_IROM / 2];
        // Permanent pins for the interpreter's indexed instruction and dispatch
        // caches. These are allocated once at Init(), not per DSP instruction.
        private GCHandle ramInstructionPin, romInstructionPin;
        private GCHandle ramExecutionPin, romExecutionPin;
        internal ICacheEntry* ramInstructions, romInstructions;
        private XCacheEntry* ramExecutors, romExecutors;

        public ICacheEntry[][] RegionCaches = null!;
        public XCacheEntry[][] RegionXCaches = null!;
    }
}
