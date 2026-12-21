using PX86.XBOXEmulator.Memory;
using System.Runtime.InteropServices;

namespace PX86.XBOXEmulator.CPU
{
    // Two caches per byte of executable memory (RAM, then the flash window), each used only
    // by its owner. There is no interpreter: decoded instructions live only in the compile
    // that uses them.
    //   JIT          JitCacheEntry: what compiled code and the recompiler keep per byte. The
    //                block data itself is a JitHead, only for bytes a block starts at.
    //   Breakpoints  BreakpointEntry per address, read only by the recompiler while it compiles.
    //
    // Emitted code (X64Emitter Chain, Link, NativeMemory) and the native cold code
    // (tools/XboxHardwareTests/IA32Native/cold.c) read these fields at the offsets below;
    // change all of them together.
    [StructLayout(LayoutKind.Explicit, Size = 8)]
    internal struct JitCacheEntry
    {
        internal const int HeadOffset = 0, OwnersOffset = 4;

        // The JitHead of a block starting at this byte: its byte offset from the start of
        // this entry's cache (RAM or ROM table). 0 = none.
        [FieldOffset(0)] public uint Head;
        // This byte's head-owner list: its byte offset in the owner pool. 0 = none.
        [FieldOffset(4)] public uint Owners;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct JitHead
    {
        internal const int Size = 32, DelegateOffset = 0, RecoveryKeyOffset = 8, VirtualPCOffset = 16,
            X86CountOffset = 20, EntryPrefixOffset = 24, CacheValidOffset = 28, IsBlockHeadOffset = 29,
            IsBlockJitOffset = 30, GenerationOffset = 31;

        [FieldOffset(0)] public nint x86DelegatePtr;
        // Optional native recovery entries. Generation in the upper word,
        // offset+1 into the reserved recovery arena in the lower word.
        [FieldOffset(8)] public ulong RecoveryKey;
        [FieldOffset(16)] public uint virtualPC;
        [FieldOffset(20)] public int x86Count;
        [FieldOffset(24)] public int EntryPrefix;
        [FieldOffset(28)] public byte cacheValid;
        [FieldOffset(29)] public byte isBlockHead;
        [FieldOffset(30)] public byte isBlockJit;
        // Advanced at every publication: an owner reference names the publication it was
        // registered for, so a republished head is not withdrawn through older references.
        [FieldOffset(31)] public byte Generation;
    }

    // A head-owner list in the owner pool: this header, then Capacity references.
    // A reference is (head index << 8) | the head's Generation when it was registered.
    [StructLayout(LayoutKind.Explicit, Size = 8)]
    internal struct OwnerList
    {
        internal const int CountOffset = 0, CapacityOffset = 4, RefsOffset = 8;

        [FieldOffset(0)] public int Count;
        [FieldOffset(4)] public int Capacity;
    }

    public sealed unsafe partial class CPU
    {
        public struct BreakpointEntry
        {
            public byte OpType;
            public byte Flags; // BPFlags
        }

        internal JitCacheEntry* RAM_JitCache, ROM_JitCache;
        internal BreakpointEntry* RAM_Breakpoints, ROM_Breakpoints;
        // Addresses with a breakpoint set: while there are none, nothing reads the breakpoint cache.
        internal int BreakpointCount;
        // The breakpoint this CPU paused at, physical address + 1 (0 = none): arriving there
        // again after the pause continues instead of pausing again.
        internal uint BreakpointResume;
        internal JitHead* JitHeads;
        internal byte* JitOwners;

        internal void InitICache()
        {
            RAM_JitCache = (JitCacheEntry*)(UnifiedMemory.Base + MemoryLayout.RAM_JIT_CACHE);
            ROM_JitCache = (JitCacheEntry*)(UnifiedMemory.Base + MemoryLayout.ROM_JIT_CACHE);
            RAM_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.RAM_BREAKPOINTS);
            ROM_Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.ROM_BREAKPOINTS);
            JitHeads = (JitHead*)(UnifiedMemory.Base + MemoryLayout.JIT_HEADS);
            JitOwners = UnifiedMemory.Base + MemoryLayout.JIT_OWNERS;
            runState->RAMCache = (nint)RAM_JitCache;
            runState->ROMCache = (nint)ROM_JitCache;
            runState->ICache = runState->ROMCache;
            runState->JitHeads = (nint)JitHeads;
            runState->JitOwners = (nint)JitOwners;
        }

        internal void DisposeICache()
        {
            RAM_JitCache = ROM_JitCache = null;
            RAM_Breakpoints = ROM_Breakpoints = null;
            JitHeads = null;
            JitOwners = null;
        }
    }
}
