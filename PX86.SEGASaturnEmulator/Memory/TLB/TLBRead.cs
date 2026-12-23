namespace PX86.SEGASaturnEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Read(uint address, int bits, out uint value)
        {
            ref MapEntry entry = ref table[address >> 16];
            uint pAddr = address - entry.vBase;
            value = 0;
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
                        int watch = Debugger.MemoryWatches.Check(this, address, bits >> 3, false);
                        if (watch < 0) return watch;
                        goto case RAM_TYPE_RAM;
                    }
                    case RAM_TYPE_RAM:
                    case RAM_TYPE_ROM:
                        switch (bits)
                        {
                            case 8:
                                value = entry.mem8[pAddr];
                                return 0;
                            case 16:
                                value = (ushort)((entry.mem16[pAddr >> 1] << 8) | (entry.mem16[pAddr >> 1] >> 8));
                                return 0;
                            case 32:
                                uint raw = entry.mem32[pAddr >> 2];
                                value = (raw << 24) | ((raw & 0xFF00u) << 8) | ((raw >> 8) & 0xFF00u) | (raw >> 24);
                                return 0;
                        }
                        break;
                    case RAM_TYPE_ZERO:
                        // Development target option switches are active-low. The
                        // unpopulated retail range still returns zero. Only the
                        // configuration word is driven, not the surrounding region.
                        if (hw.DevelopmentSwitchPort && (address & 0x07FFFFFEu) == 0x00400000u)
                        {
                            if (bits == 8) { value = 0xFF; return 0; }
                            if (bits == 16) { value = 0xFFFF; return 0; }
                            if (bits == 32) { value = 0xFFFF0000; return 0; }
                        }
                        if (bits is 8 or 16 or 32) return 0;
                        break;
                    case RAM_TYPE_CARTRIDGE:
                        result = hw.expansionRAM.Read(address, bits, out value);
                        break;
                    case RAM_TYPE_HW:
                        result = HW_Read(pAddr, bits, out value);
                        break;
                    // No cache state is kept: the address array reads as empty
                    // (no valid lines) and the purge space drives no data.
                    case RAM_TYPE_ADDRESS_ARRAY:
                        if (bits == 32) return 0;
                        break;
                    case RAM_TYPE_PURGE:
                        if (bits is 8 or 16 or 32)
                        {
                            value = bits == 32 ? uint.MaxValue : (1u << bits) - 1;
                            return 0;
                        }
                        break;
                    case RAM_TYPE_ONCHIP:
                        result = onChip.Read(address, bits, out value);
                        break;
                }
            }
            if (result < 0)
            {
                LastAccessAddress = address;
                LastAccessWidth = bits;
                LastAccessWrite = false;
            }
            return result;
        }
    }
}
