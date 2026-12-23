using System.Runtime.InteropServices;
using Hardware = PX86.SEGASaturnEmulator.HWController.HWController;
using OnChip = PX86.SEGASaturnEmulator.HWController.SH2OnChip;

namespace PX86.SEGASaturnEmulator.Memory
{
    public unsafe partial class TLB : IDisposable
    {
        public const int RAM_TYPE_UNMAPPED = 0;
        public const int RAM_TYPE_RAM = 1;
        public const int RAM_TYPE_ROM = 2;
        public const int RAM_TYPE_HW = 4;
        public const int RAM_TYPE_ONCHIP = 5;
        public const int RAM_TYPE_PURGE = 6;
        public const int RAM_TYPE_ADDRESS_ARRAY = 7;
        public const int RAM_TYPE_DATA_RAM = 8;
        public const int RAM_TYPE_CARTRIDGE = 9;
        public const int RAM_TYPE_ZERO = 10;
        // A RAM / ROM page a memory watch covers (Debugger.MemoryWatches): each access tests its
        // bytes first, then goes on as the type the page stands for (watchType).
        public const int RAM_TYPE_DBGWATCH = 11;

        public readonly MapEntry[] table = new MapEntry[65536];
        internal readonly int[] watchType = new int[65536];
        // 0 the master SH-2's, 1 the slave's.
        internal readonly int cpu;
        public Hardware hw = null!;
        public OnChip onChip = null!;
        public uint LastAccessAddress;
        public int LastAccessWidth;
        public bool LastAccessWrite;

        public TLB(bool slave)
        {
            cpu = slave ? 1 : 0;
            InitializeTable(slave);
        }

        public void Dispose()
        {
            Array.Clear(table);
        }
    }
}
