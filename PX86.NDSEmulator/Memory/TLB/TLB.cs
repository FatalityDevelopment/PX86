using System.Runtime.InteropServices;
using PX86.NDSEmulator.HWController;

namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB : IDisposable
    {
        public const int RAM_TYPE_UNMAPPED = 0;
        public const int RAM_TYPE_CACHED = 1;
        public const int RAM_TYPE_ROM = 2;
        public const int RAM_TYPE_ARM9_HW = 3;
        public const int RAM_TYPE_ARM7_HW = 4;
        public const int RAM_TYPE_VIDEO = 5, RAM_TYPE_VIDEO_OVERLAP = 6, RAM_TYPE_VIDEO_FIXED = 7;
        public const int RAM_TYPE_UNCONNECTED = 8;
        public const int RAM_TYPE_SLOT2_LOW = 9;
        public const int RAM_TYPE_SLOT2_HIGH = 10;
        public const int RAM_TYPE_SLOT2_ROM = 11;
        public const int RAM_TYPE_SLOT2_ROM_SLOW = 12;
        // A memory page a debugger watch covers (its own type in watchType).
        public const int RAM_TYPE_DBGWATCH = 13;

        public const int MAIN_RAM = 0, SHARED_WRAM = 1, ARM7_WRAM = 2, ARM9_BIOS = 3, ARM7_BIOS = 4;
        private const int ARM9_HW = 5, ARM7_HW = 6;
        public const int ITCM = 7, DTCM = 8;
        public const int VRAM = 9;
        private const int PALETTE = 10, OAM = 11;
        public readonly MapEntry[] writeTable;
        public readonly MapEntry[] fetchTable;
        private readonly MapEntry[] dmaTable;

        private readonly int cpu;
        private readonly byte*[] pointers = new byte*[12];
        private ARM9.ARM9 arm9 = null!;
        private ARM7.ARM7 arm7 = null!;

        public TLB(int cpu)
        {
            this.cpu = cpu;
            writeTable = cpu == 0 ? new MapEntry[table.Length] : table;
            fetchTable = cpu == 0 ? new MapEntry[table.Length] : table;
            dmaTable = cpu == 0 ? new MapEntry[table.Length] : table;
            InitializeTable();
        }

        private IPC ipc = null!;
        private SPI spi = null!;
        private Cartridge cartridge = null!;
        private PPU ppu = null!;
        public uint LastAccessAddress;
        public int LastAccessWidth;
        public bool LastAccessWrite;
        public int LastAccessType;
        // Watched pages are marked in the tables; DeviceAccess: the accesses now are a device's.
        internal bool WatchesMarked, DeviceAccess;

        public void Init(ARM9.ARM9 arm9, ARM7.ARM7 arm7, IPC ipc, SPI spi, Cartridge cartridge, PPU ppu)
        {
            this.arm9 = arm9;
            this.arm7 = arm7;
            this.ipc = ipc;
            this.spi = spi;
            this.cartridge = cartridge;
            this.ppu = ppu;
        }

        public void Dispose()
        {
            Array.Clear(table);
            Array.Clear(writeTable);
            Array.Clear(fetchTable);
            Array.Clear(dmaTable);
        }
    }
}
