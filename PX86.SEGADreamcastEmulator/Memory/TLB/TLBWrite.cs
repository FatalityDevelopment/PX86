using CPU = PX86.SEGADreamcastEmulator.SH4.SH4;
using Ccn = PX86.SEGADreamcastEmulator.HWController.Ccn;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Write(uint address, int bits, uint value)
        {
            if ((address & (uint)((bits >> 3) - 1)) != 0)
            {
                hw.ccn.Tea = address;
                return CPU.EXC_ADDRESS_WRITE;
            }
            return Write(ref table[address >> 12], address, bits, value);
        }

        public int Bus_Write(uint address, int bits, uint value)
        {
            if ((address & (uint)((bits >> 3) - 1)) != 0) return CPU.EXC_ADDRESS_WRITE;
            busAccess = true;
            int result = Write(ref physical[address >> 12], address, bits, value);
            busAccess = false;
            return result;
        }

        private int Write(ref MapEntry entry, uint address, int bits, uint value)
        {
            // Devices see only the bus width of the access.
            value &= bits == 32 ? 0xFFFFFFFFu : (1u << bits) - 1u;
        dispatch:
            switch (entry.ramType)
            {
                case RAM_TYPE_WATCH:
                {
                    // Run the access on the page beneath, then test the operand break.
                    uint page = address >> 12;
                    table[page].ramType = WatchedType(page);
                    int watched = TLB_Write(address, bits, value);
                    table[page].ramType = RAM_TYPE_WATCH;
                    if (watched >= 0) hw.ubc.OperandBreak(address, bits, true, value);
                    return watched;
                }
                case RAM_TYPE_MMU:
                {
                    int code = hw.ccn.Translate(address, Ccn.AccessWrite, out uint pa, out uint pageMask);
                    if (code != 0)
                    {
                        return code;
                    }
                    hw.ccn.MapPage(address, pa, pageMask, true);
                    address = pa;
                    entry = ref physical[pa >> 12];
                    goto dispatch;
                }
                case RAM_TYPE_RAM:
                {
                    uint pAddr = address - entry.vBase;
                    if (entry.region == REGION_MAIN_RAM && codePages[pAddr >> 12] != 0)
                        hw.sh4.InvalidateCacheRange(REGION_MAIN_RAM, pAddr, bits >> 3);
                    else if (entry.region == REGION_AICA_RAM && (ARM7.Recompiler.JITx86_ARM7.CodeWords[pAddr >> 2] & 1) != 0)
                        hw.arm7.InvalidateCacheRange(pAddr, 1);
                    switch (bits)
                    {
                        case 8: entry.mem8[pAddr] = (byte)value; return 0;
                        case 16: entry.mem16[pAddr >> 1] = (ushort)value; return 0;
                        default: entry.mem32[pAddr >> 2] = value; return 0;
                    }
                }
                case RAM_TYPE_DBGWATCH:
                {
                    int stop = DebugWatch(ref entry, address, bits, true, value);
                    if (stop != 0) return stop;
                    goto case RAM_TYPE_RAM;
                }
                case RAM_TYPE_FLASH:
                    return hw.flash.Write(address - entry.vBase, bits, value);
                case RAM_TYPE_HW:
                {
                    int result = HW_Write(address & 0x1FFFFFFFu, bits, value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, true);
                    return result;
                }
                case RAM_TYPE_ONCHIP:
                {
                    int result = HW_OnChip_Write(address | 0xE0000000u, bits, value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, true);
                    return result;
                }
                case RAM_TYPE_OCRAM:
                {
                    int result = hw.ccn.WriteOCRAM(address, bits, value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, true);
                    return result;
                }
                case RAM_TYPE_ARM7_HW:
                {
                    int result = hw.aica.ArmWrite(address, bits, value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, true);
                    return result;
                }
                case RAM_TYPE_ROM:
                    // Nothing takes the data: a write to the boot ROM is lost.
                    return 0;
                default:
                    // Unmapped space.
                    return Unmapped(address, bits, true);
            }
        }
    }
}
