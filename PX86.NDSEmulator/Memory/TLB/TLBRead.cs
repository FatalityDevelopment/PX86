using System.Numerics;

namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB
    {
        private static uint ReadSlot2ROM(uint address, int bits, bool slow)
        {
            // With no cartridge, the multiplexed ROM bus retains its halfword address.
            // FE08 is a representative open-bus pattern for the 10-clock setting.
            uint halfword = (address >> 1) & 0xFFFF;
            uint value = halfword | (slow ? 0xFE08u : 0u);
            if (bits == 8) return (value >> ((int)(address & 1) * 8)) & 0xFF;
            if (bits == 16) return value;
            return value | (((halfword + 1) & 0xFFFF) << 16);
        }

        public int TLB_Read(uint address, int bits, out uint value)
        {
            uint aligned = address & ~(uint)(bits / 8 - 1);
            ref MapEntry entry = ref table[aligned >> 12];
            uint pAddr = aligned - entry.vBase;
            value = 0;

            switch (entry.ramType)
            {
                case RAM_TYPE_ARM9_HW:
                    {
                        int result = HW_Read_ARM9(pAddr, entry.mem8, bits, out value);
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = false;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }
                case RAM_TYPE_ARM7_HW:
                    {
                        int result = HW_Read_ARM7(pAddr, entry.mem8, bits, out value);
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = false;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }
                case RAM_TYPE_VIDEO: case RAM_TYPE_VIDEO_OVERLAP: case RAM_TYPE_VIDEO_FIXED:
                    value = ReadVideo(ref entry, pAddr, bits);
                    if (bits == 32) value = BitOperations.RotateRight(value, (int)(address & 3) * 8);
                    else if (bits == 16 && cpu == 1) value = BitOperations.RotateRight(value, (int)(address & 1) * 8);
                    return 0;
                case RAM_TYPE_UNCONNECTED:
                case RAM_TYPE_SLOT2_LOW:
                    return 0;
                case RAM_TYPE_SLOT2_HIGH:
                    value = uint.MaxValue >> (32 - bits);
                    if (bits == 16 && cpu == 1) value = BitOperations.RotateRight(value, (int)(address & 1) * 8);
                    return 0;
                case RAM_TYPE_SLOT2_ROM: case RAM_TYPE_SLOT2_ROM_SLOW:
                    value = ReadSlot2ROM(aligned, bits, entry.ramType == RAM_TYPE_SLOT2_ROM_SLOW);
                    if (bits == 32) value = BitOperations.RotateRight(value, (int)(address & 3) * 8);
                    else if (bits == 16 && cpu == 1) value = BitOperations.RotateRight(value, (int)(address & 1) * 8);
                    return 0;
                case RAM_TYPE_ROM:
                    if (entry.region == ARM7_BIOS)
                    {
                        uint instructionAddress = arm7.GPr[ARM7.ARM7.PC].u32 - ((*arm7.CPSR & ARM7.ARM7.T) != 0 ? 4u : 8u);
                        ushort protection = *(ushort*)(pointers[ARM7_HW] + 0x308);
                        if (instructionAddress >= RAM.SIZE_ARM7_BIOS ||
                            (instructionAddress >= protection && pAddr < protection))
                        {
                            value = uint.MaxValue >> (32 - bits);
                            return 0;
                        }
                    }
                    break;
                case RAM_TYPE_CACHED:
                    break;
                case RAM_TYPE_DBGWATCH:
                    return WatchedRead(ref entry, address, aligned, bits, out value);
                default:
                    LastAccessAddress = address;
                    LastAccessWidth = bits;
                    LastAccessWrite = false;
                    LastAccessType = entry.ramType;
                    return -2;
            }

            switch (bits)
            {
                case 8: value = entry.mem8[pAddr]; break;
                case 16:
                    value = entry.mem16[pAddr >> 1];
                    if (cpu == 1)
                        value = BitOperations.RotateRight(value, (int)(address & 1) * 8);
                    break;
                case 32:
                    value = BitOperations.RotateRight(entry.mem32[pAddr >> 2], (int)(address & 3) * 8);
                    break;
                default: return -2;
            }
            return 0;
        }
    }
}
