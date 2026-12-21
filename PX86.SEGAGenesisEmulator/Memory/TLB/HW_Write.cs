using PX86.SEGAGenesisEmulator.HWController;

namespace PX86.SEGAGenesisEmulator.Memory
{
    public unsafe partial class TLB
    {
        internal void ResetCartridgeMapper()
        {
            if (!cartridge.BankedROM)
                return;
            cartridge.ResetMapper();
        }

        private int HW_Write_M68000(uint pAddr, int bits, uint value)
        {
            switch (pAddr & ~1u)
            {
                case >= 0x0000 and <= 0x001E:
                    if (bits == 8 && (pAddr & 1) == 0)
                        return 0;
                    return controller.Write((int)(pAddr >> 1), (byte)value, cpuio.MasterClock);

                case 0x1100:
                    if (bits == 16 || (pAddr & 1) == 0)
                    {
                        long result = z80.Synchronize(m68000.SliceCycles * 7 / 15);
                        if (result < 0)
                            return (int)result;
                        cpuio.WriteBusRequest((byte)(bits == 16 ? value >> 8 : value));
                    }
                    return 0;

                case 0x1200:
                    if (bits == 16 || (pAddr & 1) == 0)
                    {
                        long result = z80.Synchronize(m68000.SliceCycles * 7 / 15);
                        if (result < 0)
                            return (int)result;
                        cpuio.WriteReset((byte)(bits == 16 ? value >> 8 : value));
                        if (cpuio.ResetPending)
                        {
                            hw.SynchronizeAudio((int)(m68000.SliceCycles * 7));
                            z80.Reset();
                            ym2612.Reset();
                            cpuio.ResetPending = false;
                        }
                    }
                    return 0;

                case >= 0x30F2 and <= 0x30FE:
                    if (bits == 16 || (pAddr & 1) != 0)
                    {
                        int bank = (int)((pAddr & 0xE) >> 1);
                        cartridge.WriteBank(bank, (byte)value);
                    }
                    return 0;

                case 0x30F0:
                    if (bits == 16 || (pAddr & 1) != 0)
                    {
                        cartridge.WriteControl((byte)value);
                    }
                    return 0;
            }
            return -2;
        }

        private int HW_Write_VDP(uint pAddr, int bits, uint value)
        {
            ushort data = bits == 16 ? (ushort)value : (ushort)((value & 0xFF) * 0x101);
            switch (pAddr & 0xFC)
            {
                case 0x00:
                {
                    int result = vdp.Synchronize((int)(cpu == 0 ? m68000.SliceCycles * 7 :
                        z80.SliceCycles * 15));
                    if (result < 0)
                        return result;
                    return vdp.WriteData(data);
                }
                case 0x04:
                {
                    int result = vdp.Synchronize((int)(cpu == 0 ? m68000.SliceCycles * 7 :
                        z80.SliceCycles * 15));
                    if (result < 0)
                        return result;
                    return vdp.WriteControl(data);
                }
                case 0x10:
                case 0x14:
                    if (bits == 16 || (pAddr & 1) != 0)
                    {
                        if (cpu == 0)
                        {
                            long count = m68000.SliceCycles;
                            long result = z80.Synchronize(count * 7 / 15);
                            if (result < 0)
                                return (int)result;
                            hw.SynchronizeAudio((int)(count * 7));
                        }
                        else
                            hw.SynchronizeAudio((int)(z80.SliceCycles * 15));
                        psg.Write((byte)value);
                    }
                    return 0;
            }
            return -2;
        }

        private int HW_Write_Z80(uint pAddr, uint value)
        {
            switch (pAddr)
            {
                case >= 0 and <= 0x1FFF:
                    hw.SynchronizeAudio((int)(cpuio.BusGranted
                        ? m68000.SliceCycles * 7
                        : z80.SliceCycles * 15));
                    ym2612.Write((int)(pAddr & 3), (byte)value);
                    return 0;
                case >= 0x2000 and <= 0x20FF:
                    cpuio.WriteBank((byte)value);
                    return 0;
                case 0x3F11:
                case 0x3F13:
                case 0x3F15:
                case 0x3F17:
                    hw.SynchronizeAudio((int)(cpuio.BusGranted
                        ? m68000.SliceCycles * 7
                        : z80.SliceCycles * 15));
                    psg.Write((byte)value);
                    return 0;
            }
            return -2;
        }
    }
}
