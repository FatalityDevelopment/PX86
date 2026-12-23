namespace PX86.SEGASaturnEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Write(uint address, int bits, uint value)
        {
            ref MapEntry entry = ref table[address >> 16];
            uint pAddr = address - entry.vBase;
            int result = -2;
            if ((address & (uint)((bits >> 3) - 1)) == 0)
            {
                switch (entry.ramType)
                {
                    case RAM_TYPE_DATA_RAM:
                        pAddr &= RAM.SIZE_SH2_DATA_RAM - 1;
                        goto case RAM_TYPE_RAM;
                    case RAM_TYPE_DBGWATCH:
                    {
                        int watch = Debugger.MemoryWatches.Check(this, address, bits >> 3, true, value);
                        if (watch < 0) return watch;
                        if (watchType[address >> 16] == RAM_TYPE_RAM) goto case RAM_TYPE_RAM;
                        break;
                    }
                    case RAM_TYPE_RAM:
                        switch (bits)
                        {
                            case 8:
                                entry.mem8[pAddr] = (byte)value;
                                return 0;
                            case 16:
                                entry.mem16[pAddr >> 1] = (ushort)((value << 8) | ((value >> 8) & 0xFFu));
                                return 0;
                            case 32:
                                entry.mem32[pAddr >> 2] = (value << 24) | ((value & 0xFF00u) << 8) | ((value >> 8) & 0xFF00u) | (value >> 24);
                                return 0;
                        }
                        break;
                    case RAM_TYPE_ZERO:
                        if (bits is 8 or 16 or 32) return 0;
                        break;
                    // A device sees only the data lanes of the bus cycle. Register
                    // contents above the access width (sign-extended MOV.W/MOV.B
                    // immediates) never reach the bus.
                    case RAM_TYPE_CARTRIDGE:
                        result = hw.expansionRAM.Write(address, bits, BusData(bits, value));
                        break;
                    case RAM_TYPE_HW:
                        result = HW_Write(pAddr, bits, BusData(bits, value));
                        break;
                    case RAM_TYPE_ONCHIP:
                        value = BusData(bits, value);
                        result = onChip.Write(address, bits, value);
                        break;
                    // Memory is always coherent here: cache purges and
                    // address-array writes have nothing to act on.
                    case RAM_TYPE_PURGE:
                        if (bits is 8 or 16 or 32) return 0;
                        break;
                    case RAM_TYPE_ADDRESS_ARRAY:
                        if (bits == 32) return 0;
                        break;
                }
            }
            if (result < 0)
            {
                LastAccessAddress = address;
                LastAccessWidth = bits;
                LastAccessWrite = true;
            }
            return result;
        }

        private static uint BusData(int bits, uint value) =>
            bits == 32 ? value : value & ((1u << bits) - 1);
    }
}
