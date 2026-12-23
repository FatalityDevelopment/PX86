namespace PX86.SEGAGenesisEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Write(uint address, int bits, uint value)
        {
            address &= addressMask;
            ref MapEntry entry = ref table[address >> 12];
            uint pAddr = address - entry.vBase;

            switch (entry.ramType)
            {
                case RAM_TYPE_M68000_HW:
                    {
                        int result = -2;
                        switch (bits)
                        {
                            case 8:
                            case 16:
                                result = HW_Write_M68000(pAddr, bits, value);
                                break;
                            case 32:
                                result = HW_Write_M68000(pAddr, 16, value >> 16);
                                if (result < 0)
                                    break;
                                return TLB_Write(address + 2, 16, value & 0xFFFF);
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = true;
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
                                result = HW_Write_VDP(pAddr, bits, value);
                                break;
                            case 32:
                                result = HW_Write_VDP(pAddr, 16, value >> 16);
                                if (result < 0)
                                    break;
                                return TLB_Write(address + 2, 16, value & 0xFFFF);
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = true;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_Z80_HW:
                    {
                        int result = bits == 8 ? HW_Write_Z80(pAddr, value) : -2;
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = true;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_CARTRIDGE:
                    switch (bits)
                    {
                        case 8:
                            cartridge.Write(address, (byte)value);
                            return 0;
                        case 16:
                            cartridge.Write(address, (byte)(value >> 8));
                            cartridge.Write(address + 1, (byte)value);
                            return 0;
                        case 32:
                            cartridge.Write(address, (byte)(value >> 24));
                            cartridge.Write(address + 1, (byte)(value >> 16));
                            return TLB_Write(address + 2, 16, value & 0xFFFF);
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
                                    result = peer.TLB_Write(pAddr, 8, value & 0xFF);
                                    break;
                                case 16:
                                    result = peer.TLB_Write(pAddr, 8, (value >> 8) & 0xFF);
                                    break;
                                case 32:
                                    result = peer.TLB_Write(pAddr, 8, value >> 24);
                                    if (result < 0)
                                        break;
                                    return TLB_Write(address + 2, 16, value & 0xFFFF);
                            }
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = true;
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
                                    result = HW_Write_VDP(target - mapped.vBase, 8, value);
                                    break;
                                default:
                                    result = peer.TLB_Write(target, 8, value);
                                    break;
                            }
                        }
                        if (result < 0)
                        {
                            LastAccessAddress = address;
                            LastAccessWidth = bits;
                            LastAccessWrite = true;
                            LastAccessType = entry.ramType;
                        }
                        return result;
                    }

                case RAM_TYPE_ROM:
                    switch (bits)
                    {
                        case 8:
                        case 16:
                            return 0;
                        case 32:
                            if (cpu != 0 || (address & 1) != 0)
                                return -2;
                            if ((address & 0xFFF) == 0xFFE)
                                return TLB_Write(address + 2, 16, value & 0xFFFF);
                            return 0;
                        default:
                            return -2;
                    }

                case RAM_TYPE_DBGWATCH:
                    Debugger.MemoryWatches.Check(this, address, bits >> 3, true, value);
                    if (watchType[address >> 12] == RAM_TYPE_CARTRIDGE)
                        goto case RAM_TYPE_CARTRIDGE;
                    if (watchType[address >> 12] == RAM_TYPE_ROM)
                        goto case RAM_TYPE_ROM;
                    break;

                case RAM_TYPE_RAM:
                    break;

                default:
                    LastAccessAddress = address;
                    LastAccessWidth = bits;
                    LastAccessWrite = true;
                    LastAccessType = entry.ramType;
                    return -2;
            }

            switch (bits)
            {
                case 8:
                    entry.mem8[pAddr] = (byte)value;
                    break;

                case 16:
                    if (cpu != 0 || (address & 1) != 0)
                        return -2;
                    value = ((value & 0xFF00) >> 8) | ((value & 0xFF) << 8);
                    entry.mem16[pAddr >> 1] = (ushort)value;
                    break;

                case 32:
                    if (cpu != 0 || (address & 1) != 0)
                        return -2;
                    if ((address & 0xFFF) == 0xFFE)
                    {
                        uint high = value >> 16;
                        entry.mem16[pAddr >> 1] = (ushort)((high >> 8) | ((high & 0xFF) << 8));
                        return TLB_Write(address + 2, 16, value & 0xFFFF);
                    }
                    value = (value >> 24) | ((value >> 8) & 0xFF00) |
                        ((value << 8) & 0xFF0000) | (value << 24);
                    *(uint*)(entry.mem8 + pAddr) = value;
                    break;

                default:
                    return -2;
            }
            return 0;
        }
    }
}
