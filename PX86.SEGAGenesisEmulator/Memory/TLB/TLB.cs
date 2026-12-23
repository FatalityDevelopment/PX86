using System.Runtime.InteropServices;
using PX86.SEGAGenesisEmulator.HWController;
using Hardware = PX86.SEGAGenesisEmulator.HWController.HWController;

namespace PX86.SEGAGenesisEmulator.Memory
{
    public unsafe partial class TLB : IDisposable
    {
        public const int RAM_TYPE_UNMAPPED = 0;
        public const int RAM_TYPE_RAM = 1;
        public const int RAM_TYPE_ROM = 2;
        public const int RAM_TYPE_CARTRIDGE = 3;
        public const int RAM_TYPE_M68000_HW = 4;
        public const int RAM_TYPE_Z80_HW = 5;
        public const int RAM_TYPE_Z80_BUS = 6;
        public const int RAM_TYPE_M68000_BANK = 7;
        public const int RAM_TYPE_VDP = 8;
        // A RAM / ROM / cartridge page a memory watch covers (Debugger.MemoryWatches): each access
        // tests its bytes first, then goes on as the type the page stands for (watchType).
        public const int RAM_TYPE_DBGWATCH = 9;

        public const int MAIN_RAM = 0;
        public const int Z80_RAM = 1;
        public const int CARTRIDGE_ROM = 2;
        public readonly MapEntry[] table;

        internal readonly int cpu;
        internal readonly int[] watchType;
        private readonly uint addressMask;
        private readonly byte*[] pointers = new byte*[3];
        private M68000.M68000 m68000 = null!;
        private Z80.Z80 z80 = null!;
        internal TLB peer = null!;
        internal Cartridge cartridge = null!;
        private CPUIO cpuio = null!;
        private Controller controller = null!;
        private VDP vdp = null!;
        private SN76489 psg = null!;
        private YM2612 ym2612 = null!;
        private Hardware hw = null!;

        public uint LastAccessAddress;
        public int LastAccessWidth;
        public bool LastAccessWrite;
        public int LastAccessType;

        public TLB(int cpu)
        {
            this.cpu = cpu;
            addressMask = cpu == 0 ? 0xFFFFFFu : 0xFFFFu;
            table = new MapEntry[cpu == 0 ? 0x1000 : 0x10];
            watchType = new int[table.Length];
        }

        public void Init(M68000.M68000 m68000, Z80.Z80 z80, TLB peer, Cartridge cartridge, CPUIO cpuio, Controller controller, VDP vdp, SN76489 psg, YM2612 ym2612, Hardware hw)
        {
            this.m68000 = m68000;
            this.z80 = z80;
            this.peer = peer;
            this.cartridge = cartridge;
            this.cpuio = cpuio;
            this.controller = controller;
            this.vdp = vdp;
            this.psg = psg;
            this.ym2612 = ym2612;
            this.hw = hw;
            InitializeTable();
        }

        // The type a page stands for (a watched page by the one it had).
        internal int TypeAt(uint address)
        {
            int page = (int)((address & addressMask) >> 12);
            int type = table[page].ramType;
            return type == RAM_TYPE_DBGWATCH ? watchType[page] : type;
        }

        public void Dispose()
        {
            Array.Clear(table);
        }
    }
}
