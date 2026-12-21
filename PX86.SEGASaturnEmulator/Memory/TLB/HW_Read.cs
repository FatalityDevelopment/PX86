namespace PX86.SEGASaturnEmulator.Memory
{
    public unsafe partial class TLB
    {
        private int HW_Read(uint address, int bits, out uint value)
        {
            if (address >= 0x00100000u && address < 0x00180000u)
                return hw.smpc.Read(address, bits, out value);
            if (address >= 0x00180000u && address < 0x00200000u)
                return hw.backupRAM.Read(address, bits, out value);
            if (address >= 0x01000000u && address < 0x02000000u)
            {
                // MINIT/SINIT are write-only input-capture strobes.
                switch (bits)
                {
                    case 8: value = 0xFF; return 0;
                    case 16: value = 0xFFFF; return 0;
                    case 32: value = 0xFFFFFFFF; return 0;
                }
                value = 0;
                return -2;
            }
            if (address >= 0x05800000u && address < 0x05900000u)
                return hw.cdBlock.Read(address, bits, out value);
            if (address >= 0x05B00000u && address < 0x05C00000u)
                return hw.scsp.Read(address & 0xFFF, bits, out value);
            if (address >= 0x05FE0000u && address < 0x05FF0000u)
                return hw.scu.Read(address, bits, out value);
            if (address >= 0x05C00000u && address < 0x05E00000u)
                return hw.vdp1.Read(address, bits >> 3, out value);
            if (address >= 0x05E00000u && address < 0x05FC0000u)
                return hw.vdp2.Read(address, bits >> 3, out value);
            value = 0;
            return -2;
        }
    }
}
