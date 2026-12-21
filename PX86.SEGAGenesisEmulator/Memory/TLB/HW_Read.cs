namespace PX86.SEGAGenesisEmulator.Memory
{
    public unsafe partial class TLB
    {
        private int HW_Read_M68000(uint pAddr, int bits, out uint value)
        {
            value = 0;
            switch (pAddr & ~1u)
            {
                case 0x0000:
                    value = cpuio.Version;
                    if (bits == 16)
                        value |= value << 8;
                    return 0;

                case >= 0x0002 and <= 0x001E:
                    value = controller.Read((int)(pAddr >> 1));
                    if (bits == 16)
                        value |= value << 8;
                    return 0;

                case 0x1100:
                    value = cpuio.BusGranted ? 0u : 1u;
                    if (bits == 16)
                        value <<= 8;
                    else if ((pAddr & 1) != 0)
                        value = 0;
                    return 0;

                case 0x30F0:
                    if (bits == 16 || (pAddr & 1) != 0)
                        value = cartridge.SRAMControl;
                    return 0;
            }
            return -2;
        }

        private int HW_Read_Z80(uint pAddr, out uint value)
        {
            switch (pAddr)
            {
                case >= 0 and <= 0x1FFF:
                    hw.SynchronizeAudio((int)(cpuio.BusGranted
                        ? m68000.SliceCycles * 7
                        : z80.SliceCycles * 15));
                    value = ym2612.ReadStatus();
                    return 0;
                case >= 0x3F04 and <= 0x3F0F:
                    return HW_Read_VDP(pAddr & 0x1F, 8, out value);
                default:
                    value = 0;
                    return -2;
            }
        }

        private int HW_Read_VDP(uint pAddr, int bits, out uint value)
        {
            ushort data;
            int result;
            value = 0;
            switch (pAddr & 0xFC)
            {
                case 0x00:
                    result = vdp.Synchronize((int)(cpu == 0 ? m68000.SliceCycles * 7 :
                        z80.SliceCycles * 15));
                    if (result < 0)
                        return result;
                    result = vdp.ReadData(out data);
                    break;
                case 0x04:
                    result = vdp.Synchronize((int)(cpu == 0 ? m68000.SliceCycles * 7 :
                        z80.SliceCycles * 15));
                    if (result < 0)
                        return result;
                    result = vdp.ReadControl(out data);
                    break;
                case 0x08:
                case 0x0C:
                    result = vdp.Synchronize((int)(cpu == 0 ? m68000.SliceCycles * 7 :
                        z80.SliceCycles * 15));
                    if (result < 0)
                        return result;
                    result = vdp.ReadHV(out data);
                    break;
                default:
                    return -2;
            }

            switch (bits)
            {
                case 8:
                    value = (pAddr & 1) == 0 ? (uint)(data >> 8) : (uint)(data & 0xFF);
                    break;
                case 16:
                    value = data;
                    break;
            }
            return result;
        }
    }
}
