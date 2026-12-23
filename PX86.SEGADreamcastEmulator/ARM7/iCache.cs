using PX86.SEGADreamcastEmulator.ARM7.Recompiler;
using PX86.SEGADreamcastEmulator.Memory;
using ICacheEntry = PX86.ARMv3.ICacheEntry;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        public struct XCacheEntry
        {
            public delegate* managed<ARM7, ref ICacheEntry, int> Exec;
            public uint Raw;        // the word decoded; wave memory is compared with it at every fetch
            public ushort Passes;   // bit NZCV set: the condition passes for those flags
            public ushort Clocks;   // ARM7DI S/N/I clocks when executed (+2 when R15 is written)
        }

        // The ARM fetches only from wave memory: one decode slot per word.
        public readonly ICacheEntry* ICache = (ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.ARM7_ICACHE);
        public readonly XCacheEntry* XCache = (XCacheEntry*)(UnifiedMemory.Base + MemoryLayout.ARM7_XCACHE);
        // Debugger breakpoints, one per word (an opcode with one is the interpreter's).
        public readonly BreakpointEntry* Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.ARM7_BREAKPOINTS);
        // Opcodes with a breakpoint set: while there are none, nothing reads the breakpoint cache.
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        // An execution trace reads this CPU (Debugger.TraceExecution): it counts in
        // BreakpointCount, and the CPU interprets.
        internal bool Traced;
        public long DecodeCount { get; private set; }

        // Words per 4 KB page; the pages something was decoded in.
        internal const int CachePageEntries = 1024;
        private readonly byte[] decodedPages = new byte[(RAM.SIZE_AICA_RAM >> 2) / CachePageEntries];

        // Drops everything decoded and compiled.
        public void ClearICache()
        {
            for (int page = 0; page < decodedPages.Length; page++)
            {
                if (decodedPages[page] == 0) continue;
                decodedPages[page] = 0;
                new Span<ICacheEntry>(ICache + page * CachePageEntries, CachePageEntries).Clear();
                new Span<XCacheEntry>(XCache + page * CachePageEntries, CachePageEntries).Clear();
            }
            JITx86_ARM7.ReleaseResetState();
            DecodeCount = 0;
        }

        // Wave memory was written: compiled code of those bytes goes. The interpreter needs
        // nothing (it compares every word it fetches).
        internal void InvalidateCacheRange(uint byteOffset, uint bytes) => JITx86_ARM7.InvalidateRange(byteOffset, bytes);
    }
}
