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

            if ((cpu.CPr[12] & 0x00010000u) != 0)
            {
                // BIOS cache-maintenance stores must not reach RAM or I/O.
                // There is no physical cache backing to update.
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

                return 0;
            }

            if (pAddr >= entry.size || ramType == RAM_TYPE_ROM)
            {
                hw.LastError = $"PS1 data bus error: PC={(uint)cpu.Position:X8}, write {memAddr:X8}, width {bits}, value {reg:X8}.";
                return Processor.EXC_BusError_Data;
            }

            // A memory watch on these bytes stops the CPU before the access (a misaligned
            // access raises its address error first).
            if (Debugger.MemoryWatches.Active && ramType != RAM_TYPE_HW)
            {
                int width = bits is 8 or 9 ? 1 : bits is 16 or 17 ? 2 : 4;
                uint at = bits < 0 ? pAddr & ~3u : pAddr;
                if (bits < 0 || (memAddr & (uint)(width - 1)) == 0)
                {
                    // SWL and SWR change part of their word.
                    uint word = *(uint*)(mem8 + (pAddr & ~3u));
                    int shift = (int)(bits == -32 ? (pAddr & 3u) ^ 3u : pAddr & 3u) * 8;
                    uint stored = bits == -32 ? word & ~(0xFFFFFFFFu >> shift) | reg >> shift
                        : bits == -33 ? word & ~(0xFFFFFFFFu << shift) | reg << shift : reg;
                    int watched = Debugger.MemoryWatches.Check(mem8 + at, width, true, stored);
                    if (watched != 0) return watched;
                }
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
