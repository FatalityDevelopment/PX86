using ICacheEntry = PX86.R3000A.ICacheEntry;
using GTEAsm = PX86.GTE;
using GeometryProcessor = PX86.PS1Emulator.GTE.GTE;
using PX86.PS1Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS1Emulator.CPU
{
    public unsafe partial class CPU
    {
        public unsafe struct XCacheEntry
        {
            public delegate*<CPU, ref ICacheEntry, int> Exec;
            public delegate*<CPU, GeometryProcessor, ref GTEAsm.ICacheEntry, int> GTEExec;
            public GTEAsm.ICacheEntry GTECache;
        }

        // The caches of the memory being executed, switched together.
        public ICacheEntry* ICache;
        public XCacheEntry* XCache;
        public BreakpointEntry* Breakpoints;
        // Words with a breakpoint set (and TraceBias while the CPU is traced): while it is zero,
        // nothing reads the breakpoint cache.
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;

        // One entry per instruction word of main RAM, then of the BIOS, in UnifiedMemory.
        public static readonly ICacheEntry* CPU_RAM_Cache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.ICACHE);
        public static readonly ICacheEntry* CPU_ROM0_Cache = CPU_RAM_Cache + RAM.SIZE_RAM / 4;

        public static readonly XCacheEntry* CPU_RAM_XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.XCACHE);
        public static readonly XCacheEntry* CPU_ROM0_XCache = CPU_RAM_XCache + RAM.SIZE_RAM / 4;

        // Breakpoints in a cache of their own, read only while any is set (BreakpointCount).
        public static readonly BreakpointEntry* CPU_RAM_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.BREAKPOINTS);
        public static readonly BreakpointEntry* CPU_ROM0_Breakpoints = CPU_RAM_Breakpoints + RAM.SIZE_RAM / 4;

        // Instruction words of the region execution is in (main RAM or the BIOS).
        internal static int ExecWords(uint* ram) => (int)(ram == RAM.MainRAM ? RAM.SIZE_RAM : RAM.SIZE_ROM0) / 4;

        public void InitICache()
        {
            for (int i = 0; i < (int)RAM.SIZE_ROM0 / 4; i++)
                CPU_ROM0_Cache[i].iIndex = i;
            for (int i = 0; i < (int)RAM.SIZE_RAM / 4; i++)
                CPU_RAM_Cache[i].iIndex = i;

            ICache = CPU_ROM0_Cache;
            XCache = CPU_ROM0_XCache;
            Breakpoints = CPU_ROM0_Breakpoints;
        }

        public void InvalidateICacheWrite(int index)
        {
            ref ICacheEntry entry = ref CPU_RAM_Cache[index];
            if (entry.isPolling)
            {
                int start = entry.pollStart, end = entry.pollEnd;
                for (int i = start; i <= end; i++)
                {
                    CPU_RAM_Cache[i].isPolling = false;
                    CPU_RAM_Cache[i].pollStart = CPU_RAM_Cache[i].pollEnd = 0;
                }
            }
            entry.cacheValid = false;
        }
    }
}
