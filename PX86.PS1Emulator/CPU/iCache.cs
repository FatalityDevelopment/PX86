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
    public partial class CPU
    {
        public unsafe struct XCacheEntry
        {
            public delegate*<CPU, ref ICacheEntry, int> Exec;
            public delegate*<CPU, GeometryProcessor, ref GTEAsm.ICacheEntry, int> GTEExec;
            public GTEAsm.ICacheEntry GTECache;
        }

        public ICacheEntry[] ICache;
        public XCacheEntry[] XCache;

        public ICacheEntry[] CPU_RAM_Cache  = new ICacheEntry[RAM.SIZE_RAM  / 4];
        public ICacheEntry[] CPU_ROM0_Cache = new ICacheEntry[RAM.SIZE_ROM0 / 4];

        public XCacheEntry[] CPU_RAM_XCache = new XCacheEntry[RAM.SIZE_RAM / 4];
        public XCacheEntry[] CPU_ROM0_XCache = new XCacheEntry[RAM.SIZE_ROM0 / 4];

        public unsafe void InitICache()
        {
            // CPU.Reset clears the arrays before assigning their word indices.
            // 2. Loop 1: Initialize CPU ROM0 Cache (No internal branches)
            fixed (ICacheEntry* pROM0 = CPU_ROM0_Cache)
            {
                for (int i = 0; i < CPU_ROM0_Cache.Length; i++)
                {
                    pROM0[i].iIndex = i;

                }
            }

            // 3. Loop 2: Initialize CPU RAM Cache (No internal branches, completely isolated)
            fixed (ICacheEntry* pRAM = CPU_RAM_Cache)
            {
                for (int i = 0; i < CPU_RAM_Cache.Length; i++)
                {
                    pRAM[i].iIndex = i;

                }
            }

            ICache = CPU_ROM0_Cache;
            XCache = CPU_ROM0_XCache;
        }

        // Interpreter entries are re-decoded on instruction-byte change.
        // A store also clears the polling range owned by the written RAM cache.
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
