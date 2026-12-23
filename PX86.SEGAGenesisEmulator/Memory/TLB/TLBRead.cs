namespace PX86.SEGAGenesisEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Read(uint address, int bits, out uint value)
        {
            address &= addressMask;
            ref MapEntry entry = ref table[address >> 12];
            uint pAddr = address - entry.vBase;
            value = 0;

            switch (entry.ramType)
            {
                case RAM_TYPE_M68000_HW:
                    {
                        int result = -2;
                        switch (bits)
                        {
                            case 8:
                            case 16:
                                result = HW_Read_M68000(pAddr, bits, out value);
                                break;
                            case 32:
                                result = HW_Read_M68000(pAddr, 16, out uint high);
                                if (result < 0)
                                    break;
                                result = TLB_Read(address + 2, 16, out uint low);
                                value = (high << 16) | low;
                                return result;
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = false;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_VDP:
                    {
                        int result = -2;
                        switch (bits)
                        {
                            case 8:
                            case 16:
                                result = HW_Read_VDP(pAddr, bits, out value);
                                break;
                            case 32:
                                result = HW_Read_VDP(pAddr, 16, out uint high);
                                if (result < 0)
                                    break;
                                result = TLB_Read(address + 2, 16, out uint low);
                                value = (high << 16) | low;
                                return result;
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = false;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_Z80_HW:
                    {
                        int result = bits == 8 ? HW_Read_Z80(pAddr, out value) : -2;
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = false;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_CARTRIDGE:
                    switch (bits)
                    {
                        case 8:
                            value = cartridge.Read(address);
                            return 0;
                        case 16:
                            value = ((uint)cartridge.Read(address) << 8) | cartridge.Read(address + 1);
                            return 0;
                        case 32:
                            value = ((uint)cartridge.Read(address) << 8) | cartridge.Read(address + 1);
                            int result = TLB_Read(address + 2, 16, out uint low);
                            value = (value << 16) | low;
                            return result;
                        default:
                            return -2;
                    }

                case RAM_TYPE_Z80_BUS:
                    {
                        int result = -2;
                        if (cpuio.BusGranted)
                        {
                            switch (bits)
                            {
                                case 8:
                                    result = peer.TLB_Read(pAddr, 8, out value);
                                    break;
                                case 16:
                                    result = peer.TLB_Read(pAddr, 8, out value);
                                    if (result < 0)
                                        break;
                                    value |= value << 8;
                                    return 0;
                                case 32:
                                    result = peer.TLB_Read(pAddr, 8, out uint high);
                                    if (result < 0)
                                        break;
                                    high |= high << 8;
                                    result = TLB_Read(address + 2, 16, out uint low);
                                    value = (high << 16) | low;
                                    return result;
                            }
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = false;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_M68000_BANK:
                    {
                        uint target = cpuio.Z80Bank | pAddr;
                        int result = -2;
                        if (bits == 8 && (target & 0xFF0000) != 0xA00000)
                        {
                            ref MapEntry mapped = ref peer.table[target >> 12];
                            switch (mapped.ramType)
                            {
                                case RAM_TYPE_VDP:
                                    result = HW_Read_VDP(target - mapped.vBase, 8, out value);
                                    break;
                                default:
                                    result = peer.TLB_Read(target, 8, out value);
                                    break;
                            }
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = false;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_DBGWATCH:
                    Debugger.MemoryWatches.Check(this, address, bits >> 3, false, 0);
                    if (watchType[address >> 12] == RAM_TYPE_CARTRIDGE)
                        goto case RAM_TYPE_CARTRIDGE;
                    break;

                case RAM_TYPE_RAM:
                case RAM_TYPE_ROM:
                    break;

                default:
                    LastAccessAddress = address;
                    LastAccessWidth = bits;
                    LastAccessWrite = false;
                    LastAccessType = entry.ramType;
                    return -2;
            }

            switch (bits)
            {
                case 8:
                    value = entry.mem8[pAddr];
                    break;

                case 16:
                    if (cpu != 0 || (address & 1) != 0)
                        return -2;
                    value = entry.mem16[pAddr >> 1];
                    value = (value >> 8) | ((value & 0xFF) << 8);
                    break;

                case 32:
                    if (cpu != 0 || (address & 1) != 0)
                        return -2;
                    if ((address & 0xFFF) == 0xFFE)
                    {
                        uint high = entry.mem16[pAddr >> 1];
                        high = (high >> 8) | ((high & 0xFF) << 8);
                        int result = TLB_Read(address + 2, 16, out uint low);
                        value = (high << 16) | low;
                        return result;
                    }
                    value = *(uint*)(entry.mem8 + pAddr);
                    value = (value >> 24) | ((value >> 8) & 0xFF00) |
                        ((value << 8) & 0xFF0000) | (value << 24);
                    break;

                default:
                    return -2;
            }
            return 0;
        }
    }
}
