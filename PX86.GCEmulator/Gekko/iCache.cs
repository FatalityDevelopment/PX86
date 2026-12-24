using PX86.GCEmulator.Memory;
using System.Runtime.InteropServices;
using ICacheEntry = PX86.Gekko.ICacheEntry;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        // Three caches per instruction word, each used only by its owner:
        //   Interpreter  ICache/XCache: the decoded instruction and its handler. Allocated only
        //                while the Gekko interprets (SetInterpreterCaches); null otherwise.
        //   Recompiler   JitICacheEntry: what compiled code and the recompiler keep per word.
        //                The decode it compiles from is the scanner's own.
        //   Breakpoints  read by the interpreter, and by the recompiler while it compiles.
        // Effective-address aliases select these same entries after translation.
        public struct XCacheEntry
        {
            public delegate* managed<Gekko, ref ICacheEntry, int> Exec;
        }

        // Emitted code reads these through JITx86_Gekko's JitEntry constants.
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        public struct JitICacheEntry
        {
            // The block compiled for this word, 0 where none is published. Compiled code may be
            // anywhere in the address space: the full pointer.
            [FieldOffset(0)] public nint x86DelegatePtr;
            // A word is shared by its effective-address aliases: the PC the block was compiled for.
            [FieldOffset(8)] public uint x86PC;
            // The word's owner list as an offset into the owner pool, with the flags below in
            // its low four bits (OwnerStore.List/Word).
            [FieldOffset(12)] public uint OwnersAndFlags;

            // The word is part of compiled code, until a write to it. LongBlock: the head's block
            // holds more instructions than a caller would retain (X86BlockScanner).
            internal const uint FlagCacheValid = 1, FlagLongBlock = 2;
            public bool cacheValid
            {
                readonly get => (OwnersAndFlags & FlagCacheValid) != 0;
                set => OwnersAndFlags = value ? OwnersAndFlags | FlagCacheValid : OwnersAndFlags & ~FlagCacheValid;
            }
            public bool isLongBlock
            {
                readonly get => (OwnersAndFlags & FlagLongBlock) != 0;
                set => OwnersAndFlags = value ? OwnersAndFlags | FlagLongBlock : OwnersAndFlags & ~FlagLongBlock;
            }
        }

        private const uint RAM_FIRST = 0, ROM_FIRST = RAM.SIZE_MAIN_RAM / 4, LOCKED_FIRST = (RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL) / 4;
        // Each backing's first word in the caches (TLB.tableHandles order); -1 has no instructions.
        internal static readonly int[] RegionFirstWords = [(int)RAM_FIRST, (int)ROM_FIRST, -1, -1, (int)LOCKED_FIRST];

        internal static readonly JitICacheEntry* JitICache = (JitICacheEntry*)(UnifiedMemory.Base + MemoryLayout.GEKKO_JIT_ICACHE);
        internal static JitICacheEntry* RegionJitCache(int backing) =>
            (uint)backing < (uint)RegionFirstWords.Length && RegionFirstWords[backing] >= 0 ? JitICache + RegionFirstWords[backing] : null;

        // The interpreter's caches of the backing being executed, selected on page transitions.
        // Null while the Gekko is recompiled: a single step then decodes into the one entry below.
        public ICacheEntry* ICache;
        public XCacheEntry* XCache;
        private ICacheEntry stepInstruction;
        private XCacheEntry stepExecution;
        private uint* selectedCodePointer;
        private uint selectedCodeLength;
        private uint selectedFirstWord;

        // The execution mode (Program, at a launch).
        internal bool Recompile;
        // One allocation: every word's decoded entry, then their handlers.
        private byte* interpreterBlock;

        // The interpreter's caches exist only while it runs: its execution mode, or a trace.
        internal void SetInterpreterCaches(bool interpreting)
        {
            if (interpreting == (interpreterBlock != null)) return;
            if (interpreting)
                interpreterBlock = InterpreterCacheMemory.Allocate((nuint)MemoryLayout.GEKKO_ICACHE_ENTRIES * (nuint)(sizeof(ICacheEntry) + sizeof(XCacheEntry)));
            else
            {
                InterpreterCacheMemory.Free(interpreterBlock);
                interpreterBlock = null;
            }
            ICache = null;
            XCache = null;
            if (runState != null) runState->MappingValid = false; // selected again at the next instruction
        }

        private void SelectCaches(int backing)
        {
            selectedFirstWord = (uint)RegionFirstWords[backing];
            ICache = interpreterBlock == null ? null : (ICacheEntry*)interpreterBlock + selectedFirstWord;
            XCache = interpreterBlock == null ? null
                : (XCacheEntry*)((ICacheEntry*)interpreterBlock + MemoryLayout.GEKKO_ICACHE_ENTRIES) + selectedFirstWord;
        }

        // Every compiled head goes. Empty entries are zero: the pages go back until code is
        // compiled there again.
        internal void ClearInstructionCaches() =>
            UnifiedMemory.Clear(JitICache, (nuint)MemoryLayout.GEKKO_ICACHE_ENTRIES * (nuint)sizeof(JitICacheEntry));
    }
}
