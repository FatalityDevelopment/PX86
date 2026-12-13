using PX86.XBOXEmulator.Memory;
using System.Numerics;

namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        private readonly uint[] pfb = new uint[0x1000 / 4];

        private void ResetPFB()
        {
            Array.Clear(pfb);
        }

        // NV2A has eight tile regions and eight independent Z-compression
        // region descriptors. The PGRAPH and RDI mirrors are separately
        // programmed by the guest, not aliases of these PFB registers.
        // Configuration of physical DRAM and compression tags is retained;
        // electrical DRAM timing and physical compressed storage are not
        // represented by the current logical UMA memory backing.
        private static bool PFBRegister(uint offset) => offset switch
        {
            0x200 or 0x204 or 0x210 or 0x214 or 0x228 => true,
            >= 0x240 and <= 0x2BC => true,
            >= 0x2C0 and <= 0x2DC => true,
            >= 0x300 and <= 0x31C => true,
            0x320 or 0x324 or 0x328 or 0x32C or 0x330 or 0x338 or 0x33C => true,
            _ => false
        };

        // The pitch status describes pitch / 256 as an odd factor times
        // a power of two. NV2A supports the additional factor 13.
        // Reference: envytools NV10 PFB register map and nvhw/tile.c.
        internal static uint TilePitchStatus(uint pitch)
        {
            if ((pitch & ~0x1FF00u) != 0) return 0;
            uint units = pitch >> 8;
            if (units <= 1 || units >= 256) return 0;
            int shift = BitOperations.TrailingZeroCount(units);
            uint factor = (units >> shift) switch
            {
                1 => 0u, 3 => 1u, 5 => 2u, 7 => 3u, 13 => 4u,
                _ => uint.MaxValue
            };
            return factor == uint.MaxValue ? 0 : 0x80000000u | ((uint)shift << 4) | factor;
        }

        private int ReadPFB(uint offset, out uint value)
        {
            value = 0;
            switch (offset)
            {
                case 0x20C: value = RAM.SIZE_RAM; return 0;
                case 0x410: // WC cache flush is complete on return from the trigger.
                    return 0;
                case >= 0x24C and <= 0x2BC when (offset & 0xF) == 0xC:
                    value = TilePitchStatus(pfb[(offset - 4) >> 2]); return 0;
                default:
                    if (!PFBRegister(offset)) return -2;
                    value = pfb[offset >> 2]; return 0;
            }
        }

        private int WritePFB(uint offset, uint mask, uint value)
        {
            switch (offset)
            {
                case 0x20C: // installed memory size is read-only
                case >= 0x24C and <= 0x2BC when (offset & 0xF) == 0xC:
                    return 0;
                case 0x410:
                    // Drain CPU write-combined stores, not the PGRAPH command
                    // stream. Guest RAM is a coherent host mapping. The full
                    // host fence completes prior ordinary and non-temporal stores
                    // before the write returns. Actual GPU completion remains
                    // governed by PGRAPH/PFIFO barriers and DMA publication.
                    if ((value & 0x10000) != 0) Thread.MemoryBarrier();
                    return 0;
                default:
                    if (!PFBRegister(offset)) return -2;
                    ref uint reg = ref pfb[offset >> 2];
                    reg = (reg & ~mask) | value;
                    return 0;
            }
        }
    }
}
