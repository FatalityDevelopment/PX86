#nullable disable
using PX86.SEGADreamcastEmulator.Memory;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // Mapped pages (MMUCR.AT = 1). Emitted code reads and runs system RAM through them like
        // through any other address: every UTLB entry in use has its 4 KB pages in the load and
        // store tables of the modes that may access them, and they go when the entry changes. A
        // page that is not there takes the rare path, where the MMU maps it or raises.
        private static readonly bool[] _utlbMapped = new bool[64];
        private static bool _anyMapped;
        // Address translation has been on since the last reset.
        internal static bool MapsPages;

        // The page of vAddr, translated to pAddr through UTLB entry 'entry'.
        internal static void MapPage(SH4 cpu, int entry, uint vAddr, uint pAddr, bool store)
        {
            if (FastLoadTable == null || (pAddr & 0x1C000000u) != 0x0C000000u)
                return;
            long* set = (cpu.GPr[SR].u32 & SR_MD) != 0 ? TranslatedTables : UserTables;
            int ramPage = (int)((pAddr & (RAM.SIZE_MAIN_RAM - 1)) >> 12);
            long host = (long)cpu.tlb.physical[0x0C000].mem8 + ((long)ramPage << 12) - (vAddr & ~0xFFFu);
            uint page = vAddr >> 12;
            // A page a memory watch covers keeps those accesses on the rare path.
            if ((MainWatched[ramPage] & 1) == 0) set[PagedLoadIndex + page] = host;
            // A page that holds code keeps its stores on the path that looks for it.
            if (store && cpu.tlb.codePages[ramPage] == 0 && (MainWatched[ramPage] & 2) == 0)
                set[FastLoadEntries + page] = host;
            _utlbMapped[entry] = _anyMapped = true;
        }

        // UTLB entry 'entry' is about to change.
        internal static void UnmapEntry(int entry, uint address, uint data)
        {
            if (!_utlbMapped[entry])
                return;
            _utlbMapped[entry] = false;
            uint size = HWController.Ccn.PageMask(data) + 1, first = (address & ~(size - 1)) >> 12;
            for (uint page = first; page < first + (size >> 12); page++)
            {
                TranslatedTables[PagedLoadIndex + page] = UserTables[PagedLoadIndex + page] = 0;
                TranslatedTables[FastLoadEntries + page] = UserTables[FastLoadEntries + page] = 0;
            }
        }

        // The system RAM page now holds code: its stores leave the tables wherever it is mapped.
        private static void UnmapStores(int ramPage)
        {
            if (!_anyMapped)
                return;
            HWController.Ccn ccn = _sh4.tlb.hw.ccn;
            for (int entry = 0; entry < 64; entry++)
            {
                if (!_utlbMapped[entry])
                    continue;
                ccn.GetMapping(entry, out uint vAddr, out uint pAddr, out uint size);
                uint at = ((uint)ramPage << 12) - (pAddr & (RAM.SIZE_MAIN_RAM - 1));
                if (at >= size)
                    continue;
                uint page = (vAddr + at) >> 12;
                TranslatedTables[FastLoadEntries + page] = UserTables[FastLoadEntries + page] = 0;
            }
        }
    }
}
