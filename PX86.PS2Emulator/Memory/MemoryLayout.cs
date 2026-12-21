using EeCpu = global::PX86.PS2Emulator.EE.EE;
using IopCpu = global::PX86.PS2Emulator.IOP.IOP;

namespace PX86.PS2Emulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    // The ROMs, the NVM, the HLE page, the device registers and the VUs' own memories stay
    // outside it: the ROMs are read once per selected file and the rest is set up by Init.
    public static unsafe class MemoryLayout
    {
        public const uint EE = 0;
        public const uint IOP = (EE + RAM.SIZE_EE + 63) & ~63u;
        public const uint EE_EXPANSION_RAM = (IOP + RAM.SIZE_IOP + 63) & ~63u;
        public const uint GS_LOCAL = (EE_EXPANSION_RAM + RAM.SIZE_EE_EXPANSION_RAM + 63) & ~63u;
        public const uint SPU2_RAM = (GS_LOCAL + RAM.SIZE_GS_LOCAL + 63) & ~63u;
        public const uint DEV9 = (SPU2_RAM + RAM.SIZE_SPU2_RAM + 63) & ~63u;
        public const uint EE_SCRATCHPAD = (DEV9 + RAM.SIZE_DEV9 + 63) & ~63u;
        public const uint IOP_SCRATCHPAD = (EE_SCRATCHPAD + RAM.SIZE_EE_SCRATCHPAD + 63) & ~63u;
        public const uint PS1_EXPANSION = (IOP_SCRATCHPAD + RAM.SIZE_IOP_SCRATCHPAD + 63) & ~63u;
        public const uint KSEG3 = (PS1_EXPANSION + RAM.SIZE_PS1_EXPANSION + 63) & ~63u;
        public const uint _0BC1 = (KSEG3 + RAM.SIZE_KSEG3 + 63) & ~63u;
        public const uint IOP_KSEG3 = (_0BC1 + RAM.SIZE_0BC1 + 63) & ~63u;
        public const uint IOP_ISC = (IOP_KSEG3 + RAM.SIZE_IOP_KSEG3 + 63) & ~63u;

        // One entry per word the EE (main RAM, expansion RAM, ROM0) and the IOP (RAM, ROM0) can
        // execute: the recompilers' and the breakpoints' caches.
        public const uint EE_ICACHE_ENTRIES = (RAM.SIZE_EE + RAM.SIZE_EE_EXPANSION_RAM + RAM.SIZE_ROM0) / 4;
        public const uint IOP_ICACHE_ENTRIES = (RAM.SIZE_IOP + RAM.SIZE_ROM0) / 4;
        public const uint EE_JIT_ICACHE = (IOP_ISC + RAM.SIZE_IOP_ISC + 63) & ~63u;
        public static readonly uint EE_JIT_XCACHE = After(EE_JIT_ICACHE, EE_ICACHE_ENTRIES, sizeof(EeCpu.JitICacheEntry));
        public static readonly uint EE_BREAKPOINTS = After(EE_JIT_XCACHE, EE_ICACHE_ENTRIES, sizeof(EeCpu.JitXCacheEntry));
        public static readonly uint IOP_JIT_ICACHE = After(EE_BREAKPOINTS, EE_ICACHE_ENTRIES, sizeof(EeCpu.BreakpointEntry));
        public static readonly uint IOP_BREAKPOINTS = After(IOP_JIT_ICACHE, IOP_ICACHE_ENTRIES, sizeof(IopCpu.JitICacheEntry));

        // The interpreters' caches are not part of the section: each CPU allocates its own
        // while it interprets (InterpreterCacheMemory).
        public static readonly nuint TOTAL = Page(After(IOP_BREAKPOINTS, IOP_ICACHE_ENTRIES, sizeof(IopCpu.BreakpointEntry)));

        private static uint After(uint start, uint entries, int size) => (start + entries * (uint)size + 63) & ~63u;
        private static uint Page(uint offset) => (offset + 4095) & ~4095u;
    }
}
