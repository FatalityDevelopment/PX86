namespace PX86.SEGASaturnEmulator.HWController
{
    // A-bus expansion DRAM, shared by both SH2s and SCU DMA. No ROM-specific mapping.
    public sealed unsafe partial class ExpansionRAM
    {
        private readonly byte* memory = UnifiedMemory.Base + Memory.MemoryLayout.EXPANSION_RAM;
        internal int SizeMB { get; set; }
        private bool initialized;
        private uint reads, writes, idReads;
        private byte Id => SizeMB == 4 ? (byte)0x5C : SizeMB == 1 ? (byte)0x5A : (byte)0xFF;
        internal string Metrics => $"CART={SizeMB}MB ID={Id:X2} INIT={(initialized ? 1 : 0)} R/W={reads}/{writes} IDR={idReads}";

        internal void Reset(bool systemReset)
        {
            if (!systemReset) new Span<byte>(memory, Memory.RAM.SIZE_EXPANSION_RAM).Clear();
            initialized = false;
            reads = writes = idReads = 0;
        }

        private int Offset(uint address)
        {
            if (SizeMB == 0 || address < 0x02400000 || address >= 0x02800000) return -1;
            uint offset = address - 0x02400000;
            if (SizeMB == 4) return (int)offset;
            // Two 512 KiB DRAM banks, each mirrored throughout its 2 MiB window.
            return (int)((offset & 0x7FFFF) | ((offset >> 2) & 0x80000));
        }

        internal int Read(uint address, int bits, out uint value)
        {
            address &= 0x07FFFFFF;
            value = 0;
            int offset = Offset(address);
            if (offset >= 0)
            {
                byte* p = memory + offset;
                switch (bits)
                {
                    case 8: value = *p; break;
                    case 16: uint w = *(ushort*)p; value = (w << 8 | w >> 8) & 0xFFFF; break;
                    case 32: uint l = *(uint*)p; value = l << 24 | (l & 0xFF00) << 8 | (l >> 8 & 0xFF00) | l >> 24; break;
                    default: return -2;
                }
                reads++;
                return 0;
            }
            switch (bits)
            {
                case 8: value = 0xFF; break;
                case 16: value = 0xFFFF; break;
                case 32: value = 0xFFFFFFFF; break;
                default: return -2;
            }
            if (address + (uint)(bits / 8) - 1 == 0x04FFFFFF)
            {
                value = (value & ~255u) | Id;
                idReads++;
            }
            return 0;
        }

        internal int Write(uint address, int bits, uint value)
        {
            address &= 0x07FFFFFF;
            if (bits is not (8 or 16 or 32)) return -2;
            int offset = Offset(address);
            if (offset >= 0)
            {
                byte* p = memory + offset;
                switch (bits)
                {
                    case 8: *p = (byte)value; break;
                    case 16: *(ushort*)p = (ushort)((value << 8) | ((value >> 8) & 255)); break;
                    case 32: *(uint*)p = value << 24 | (value & 0xFF00) << 8 | (value >> 8 & 0xFF00) | value >> 24; break;
                }
                writes++;
            }
            else if (SizeMB != 0 && address == 0x057EFFFE && bits == 16)
                initialized = (value & 1) != 0;
            return 0;
        }
    }
}
