using PX86.PS2Emulator.EE;
using ICacheEntry = global::PX86.R3000A.ICacheEntry;
using PX86.PS2Emulator.IOP.Recompiler;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        // As the EE's (EE/iCache.cs): the interpreter's decoded instructions and handlers, the
        // recompiler's per-word state, and the breakpoints, each in a cache of its own.
        public unsafe struct XCacheEntry
        {
            public delegate*<IOP, ref ICacheEntry, int> Exec;
        }

        // Emitted code reads these through the offsets in JITx86_R3000A.
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        public unsafe struct JitICacheEntry
        {
            // Compiled code may be anywhere in the address space: the full pointer.
            [FieldOffset(0)] public IntPtr x86DelegatePtr;
            [FieldOffset(8)] public bool cacheValid;
            [FieldOffset(9)] public bool cantJIT; // zero, as the launch clear leaves it: may be compiled
            [FieldOffset(10)] public bool isBlockHead;
            [FieldOffset(11)] public bool isBlockJit;
            // The word's owner list as an offset into the owner pool, with the flags below in
            // its low four bits (OwnerStore.List/Word).
            [FieldOffset(12)] public uint OwnersAndFlags;

            // The heads whose blocks hold this word, so a write to it can drop them. The list
            // keeps its own count.
            public int* blockOwners
            {
                readonly get => JITx86_R3000A.IopOwners.List(OwnersAndFlags);
                set => OwnersAndFlags = JITx86_R3000A.IopOwners.Word(value) | (OwnersAndFlags & JITx86.OwnerStore.FlagBits);
            }
            public int ownerCount
            {
                readonly get => JITx86.OwnerStore.Count(blockOwners);
                set { int* list = blockOwners; if (list != null) list[-1] = value; }
            }

            internal const uint FlagPolling = 1;
            public bool isPolling
            {
                readonly get => (OwnersAndFlags & FlagPolling) != 0;
                set => OwnersAndFlags = value ? OwnersAndFlags | FlagPolling : OwnersAndFlags & ~FlagPolling;
            }
        }

        // The caches of the memory being executed, switched together (SelectCaches).
        public ICacheEntry* ICache;
        public XCacheEntry* XCache;
        public JitICacheEntry* JitICache;
        public BreakpointEntry* Breakpoints;
        // Words with a breakpoint set: while there are none, nothing reads the breakpoint cache.
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        // The interpreter's caches, one allocation: every region's decoded entries, then their
        // handlers. Null while the IOP is recompiled.
        private static byte* interpreterBlock;
        private static readonly nuint InterpreterICacheBytes = (nuint)MemoryLayout.IOP_ICACHE_ENTRIES * (nuint)sizeof(ICacheEntry);
        internal bool InterpreterCachesLive => interpreterBlock != null;

        // As the EE's: the interpreter's caches exist only while the IOP interprets.
        internal void SetInterpreterCaches(bool interpreting)
        {
            if (interpreting == (interpreterBlock != null))
                return;
            if (interpreting)
                interpreterBlock = InterpreterCacheMemory.Allocate(InterpreterICacheBytes + (nuint)MemoryLayout.IOP_ICACHE_ENTRIES * (nuint)sizeof(XCacheEntry));
            else
            {
                InterpreterCacheMemory.Free(interpreterBlock);
                interpreterBlock = null;
            }
            ICacheEntry* decoded = (ICacheEntry*)interpreterBlock;
            XCacheEntry* handlers = interpreterBlock != null ? (XCacheEntry*)(interpreterBlock + InterpreterICacheBytes) : null;
            IOP_RAM_Cache = decoded;
            IOP_ROM0_Cache = decoded != null ? decoded + RAM.SIZE_IOP / 4 : null;
            IOP_RAM_XCache = handlers;
            IOP_ROM0_XCache = handlers != null ? handlers + RAM.SIZE_IOP / 4 : null;
            if (execRAM == null || !SelectCaches(execRAM))
            {
                ICache = null;
                XCache = null;
            }
        }

        private static T* Section<T>(uint section, uint firstWord) where T : unmanaged => (T*)(UnifiedMemory.Base + section) + firstWord;

        public ICacheEntry* IOP_RAM_Cache;
        public ICacheEntry* IOP_ROM0_Cache;
        public XCacheEntry* IOP_RAM_XCache;
        public XCacheEntry* IOP_ROM0_XCache;
        public JitICacheEntry* IOP_RAM_JitCache = Section<JitICacheEntry>(MemoryLayout.IOP_JIT_ICACHE, 0);
        public JitICacheEntry* IOP_ROM0_JitCache = Section<JitICacheEntry>(MemoryLayout.IOP_JIT_ICACHE, RAM.SIZE_IOP / 4);
        public BreakpointEntry* IOP_RAM_Breakpoints = Section<BreakpointEntry>(MemoryLayout.IOP_BREAKPOINTS, 0);
        public BreakpointEntry* IOP_ROM0_Breakpoints = Section<BreakpointEntry>(MemoryLayout.IOP_BREAKPOINTS, RAM.SIZE_IOP / 4);

        internal bool SelectCaches(uint* ram)
        {
            if (ram == RAM.IOP)
            {
                ICache = IOP_RAM_Cache; XCache = IOP_RAM_XCache; JitICache = IOP_RAM_JitCache; Breakpoints = IOP_RAM_Breakpoints;
            }
            else if (ram == RAM.ROM0)
            {
                ICache = IOP_ROM0_Cache; XCache = IOP_ROM0_XCache; JitICache = IOP_ROM0_JitCache; Breakpoints = IOP_ROM0_Breakpoints;
            }
            else
                return false;
            return true;
        }

        private static int RegionEntries<T>(T* cache, T* ram) where T : unmanaged =>
            cache == null ? 0 : (int)((cache == ram ? RAM.SIZE_IOP : RAM.SIZE_ROM0) / 4);
        internal static int Entries(ICacheEntry* cache) => RegionEntries(cache, (ICacheEntry*)interpreterBlock);
        internal static int Entries(XCacheEntry* cache) => RegionEntries(cache, interpreterBlock != null ? (XCacheEntry*)(interpreterBlock + InterpreterICacheBytes) : null);
        internal static int Entries(JitICacheEntry* cache) => RegionEntries(cache, (JitICacheEntry*)(UnifiedMemory.Base + MemoryLayout.IOP_JIT_ICACHE));

        // Empty entries are zero, as at launch: the pages go back until code is decoded again.
        public unsafe void ResetCache(JitICacheEntry* iCache)
        {
            int count = Entries(iCache);
            for (int i = 0; i < count; i++)
                Recompiler.JITx86_R3000A.IopOwners.Free(iCache[i].blockOwners);
            UnifiedMemory.Clear(iCache, (nuint)count * (nuint)sizeof(JitICacheEntry));
        }
        public unsafe void ResetCache(ICacheEntry* iCache, XCacheEntry* xCache)
        {
            if (iCache == null) return;
            int count = Entries(iCache);
            UnifiedMemory.Clear(iCache, (nuint)count * (nuint)sizeof(ICacheEntry));
            UnifiedMemory.Clear(xCache, (nuint)count * (nuint)sizeof(XCacheEntry));
        }

        // Write-invalidation always targets the cache that owns the WRITTEN memory,
        // never the currently-executing memory. Stores only ever hit IOP RAM (ROM0 is
        // read-only), so the default backing is RAM.IOP — not execRAM, which would
        // wrongly invalidate the ROM0 cache whenever a ROM0/BIOS block writes RAM.
        public void InvalidateICacheWrite(int index, uint* backing = null)
        {
            if (backing == null)
                backing = RAM.IOP;

            JITx86_R3000A.InvalidateOverlappingBlocksForWrite(this, backing, index, 1);
        }

        public void InvalidateICacheWriteRange(int start, int wordCount, uint* backing = null)
        {
            if (wordCount <= 0)
                return;

            if (backing == null)
                backing = RAM.IOP;

            JITx86_R3000A.InvalidateOverlappingBlocksForWrite(this, backing, start, wordCount);
        }
    }
}
