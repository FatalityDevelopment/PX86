namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Write(uint address, int bits, uint value)
        {
            uint aligned = address & ~(uint)(bits / 8 - 1);
            ref MapEntry entry = ref writeTable[aligned >> 12];
            uint pAddr = aligned - entry.vBase;

            switch (entry.ramType)
            {
                case RAM_TYPE_ARM9_HW:
                    {
                        int result = HW_Write_ARM9(pAddr, entry.mem8, bits, value);
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = true;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }
                case RAM_TYPE_ARM7_HW:
                    {
                        int result = HW_Write_ARM7(pAddr, entry.mem8, bits, value);
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = true;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }
                case RAM_TYPE_VIDEO: case RAM_TYPE_VIDEO_OVERLAP: case RAM_TYPE_VIDEO_FIXED:
                    WriteVideo(ref entry, pAddr, bits, value);
                    return 0;
                case RAM_TYPE_ROM:
                case RAM_TYPE_UNCONNECTED:
                case RAM_TYPE_SLOT2_LOW: case RAM_TYPE_SLOT2_HIGH:
                case RAM_TYPE_SLOT2_ROM: case RAM_TYPE_SLOT2_ROM_SLOW:
                    // A bus store cannot change ROM or an unconnected device.
                    return 0;
                case RAM_TYPE_CACHED:
                    break;
                case RAM_TYPE_DBGWATCH:
                    return WatchedWrite(ref entry, address, aligned, bits, value);
                default:
                    LastAccessAddress = address;
                    LastAccessWidth = bits;
                    LastAccessWrite = true;
                    LastAccessType = entry.ramType;
                    return -2;
            }

            switch (bits)
            {
                case 8: entry.mem8[pAddr] = (byte)value; break;
                case 16: entry.mem16[pAddr >> 1] = (ushort)value; break;
                case 32: entry.mem32[pAddr >> 2] = value; break;
                default: return -2;
            }

            switch (entry.region)
            {
                case MAIN_RAM:
                case SHARED_WRAM:
                    arm9.InvalidateICacheWrite(entry.region, (int)pAddr);
                    arm7.InvalidateICacheWrite(entry.region, (int)pAddr);
                    break;
                case ITCM:
                    arm9.InvalidateICacheWrite(entry.region, (int)pAddr);
                    break;
                case ARM7_WRAM: case VRAM:
                    arm7.InvalidateICacheWrite(entry.region, (int)pAddr);
                    break;
            }
            return 0;
        }
    }
}
