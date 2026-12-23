using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Memory
{
    public unsafe partial class TLB
    {
        public int TLB_Read(Processor cpu, uint memAddr, int regIndex, int bits, bool cop2 = false)
        {
            ref MapEntry entry = ref table[memAddr >> 12];
            uint pAddr = memAddr - entry.vBase;
            int ramType = entry.ramType;
            byte* mem8 = entry.mem8;
            ushort* mem16 = entry.mem16;
            uint* mem32 = entry.mem32;
            uint isolatedWord;
            uint value;
            int rt;

            if ((cpu.CPr[12] & 0x00010000u) != 0)
            {
                // No physical cache exists. Isolated reads must not reach RAM or I/O.
                // An empty cache returns zero; the normal width/load-delay logic still applies.
                isolatedWord = 0;
                pAddr = memAddr & 3u;
                ramType = RAM_TYPE_UNCACHED;
                mem8 = (byte*)&isolatedWord;
                mem16 = (ushort*)&isolatedWord;
                mem32 = &isolatedWord;
            }
            else if (pAddr >= entry.size)
            {
                hw.LastError = $"PS1 data bus error: PC={(uint)cpu.Position:X8}, read {memAddr:X8}, width {bits}.";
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
                    int watched = Debugger.MemoryWatches.Check(mem8 + at, width, false);
                    if (watched != 0) return watched;
                }
            }
            bool isHwRead = ramType == RAM_TYPE_HW;
            if (mem8 == (byte*)RAM.MainRAM) cpu.MemoryWait += Processor.MainRamWait;

            switch (bits)
            {
                case 8:    // LB
                    if (isHwRead)
                    {
                        rt = HW_Read(pAddr, mem8, mem16, mem32, 8, out value);
                        if (rt < 0)
                            return rt;
                    }
                    else
                        value = unchecked((uint)(sbyte)mem8[pAddr]);

                    break;

                case 9:    // LBU
                    if (isHwRead)
                    {
                        rt = HW_Read(pAddr, mem8, mem16, mem32, 9, out value);
                        if (rt < 0)
                            return rt;
                    }
                    else
                        value = mem8[pAddr];

                    break;

                case 16:    // LH
                    if ((memAddr & 1u) != 0)
                    {
                        cpu.CPr[8] = memAddr;
                        return Processor.EXC_AddrError_LoadFetch;
                    }

                    if (isHwRead)
                    {
                        rt = HW_Read(pAddr, mem8, mem16, mem32, 16, out value);
                        if (rt < 0)
                            return rt;
                    }
                    else
                        value = unchecked((uint)(short)mem16[pAddr >> 1]);

                    break;

                case 17:    // LHU
                    if ((memAddr & 1u) != 0)
                    {
                        cpu.CPr[8] = memAddr;
                        return Processor.EXC_AddrError_LoadFetch;
                    }

                    if (isHwRead)
                    {
                        rt = HW_Read(pAddr, mem8, mem16, mem32, 17, out value);
                        if (rt < 0)
                            return rt;
                    }
                    else
                        value = mem16[pAddr >> 1];

                    break;

                case 32:    // LW
                    if ((memAddr & 3u) != 0)
                    {
                        cpu.CPr[8] = memAddr;
                        return Processor.EXC_AddrError_LoadFetch;
                    }

                    if (isHwRead)
                    {
                        rt = HW_Read(pAddr, mem8, mem16, mem32, 32, out value);
                        if (rt < 0)
                            return rt;
                    }
                    else
                        value = mem32[pAddr >> 2];

                    break;

                case -32:   // LWL
                {
                    if (isHwRead)
                        return Processor.NotImplementedYet;

                    uint word = mem32[pAddr >> 2];
                    int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                    uint mask = 0xFFFFFFFFu << shift;
                    uint reg = cpu.GPr[regIndex].u32;

                    if (cpu.runState->LoadReg == regIndex && regIndex != 0)
                        reg = cpu.runState->LoadValue;

                    value = (reg & ~mask) | (word << shift);
                    break;
                }

                case -33:   // LWR
                {
                    if (isHwRead)
                        return Processor.NotImplementedYet;

                    uint word = mem32[pAddr >> 2];
                    int shift = (int)(pAddr & 3u) * 8;
                    uint mask = 0xFFFFFFFFu >> shift;
                    uint reg = cpu.GPr[regIndex].u32;

                    if (cpu.runState->LoadReg == regIndex && regIndex != 0)
                        reg = cpu.runState->LoadValue;

                    value = (reg & ~mask) | (word >> shift);
                    break;
                }

                default:
                    return Processor.NotImplementedYet;
            }

            if (cop2)
                cpu.gte.WriteData(regIndex, value);
            else
            {
                cpu.runState->NextLoadReg = regIndex;
                cpu.runState->NextLoadValue = value;
            }

            return 0;
        }
    }
}
