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
    public partial class IOP
    {
        public unsafe struct XCacheEntry
        {
            public delegate*<IOP, ref ICacheEntry, int> Exec;
        }

        public ICacheEntry[] ICache;
        public XCacheEntry[] XCache;

        public ICacheEntry[] IOP_RAM_Cache  = new ICacheEntry[RAM.SIZE_IOP  / 4];
        public ICacheEntry[] IOP_ROM0_Cache = new ICacheEntry[RAM.SIZE_ROM0 / 4];

        public XCacheEntry[] IOP_RAM_XCache = new XCacheEntry[RAM.SIZE_IOP / 4];
        public XCacheEntry[] IOP_ROM0_XCache = new XCacheEntry[RAM.SIZE_ROM0 / 4];

        public unsafe void InitICache()
        {
            // Reset the JIT owner lists and valid map (IOP.Reset clears the arrays first).
            // 1. Bulk zero-out all arrays using high-speed hardware clear first.
            // This allows us to delete all manual assignments to 0, false, null, and IntPtr.Zero below.

            // 2. Loop 1: Initialize IOP ROM0 Cache (No internal branches)
            fixed (ICacheEntry* pROM0 = IOP_ROM0_Cache)
            {
                for (int i = 0; i < IOP_ROM0_Cache.Length; i++)
                {
                    pROM0[i].iIndex = i;
                    pROM0[i].canJIT = true;

                }
            }

            // 3. Loop 2: Initialize IOP RAM Cache (No internal branches, completely isolated)
            fixed (ICacheEntry* pRAM = IOP_RAM_Cache)
            {
                for (int i = 0; i < IOP_RAM_Cache.Length; i++)
                {
                    pRAM[i].iIndex = i;
                    pRAM[i].canJIT = true;

                }
            }

            PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.ResetJitMetadata();

            ICache = IOP_ROM0_Cache;
            XCache = IOP_ROM0_XCache;
        }

        public unsafe void ResetCache(ICacheEntry[] iCache, XCacheEntry[] xCache)
        {
            for (int i = 0; i < iCache.Length; i++)
            {
                ref var icache = ref iCache[i];

                icache.cacheValid = false;
                icache.iIndex = i;
                icache.canJIT = true;
                icache.u32 = 0;
                icache.Index = -1;
                icache.isPolling = false;
                Recompiler.JITx86_R3000A.IopOwners.Free(icache.blockOwners);
                icache.blockOwners = null;
                icache.ownerCount = 0;

                icache.isBlockHead = false;
                icache.isBlockJit = false;
            }
            Array.Clear(xCache);
        }

        // Write-invalidation always targets the cache that owns the WRITTEN memory,
        // never the currently-executing memory. Stores only ever hit IOP RAM (ROM0 is
        // read-only), so the default backing is RAM.IOP — not execRAM, which would
        // wrongly invalidate the ROM0 cache whenever a ROM0/BIOS block writes RAM.
        public void InvalidateICacheWrite(int index, uint[] backing = null)
        {
            if (backing == null)
                backing = RAM.IOP;

            JITx86_R3000A.InvalidateOverlappingBlocksForWrite(this, backing, index, 1);
        }

        public void InvalidateICacheWriteRange(int start, int wordCount, uint[] backing = null)
        {
            if (wordCount <= 0)
                return;

            if (backing == null)
                backing = RAM.IOP;

            JITx86_R3000A.InvalidateOverlappingBlocksForWrite(this, backing, start, wordCount);
        }
    }
}
