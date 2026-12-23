#nullable disable
using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // Debugger memory watches (Debugger.MemoryWatches): per 4 KB page of main RAM and of wave
        // memory, bit 0 a read watch covers bytes of it, bit 1 a write watch. A read-watched page
        // has no load entry (its 64 KB load entry and its 4 KB paged one are 0), a write-watched
        // one no store entry, wherever it is mapped: those accesses take the rare path, and the
        // managed access (TLB, RAM_TYPE_DBGWATCH) tests them. The rare path's own store into
        // system RAM tests the page's byte too (X86ChainInit).
        internal static readonly byte* MainWatched = (byte*)NativeMemory.AllocZeroed(RAM.SIZE_MAIN_RAM >> 12);
        internal static readonly byte* WaveWatched = (byte*)NativeMemory.AllocZeroed(RAM.SIZE_AICA_RAM >> 12);

        // The watched bits of the page holding host address 'host', 0 outside main and wave RAM.
        private static byte WatchedBits(SH4 cpu, long host)
        {
            long main = host - (long)cpu.tlb.physical[0x0C000].mem8, wave = host - (long)cpu.tlb.physical[0x00800].mem8;
            if ((ulong)main < RAM.SIZE_MAIN_RAM) return MainWatched[main >> 12];
            if ((ulong)wave < RAM.SIZE_AICA_RAM) return WaveWatched[wave >> 12];
            return 0;
        }
        private static bool HoldsCode(SH4 cpu, long host)
        {
            long main = host - (long)cpu.tlb.physical[0x0C000].mem8, wave = host - (long)cpu.tlb.physical[0x00800].mem8;
            if ((ulong)main < RAM.SIZE_MAIN_RAM) return cpu.tlb.codePages[main >> 12] != 0;
            if ((ulong)wave < RAM.SIZE_AICA_RAM) return ARM7.Recompiler.JITx86_ARM7.CodePages[wave >> 12] != 0;
            return false;
        }

        // The watched pages changed (emulation thread, between slices): every load and store entry
        // of the physical layout again, as BuildFastMemoryTables made them, less the watched pages
        // and the stores of pages that hold code; pages mapped through the MMU map again on use.
        internal static void RefreshWatchTables(SH4 cpu)
        {
            if (FastLoadTable == null || cpu == null) return;
            TLB.MapEntry[] table = cpu.tlb.physical;
            for (int page64 = 0; page64 < table.Length >> 4; page64++)
            {
                ref TLB.MapEntry first = ref table[page64 << 4];
                bool memory = first.ramType is TLB.RAM_TYPE_RAM or TLB.RAM_TYPE_ROM or TLB.RAM_TYPE_DBGWATCH;
                bool writable = first.ramType is TLB.RAM_TYPE_RAM or TLB.RAM_TYPE_DBGWATCH;
                long host = (long)first.mem8 - first.vBase;
                bool readWatched = false;
                for (int k = 0; k < 16; k++)
                {
                    int page = (page64 << 4) + k;
                    byte bits = memory ? WatchedBits(cpu, host + ((long)page << 12)) : (byte)0;
                    readWatched |= (bits & 1) != 0;
                    long store = writable && (bits & 2) == 0 && !HoldsCode(cpu, host + ((long)page << 12)) ? host : 0;
                    FastStoreTable[page] = store;
                    if (page64 is >= 0x8000 and < 0xC000)
                    {
                        TranslatedTables[FastLoadEntries + page] = store;
                        TranslatedTables[PagedLoadIndex + page] = memory && (bits & 1) == 0 ? host : 0;
                    }
                }
                FastLoadTable[page64] = memory && !readWatched ? host : 0;
                if (page64 is >= 0x8000 and < 0xC000) TranslatedTables[page64] = FastLoadTable[page64];
            }
            if (!_anyMapped) return;
            HWController.Ccn ccn = cpu.tlb.hw.ccn;
            for (int entry = 0; entry < 64; entry++)
            {
                if (!_utlbMapped[entry]) continue;
                ccn.GetMapping(entry, out uint vAddr, out _, out uint size);
                for (uint page = vAddr >> 12; page < (vAddr >> 12) + (size >> 12); page++)
                {
                    TranslatedTables[PagedLoadIndex + page] = UserTables[PagedLoadIndex + page] = 0;
                    TranslatedTables[FastLoadEntries + page] = UserTables[FastLoadEntries + page] = 0;
                }
            }
        }
    }
}
