using PX86;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.VU.VU0;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;


namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        // Three caches per word of executable memory, each used only by its owner:
        //   Interpreter  ICache/XCache: the decoded instruction and its handler. Allocated only
        //                while the EE interprets (SetInterpreterCaches); null otherwise.
        //   Recompiler   JitICacheEntry: what compiled code and the recompiler keep per word. The decode it compiles from is its own (DecodedOps).
        //   Breakpoints  read by the interpreter, and by the recompiler while it compiles.

        public unsafe struct XCacheEntry
        {
            public delegate*<EE, ref R5900.ICacheEntry, int> Exec;
            public delegate*<EE, VU0, ref R5900.ICacheEntry, int> MacroExec;
        }

        // Emitted code reads these through the Offset/EntrySize constants in JITx86. The four
        // dispatch gates stay adjacent: compiled exits compare them as one dword.
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        public unsafe struct JitICacheEntry
        {
            // Compiled code may be anywhere in the address space: the full pointer.
            [FieldOffset(0)] public IntPtr x86DelegatePtr;
            [FieldOffset(8)] public bool cacheValid;
            // Bit 0: cantJIT. EnterBits: what entering the word does to the EE's polling mode:
            // EnterPolling sets it, EnterKeep leaves it as it is, neither clears it. Zero, as the
            // launch clear leaves it: may be compiled, and is no polling loop.
            [FieldOffset(9)] public byte EntryState;
            [FieldOffset(10)] public bool isBlockHead;
            [FieldOffset(11)] public bool isBlockJit;
            // The word's owner list as an offset into the owner pool, with the flags below in
            // its low four bits (OwnerStore.List/Word).
            [FieldOffset(12)] public uint OwnersAndFlags;

            // The heads whose blocks hold this word, so a write to it can drop them. The list
            // keeps its own count.
            public int* blockOwners
            {
                readonly get => JITx86.EeOwners.List(OwnersAndFlags);
                set => OwnersAndFlags = JITx86.EeOwners.Word(value) | (OwnersAndFlags & JITx86.OwnerStore.FlagBits);
            }
            public int ownerCount
            {
                readonly get => JITx86.OwnerStore.Count(blockOwners);
                set { int* list = blockOwners; if (list != null) list[-1] = value; }
            }

            internal const uint FlagPageMayHoldCode = 4, FlagCallee = 8;
            internal const int EnterShift = 1, EnterBits = 3 << EnterShift;
            private const int EnterPolling = 1 << EnterShift, EnterKeep = 2 << EnterShift;

            public bool cantJIT
            {
                readonly get => (EntryState & 1) != 0;
                set => EntryState = (byte)((EntryState & ~1) | (value ? 1 : 0));
            }
            public bool isPolling
            {
                readonly get => (EntryState & EnterBits) == EnterPolling;
                set => EntryState = (byte)((EntryState & ~EnterBits) |
                    (value ? EnterPolling : (OwnersAndFlags & FlagCallee) != 0 ? EnterKeep : 0));
            }
            // A routine a through-call polling loop calls (EE X86BlockScanner). Entering it
            // leaves the EE's polling mode as it is -- on from the loop, off from anywhere else
            // -- where an ordinary entry sets it from isPolling. A callee that is a polling loop
            // itself is entered as one.
            public void MarkPollCallee()
            {
                OwnersAndFlags |= FlagCallee;
                if (!isPolling) EntryState |= EnterKeep;
            }
            // On the first entry of each 1024-entry (4 KB) page only: set once any entry of
            // the page has been cacheValid. Never cleared but by clearing the whole cache, so
            // a page with it clear holds no valid entry (the EE stores' code test skips it).
            public readonly bool pageMayHoldCode => (OwnersAndFlags & FlagPageMayHoldCode) != 0;
            public void MarkPageMayHoldCode() => OwnersAndFlags |= FlagPageMayHoldCode;
        }

        // The caches of the memory being executed, switched together (SelectCaches).
        public R5900.ICacheEntry* ICache;
        public XCacheEntry* XCache;
        public JitICacheEntry* JitICache;
        public BreakpointEntry* Breakpoints;
        // Words with a breakpoint set: while there are none, nothing reads the breakpoint cache.
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;

        private const uint ROM0_FIRST = 0, RAM_FIRST = RAM.SIZE_ROM0 / 4, EXPANSION_FIRST = (RAM.SIZE_ROM0 + RAM.SIZE_EE) / 4;

        private static T* Section<T>(uint section, uint firstWord) where T : unmanaged => (T*)(UnifiedMemory.Base + section) + firstWord;

        // ROM0 Caching
        public R5900.ICacheEntry* EE_ROM0_Cache;
        public XCacheEntry* EE_ROM0_XCache;
        public JitICacheEntry* EE_ROM0_JitCache = Section<JitICacheEntry>(MemoryLayout.EE_JIT_ICACHE, ROM0_FIRST);
        public BreakpointEntry* EE_ROM0_Breakpoints = Section<BreakpointEntry>(MemoryLayout.EE_BREAKPOINTS, ROM0_FIRST);

        // RAM Caching
        public R5900.ICacheEntry* EE_RAM_Cache;
        public XCacheEntry* EE_RAM_XCache;
        public JitICacheEntry* EE_RAM_JitCache = Section<JitICacheEntry>(MemoryLayout.EE_JIT_ICACHE, RAM_FIRST);
        public BreakpointEntry* EE_RAM_Breakpoints = Section<BreakpointEntry>(MemoryLayout.EE_BREAKPOINTS, RAM_FIRST);

        // Expansion Caching
        public R5900.ICacheEntry* EE_EXPANSION_Cache;
        public XCacheEntry* EE_EXPANSION_XCache;
        public JitICacheEntry* EE_EXPANSION_JitCache = Section<JitICacheEntry>(MemoryLayout.EE_JIT_ICACHE, EXPANSION_FIRST);
        public BreakpointEntry* EE_EXPANSION_Breakpoints = Section<BreakpointEntry>(MemoryLayout.EE_BREAKPOINTS, EXPANSION_FIRST);

        public unsafe VectorUnit_Registers* vu0RegistersPtr;

        public unsafe JITx86.EEJitContext* x86CtxPtr;


        // The caches hold this session's entries: from a launch's reset until Stop. Outside it
        // another console may be using the memory, so nothing walks or clears them.
        internal bool CachesLive;
        // The interpreter's caches, one allocation: every region's decoded entries, then their
        // handlers. Null while the EE is recompiled.
        private static byte* interpreterBlock;
        private static readonly nuint InterpreterICacheBytes = (nuint)MemoryLayout.EE_ICACHE_ENTRIES * (nuint)sizeof(R5900.ICacheEntry);
        internal bool InterpreterCachesLive => interpreterBlock != null;

        // The execution mode's caches (LoadSettings, where the mode is set, and a fresh launch,
        // which passes false first for empty ones): the interpreter's exist only while it runs.
        internal void SetInterpreterCaches(bool interpreting)
        {
            if (interpreting == (interpreterBlock != null))
                return;
            if (interpreting)
                interpreterBlock = InterpreterCacheMemory.Allocate(InterpreterICacheBytes + (nuint)MemoryLayout.EE_ICACHE_ENTRIES * (nuint)sizeof(XCacheEntry));
            else
            {
                InterpreterCacheMemory.Free(interpreterBlock);
                interpreterBlock = null;
            }
            R5900.ICacheEntry* decoded = (R5900.ICacheEntry*)interpreterBlock;
            XCacheEntry* handlers = interpreterBlock != null ? (XCacheEntry*)(interpreterBlock + InterpreterICacheBytes) : null;
            EE_ROM0_Cache = decoded != null ? decoded + ROM0_FIRST : null;
            EE_RAM_Cache = decoded != null ? decoded + RAM_FIRST : null;
            EE_EXPANSION_Cache = decoded != null ? decoded + EXPANSION_FIRST : null;
            EE_ROM0_XCache = handlers != null ? handlers + ROM0_FIRST : null;
            EE_RAM_XCache = handlers != null ? handlers + RAM_FIRST : null;
            EE_EXPANSION_XCache = handlers != null ? handlers + EXPANSION_FIRST : null;
            if (execRAM == null || !SelectCaches(execRAM))
            {
                ICache = null;
                XCache = null;
            }
        }

        // Every cache of the memory 'ram' holds, for the interpreter, the recompiler and the
        // emitted dispatcher (RuntimeState.ICachePtr) alike. False for memory that has none.
        internal bool SelectCaches(uint* ram)
        {
            if (ram == RAM.EE)
            {
                ICache = EE_RAM_Cache; XCache = EE_RAM_XCache; Breakpoints = EE_RAM_Breakpoints;
                JitICache = EE_RAM_JitCache;
            }
            else if (ram == RAM.ROM0)
            {
                ICache = EE_ROM0_Cache; XCache = EE_ROM0_XCache; Breakpoints = EE_ROM0_Breakpoints;
                JitICache = EE_ROM0_JitCache;
            }
            else if (ram == RAM.EE_EXPANSION_RAM)
            {
                ICache = EE_EXPANSION_Cache; XCache = EE_EXPANSION_XCache; Breakpoints = EE_EXPANSION_Breakpoints;
                JitICache = EE_EXPANSION_JitCache;
            }
            else
                return false;
            if (runState != null)
            {
                runState->ICachePtr = (IntPtr)JitICache;
                // The region compiled code runs in: a register jump out of it switches caches.
                runState->OldRam = (byte)(ram == RAM.EE ? 1 : ram == RAM.ROM0 ? 0 : 2);
            }
            return true;
        }

        private static int RegionEntries<T>(T* cache, T* first) where T : unmanaged
        {
            if (cache == null) return 0;
            long word = cache - first;
            return (int)(word == RAM_FIRST ? RAM.SIZE_EE / 4 : word == ROM0_FIRST ? RAM.SIZE_ROM0 / 4 : RAM.SIZE_EE_EXPANSION_RAM / 4);
        }
        internal static int Entries(R5900.ICacheEntry* cache) => RegionEntries(cache, (R5900.ICacheEntry*)interpreterBlock);
        internal static int Entries(JitICacheEntry* cache) => RegionEntries(cache, (JitICacheEntry*)(UnifiedMemory.Base + MemoryLayout.EE_JIT_ICACHE));

        // Each compiled head's pooled code place, by its word's number over all three memories
        // (compile and reset only: compiled code never reads it).
        private static readonly System.Collections.Generic.Dictionary<int, int> codePlaces = new(1 << 15);
        private static int Word(JitICacheEntry* entry) => (int)(entry - (JitICacheEntry*)(UnifiedMemory.Base + MemoryLayout.EE_JIT_ICACHE));
        internal static int CodePlace(JitICacheEntry* head) => codePlaces.TryGetValue(Word(head), out int place) ? place : -1;
        internal static void ForgetCodePlaces() => codePlaces.Clear();
        internal static void SetCodePlace(JitICacheEntry* head, int place) => codePlaces[Word(head)] = place;

        // Empty entries are zero, as at launch, in every cache: the pages go back until code is
        // decoded again. Breakpoints stay set.
        public unsafe void ResetCache(JitICacheEntry* iCache)
        {
            int count = Entries(iCache);
            for (int i = 0; i < count; i++)
                JITx86.EeOwners.Free(iCache[i].blockOwners);
            int first = Word(iCache);
            foreach ((int word, int place) in codePlaces)
                if ((uint)(word - first) < (uint)count)
                {
                    JITx86.JITx86ExecutableMemory.ReleaseEeBlock(place);
                    codePlaces.Remove(word);
                }
            UnifiedMemory.Clear(iCache, (nuint)count * (nuint)sizeof(JitICacheEntry));
        }
        public unsafe void ResetCache(R5900.ICacheEntry* iCache, XCacheEntry* xCache)
        {
            if (iCache == null) return;
            int count = Entries(iCache);
            UnifiedMemory.Clear(iCache, (nuint)count * (nuint)sizeof(R5900.ICacheEntry));
            UnifiedMemory.Clear(xCache, (nuint)count * (nuint)sizeof(XCacheEntry));
        }
        public void InvalidateCache(int index, uint* backing = null)
        {
            if (backing == null)
                backing = RAM.EE;
            JITx86.InvalidateOverlappingBlocksForWrite(this, backing, index, 1);
        }

        public void InvalidateCacheRange(int start, int end, uint* backing = null)
        {
            if (backing == null)
                backing = RAM.EE;

            if (start > end)
            {
                int t = start;
                start = end;
                end = t;
            }

            int count = end - start + 1;
            if (count <= 0)
                return;

            JITx86.InvalidateOverlappingBlocksForWrite(this, backing, start, count);
        }
    }
}
