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
    public partial class EE
    {
        /*
        // Native EE dispatch/invalidation uses this exact 80-byte stride. Keep the
        // four one-byte dispatch gates adjacent: emitted x64 compares them as a
        // single 0x01010101 dword. All other native offsets use sizeof/field addresses.
        [StructLayout(LayoutKind.Explicit, Size = 80)]
        public unsafe struct ICacheEntry
        {
            [FieldOffset(0)] public int iIndex;
            [FieldOffset(4)] public uint iAddress;

            [FieldOffset(8)] public int* blockOwners;
            [FieldOffset(16)] public int ownerCount;

            [FieldOffset(20)] public bool cacheValid;
            [FieldOffset(21)] public bool canJIT;
            [FieldOffset(22)] public bool isBlockHead;
            [FieldOffset(23)] public bool isBlockJit;

            [FieldOffset(24)] public uint u32;
            [FieldOffset(28)] public short Index;

            [FieldOffset(30)] public bool isPolling;
            [FieldOffset(32)] public int pollStart;
            [FieldOffset(36)] public int pollEnd;

            // Aliases are identical raw instruction bits across EE and VU macro decoders.
            [FieldOffset(40)] public byte Rs;
            [FieldOffset(41)] public byte Rt;
            [FieldOffset(42)] public byte Rd;
            [FieldOffset(43)] public byte Sa;

            [FieldOffset(42)] public byte Fs; // same bits as Rd
            [FieldOffset(41)] public byte Ft; // same bits as Rt
            [FieldOffset(43)] public byte Fd; // same bits as Sa

            [FieldOffset(44)] public short Imm;
            [FieldOffset(44)] public ushort uImm; // same low 16 bits, interpreted unsigned

            [FieldOffset(46)] public short MacroIndex;

            [FieldOffset(48)] public int bTarget;
            [FieldOffset(52)] public int iTarget;
            [FieldOffset(56)] public int ReturnAddress;

            [FieldOffset(60)] public byte MacroDest;   // xyzw mask
            [FieldOffset(61)] public byte MacroFsf;    // fs component selector
            [FieldOffset(62)] public byte MacroFtf;    // ft component selector

            [FieldOffset(63)] public byte MacroId;     // VI dest
            [FieldOffset(64)] public byte MacroIs;     // VI source
            [FieldOffset(65)] public byte MacroIt;     // VI target/source

            [FieldOffset(43)] public byte MacroImm5; // same bits as Sa and Fd
            [FieldOffset(66)] public ushort MacroImm15;

            [FieldOffset(44)] public short MacroOffset16; // same low 16 bits as Imm and uImm

            [FieldOffset(69)] public byte breakPointOpType;
            [FieldOffset(70)] public byte breakPointFlags;
            [FieldOffset(71)] public byte breakPointResume;

            [FieldOffset(72)] public IntPtr x86DelegatePtr;
        }
        */
        public unsafe struct XCacheEntry
        {
            public delegate*<EE, ref R5900.ICacheEntry, int> Exec;
            public delegate*<EE, VU0, ref R5900.ICacheEntry, int> MacroExec;

            // The head block's pooled code place, plus one (0 = none); see PlaceEeBlock.
            public int PoolSlot;
        }
        public R5900.ICacheEntry[] ICache;
        public XCacheEntry[] XCache;

        // ROM0 Caching
        public R5900.ICacheEntry[] EE_ROM0_Cache = new R5900.ICacheEntry[RAM.SIZE_ROM0 / 4];
        public XCacheEntry[] EE_ROM0_XCache = new XCacheEntry[RAM.SIZE_ROM0 / 4];

        // RAM Caching
        public R5900.ICacheEntry[] EE_RAM_Cache = new R5900.ICacheEntry[RAM.SIZE_EE / 4];
        public XCacheEntry[] EE_RAM_XCache = new XCacheEntry[RAM.SIZE_EE / 4];

        // Expansion Caching
        public R5900.ICacheEntry[] EE_EXPANSION_Cache = new R5900.ICacheEntry[RAM.SIZE_EE_EXPANSION_RAM / 4];
        public XCacheEntry[] EE_EXPANSION_XCache = new XCacheEntry[RAM.SIZE_EE_EXPANSION_RAM / 4];

        public unsafe VectorUnit_Registers* vu0RegistersPtr;

        public unsafe JITx86.EEJitContext* x86CtxPtr;


        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public unsafe void InitCache()
        {
            // Fresh managed arrays are already zeroed. However, iIndex and canJIT
            // are required initial state for *every* entry, including entries that
            // have not been decoded yet. Do not omit these writes.
            fixed (R5900.ICacheEntry* entries = EE_RAM_Cache)
            {
                R5900.ICacheEntry* entry = entries;
                for (int i = 0; i < EE_RAM_Cache.Length; i++, entry++)
                {
                    entry->iIndex = i;
                    entry->canJIT = true;
                }
            }

            fixed (R5900.ICacheEntry* entries = EE_ROM0_Cache)
            {
                R5900.ICacheEntry* entry = entries;
                for (int i = 0; i < EE_ROM0_Cache.Length; i++, entry++)
                {
                    entry->iIndex = i;
                    entry->canJIT = true;
                }
            }

            fixed (R5900.ICacheEntry* entries = EE_EXPANSION_Cache)
            {
                R5900.ICacheEntry* entry = entries;
                for (int i = 0; i < EE_EXPANSION_Cache.Length; i++, entry++)
                {
                    entry->iIndex = i;
                    entry->canJIT = true;
                }
            }

            ICache = EE_ROM0_Cache;
            XCache = EE_ROM0_XCache;
        }

        public unsafe void ResetCache(R5900.ICacheEntry[] iCache, XCacheEntry[] xCache)
        {
            for (int i = 0; i < iCache.Length; i++)
            {
                ref var icache = ref iCache[i];
                ref var xcache = ref xCache[i];

                icache.cacheValid = false;
                icache.iIndex = i;
                icache.canJIT = true;
                icache.u32 = 0;
                icache.Index = -1;
                icache.isPolling = false;
                JITx86.EeOwners.Free(icache.blockOwners);
                icache.blockOwners = null;
                icache.ownerCount = 0;
                if (xcache.PoolSlot != 0)
                    JITx86.JITx86ExecutableMemory.ReleaseEeBlock(xcache.PoolSlot - 1);

                icache.isBlockHead = false;
                icache.isBlockJit = false;
            }
            Array.Clear(xCache);
        }
        public void InvalidateCache(int index, uint[] backing = null)
        {
            if (backing == null)
                backing = RAM.EE;
            JITx86.InvalidateOverlappingBlocksForWrite(this, backing, index, 1);
        }

        public void InvalidateCacheRange(int start, int end, uint[] backing = null)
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
