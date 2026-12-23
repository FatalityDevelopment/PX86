using CPU = PX86.SEGADreamcastEmulator.SH4.SH4;
using Ccn = PX86.SEGADreamcastEmulator.HWController.Ccn;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Read(uint address, int bits, out uint value)
        {
            if ((address & (uint)((bits >> 3) - 1)) != 0)
            {
                value = 0;
                hw.ccn.Tea = address;
                return CPU.EXC_ADDRESS_READ;
            }
            return Read(ref table[address >> 12], address, bits, out value);
        }

        // Bus masters (DMA, Maple, store queues) drive physical addresses: the MMU and the
        // privilege of the running program are not in their way.
        public int Bus_Read(uint address, int bits, out uint value)
        {
            value = 0;
            if ((address & (uint)((bits >> 3) - 1)) != 0) return CPU.EXC_ADDRESS_READ;
            busAccess = true;
            int result = Read(ref physical[address >> 12], address, bits, out value);
            busAccess = false;
            return result;
        }

        private int Read(ref MapEntry entry, uint address, int bits, out uint value)
        {
        dispatch:
            switch (entry.ramType)
            {
                case RAM_TYPE_WATCH:
                {
                    // Run the access on the page beneath, then test the operand break.
                    uint page = address >> 12;
                    table[page].ramType = WatchedType(page);
                    int watched = TLB_Read(address, bits, out value);
                    table[page].ramType = RAM_TYPE_WATCH;
                    if (watched >= 0) hw.ubc.OperandBreak(address, bits, false, value);
                    return watched;
                }
                case RAM_TYPE_MMU:
                {
                    int code = hw.ccn.Translate(address, Ccn.AccessRead, out uint pa, out uint pageMask);
                    if (code != 0)
                    {
                        value = 0;
                        return code;
                    }
                    hw.ccn.MapPage(address, pa, pageMask, false);
                    address = pa;
                    entry = ref physical[pa >> 12];
                    goto dispatch;
                }
                case RAM_TYPE_DBGWATCH:
                {
                    int stop = DebugWatch(ref entry, address, bits, false);
                    if (stop != 0) { value = 0; return stop; }
                    goto case RAM_TYPE_RAM;
                }
                case RAM_TYPE_FLASH:
                    if (hw.flash.IdMode) return hw.flash.ReadId(address - entry.vBase, bits, out value);
                    goto case RAM_TYPE_ROM;
                case RAM_TYPE_RAM:
                case RAM_TYPE_ROM:
                {
                    uint pAddr = address - entry.vBase;
                    switch (bits)
                    {
                        case 8: value = entry.mem8[pAddr]; return 0;
                        case 16: value = entry.mem16[pAddr >> 1]; return 0;
                        default: value = entry.mem32[pAddr >> 2]; return 0;
                    }
                }
                case RAM_TYPE_HW:
                {
                    int result = HW_Read(address & 0x1FFFFFFFu, bits, out value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, false);
                    return result;
                }
                case RAM_TYPE_ONCHIP:
                {
                    int result = HW_OnChip_Read(address | 0xE0000000u, bits, out value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, false);
                    return result;
                }
                case RAM_TYPE_OCRAM:
                {
                    int result = hw.ccn.ReadOCRAM(address, bits, out value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, false);
                    return result;
                }
                case RAM_TYPE_ARM7_HW:
                {
                    int result = hw.aica.ArmRead(address, bits, out value);
                    if (result == CPU.HardwareUnavailable) Unmapped(address, bits, false);
                    return result;
                }
                default:
                    value = 0;
                    return Unmapped(address, bits, false);
            }
        }
    }
}
