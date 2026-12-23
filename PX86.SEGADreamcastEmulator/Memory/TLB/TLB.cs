using System.Runtime.InteropServices;
using Hardware = PX86.SEGADreamcastEmulator.HWController.HWController;

namespace PX86.SEGADreamcastEmulator.Memory
{
    // SH4 address space in 64 KiB pages. With MMUCR.AT=0, U0/P0-P3 map onto the
    // 29-bit physical bus (seven 512 MiB aliases); P4 is the on-chip space.
    public unsafe partial class TLB : IDisposable
    {
        public const int RAM_TYPE_UNMAPPED = 0;
        public const int RAM_TYPE_RAM = 1;
        public const int RAM_TYPE_ROM = 2;
        public const int RAM_TYPE_HW = 4;
        public const int RAM_TYPE_ONCHIP = 5;
        // Read like ROM, writes go to the flash command decoder.
        public const int RAM_TYPE_FLASH = 6;
        // Operand cache RAM (CCR.ORA), U0/P0 0x7C000000-0x7FFFFFFF.
        public const int RAM_TYPE_OCRAM = 7;
        // AICA registers as seen from the sound CPU (0x00800000-0x00807FFF).
        public const int RAM_TYPE_ARM7_HW = 8;
        // MMUCR.AT = 1: the page translates through the SH4 MMU, then accesses the
        // physical page table.
        public const int RAM_TYPE_MMU = 9;
        // UBC operand break armed on the page: the access runs on the page beneath,
        // then the break conditions are checked.
        public const int RAM_TYPE_WATCH = 10;
        // A debugger memory watch covers bytes of this RAM page (Debugger.MemoryWatches): the
        // access is tested, then runs as on plain RAM.
        public const int RAM_TYPE_DBGWATCH = 11;
        // Bus masters (DMA, Maple, store queues) access through Bus_Read/Bus_Write: their watch
        // hits stop the console at the end of the slice, not before the access.
        private bool busAccess;
        // The test of a watched page's access: 0 to go on, BreakPointOperation to stop before it.
        private int DebugWatch(ref MapEntry entry, uint address, int bits, bool write, uint value = 0) =>
            Debugger.MemoryWatches.Check(entry.mem8 + (address - entry.vBase), bits >> 3, write, busAccess ? -1 : cpu, value);

        public const int CPU_SH4 = 0, CPU_ARM7 = 1;

        public const int REGION_BIOS = 1;
        public const int REGION_FLASH = 2;
        public const int REGION_MAIN_RAM = 3;
        public const int REGION_AICA_RAM = 4;

        // One entry per 4 KB page. The page table in force: the physical layout, or with address
        // translation on the one that sends pages through the MMU.
        public MapEntry[] table;
        // The untranslated layout (MMUCR.AT = 0), and the target of translated accesses.
        public readonly MapEntry[] physical = GC.AllocateArray<MapEntry>(1 << 20, pinned: true);
        public bool Translating { get; private set; }
        private MapEntry[]? translated;
        // UBC operand breaks: the watched pages, in order, and what they are underneath.
        private int[] watchPages = [], watchTypes = [];
        public bool Watching => watchPages.Length != 0;
        // Main RAM pages (4 KB) holding compiled code: a write there invalidates it.
        public readonly byte[] codePages = GC.AllocateArray<byte>(RAM.SIZE_MAIN_RAM >> 12, pinned: true);
        private readonly GCHandle[] pins = new GCHandle[4];
        public Hardware hw = null!;
        public uint LastAccessAddress;
        public int LastAccessWidth;
        public bool LastAccessWrite;

        // 0: SH4 address space, 1: ARM7 sound bus.
        public readonly int cpu;

        public TLB(int cpu)
        {
            this.cpu = cpu;
            table = physical;
            if (cpu == CPU_ARM7) Initialize_ARM7_Table();
            else Initialize_SH4_Table();
        }

        private int Unmapped(uint address, int bits, bool write)
        {
            LastAccessAddress = address;
            LastAccessWidth = bits;
            LastAccessWrite = write;
            return SH4.SH4.HardwareUnavailable;
        }

        // MMUCR.AT: every page except operand cache RAM goes through the MMU, which also
        // enforces privileged-only P1/P2/P4; off restores the physical layout.
        public void SetTranslation(bool on)
        {
            if (on == Translating) return;
            ReleaseWatchPages();
            Translating = on;
            if (on && !SH4.JITx86.MapsPages)
            {
                // Blocks so far took their place in memory for granted.
                SH4.JITx86.MapsPages = true;
                hw.sh4.InvalidateCacheRange(REGION_MAIN_RAM, 0, RAM.SIZE_MAIN_RAM);
            }
            hw.sh4.runState->ChainStop = true;
            hw.sh4.runState->ICachePtr = IntPtr.Zero;
            if (on && translated == null)
            {
                translated = (MapEntry[])physical.Clone();
                for (int page = 0; page < translated.Length; page++)
                {
                    if (translated[page].ramType == RAM_TYPE_OCRAM) continue;
                    translated[page].ramType = RAM_TYPE_MMU;
                    translated[page].region = 0;
                }
            }
            table = on ? translated! : physical;
            ArmWatchPages();
        }

        // UBC operand breaks: the pages to watch, in order (the previous set is released).
        public void SetWatchPages(int[] pages)
        {
            ReleaseWatchPages();
            watchPages = pages;
            hw.sh4.runState->ChainStop = true;
            ArmWatchPages();
        }

        private void ArmWatchPages()
        {
            watchTypes = Array.ConvertAll(watchPages, page => table[page].ramType);
            foreach (int page in watchPages)
                table[page].ramType = RAM_TYPE_WATCH;
        }

        private void ReleaseWatchPages()
        {
            for (int n = 0; n < watchPages.Length; n++)
                table[watchPages[n]].ramType = watchTypes[n];
        }

        // What a watched page is underneath.
        private int WatchedType(uint page) => watchTypes[Array.BinarySearch(watchPages, (int)page)];

        public void Dispose()
        {
            foreach (GCHandle pin in pins)
                if (pin.IsAllocated)
                    pin.Free();
            Array.Clear(pins);
            Array.Clear(physical);
            translated = null;
        }
    }
}
