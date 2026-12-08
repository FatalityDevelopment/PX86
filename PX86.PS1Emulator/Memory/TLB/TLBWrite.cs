using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Write(Processor cpu, uint memAddr, int regIndex, int bits, bool cop2 = false)
        {
            ref MapEntry entry = ref table[memAddr >> 12];
            uint pAddr = memAddr - entry.vBase;
            int ramType = entry.ramType;
            byte* mem8 = entry.mem8;
            ushort* mem16 = entry.mem16;
            uint* mem32 = entry.mem32;
            uint reg = cop2 ? cpu.gte.ReadData(regIndex) : cpu.GPr[regIndex].u32;

            if (IsolatedCacheMode)
            {
                // Isolated accesses select cache SRAM by address bits, not the bus mapping.
                switch (bits)
                {
                    case 8:
                    case -32:
                    case -33:
                        break;

                    case 16:
                        if ((memAddr & 1u) != 0)
                        {
                            cpu.CPr[8] = memAddr;
                            return Processor.EXC_AddrError_Store;
                        }
                        break;

                    case 32:
                        if ((memAddr & 3u) != 0)
                        {
                            cpu.CPr[8] = memAddr;
                            return Processor.EXC_AddrError_Store;
                        }
                        break;

                    default:
                        return Processor.NotImplementedYet;
                }

                uint control = RAM.CACHE_CONTROL[0];
                if ((control & 4u) != 0)
                    RAM.ICACHE_TAG[(memAddr >> 4) & 255] = (reg & 15u) | (memAddr & 0xFFFFF000u);
                else if ((control & 0x800u) != 0)
                    IsolatedCacheEntry.mem32[(memAddr >> 2) & 1023] = reg;

                return 0;
            }

            if (pAddr >= entry.size || ramType == RAM_TYPE_ROM)
            {
                hw.LastError = $"PS1 data bus error: PC={(uint)cpu.Position:X8}, write {memAddr:X8}, width {bits}, value {reg:X8}.";
                return Processor.EXC_BusError_Data;
            }

            bool invalidateCPUCache = tableHandles[memAddr >> 12].backing32 == RAM.MainRAM;

            bool isHwWrite = ramType == RAM_TYPE_HW;

            switch (bits)
            {
                case 8:    // SB
                    if (isHwWrite)
                        return HW_Write(pAddr, mem8, mem16, mem32, 8, reg);

                    mem8[pAddr] = (byte)reg;
                    break;

                case 16:    // SH
                    if ((memAddr & 1u) != 0)
                    {
                        cpu.CPr[8] = memAddr;
                        return Processor.EXC_AddrError_Store;
                    }

                    if (isHwWrite)
                        return HW_Write(pAddr, mem8, mem16, mem32, 16, reg);

                    mem16[pAddr >> 1] = (ushort)reg;
                    break;

                case 32:    // SW
                    if ((memAddr & 3u) != 0)
                    {
                        cpu.CPr[8] = memAddr;
                        return Processor.EXC_AddrError_Store;
                    }

                    if (isHwWrite)
                        return HW_Write(pAddr, mem8, mem16, mem32, 32, reg);

                    mem32[pAddr >> 2] = reg;
                    break;

                case -32:   // SWL
                {
                    if (isHwWrite)
                        return Processor.NotImplementedYet;

                    uint word = mem32[pAddr >> 2];
                    int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                    uint mask = 0xFFFFFFFFu >> shift;
                    mem32[pAddr >> 2] = (word & ~mask) | (reg >> shift);
                    break;
                }

                case -33:   // SWR
                {
                    if (isHwWrite)
                        return Processor.NotImplementedYet;

                    uint word = mem32[pAddr >> 2];
                    int shift = (int)(pAddr & 3u) * 8;
                    uint mask = 0xFFFFFFFFu << shift;
                    mem32[pAddr >> 2] = (word & ~mask) | (reg << shift);
                    break;
                }

                default:
                    return Processor.NotImplementedYet;
            }

            if (invalidateCPUCache)
                cpu.InvalidateICacheWrite((int)(pAddr >> 2));

            return 0;
        }
    }
}
