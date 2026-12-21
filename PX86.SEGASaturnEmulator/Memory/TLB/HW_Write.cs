namespace PX86.SEGASaturnEmulator.Memory
{
    public unsafe partial class TLB
    {
        private int HW_Write(uint address, int bits, uint value)
        {
            if (address >= 0x00100000u && address < 0x00180000u)
                return hw.smpc.Write(address, bits, value);
            if (address >= 0x00180000u && address < 0x00200000u)
                return hw.backupRAM.Write(address, bits, value);
            if (address >= 0x01000000u && address < 0x01800000u && bits == 16)
            {
                hw.slaveOnChip.InputCapture();
                return 0;
            }
            if (address >= 0x01800000u && address < 0x02000000u && bits == 16)
            {
                hw.masterOnChip.InputCapture();
                return 0;
            }
            if (address >= 0x05800000u && address < 0x05900000u)
                return hw.cdBlock.Write(address, bits, value);
            if (address >= 0x05B00000u && address < 0x05C00000u)
                return hw.scsp.Write(address & 0xFFF, bits, value);
            if (address >= 0x05FE0000u && address < 0x05FF0000u)
                return hw.scu.Write(address, bits, value);
            if (address >= 0x05C00000u && address < 0x05E00000u)
                return hw.vdp1.Write(address, bits >> 3, value);
            if (address >= 0x05E00000u && address < 0x05FC0000u)
                return hw.vdp2.Write(address, bits >> 3, value);
            return -2;
        }
    }
}
