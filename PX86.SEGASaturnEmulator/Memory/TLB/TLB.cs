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

        public readonly MapEntry[] table = new MapEntry[65536];
        public Hardware hw = null!;
        public OnChip onChip = null!;
        public uint LastAccessAddress;
        public int LastAccessWidth;
        public bool LastAccessWrite;

        public TLB(bool slave)
        {
            InitializeTable(slave);
        }

        public void Dispose()
        {
            Array.Clear(table);
        }
    }
}
