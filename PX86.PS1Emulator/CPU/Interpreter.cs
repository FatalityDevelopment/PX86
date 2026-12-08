using System.Runtime.CompilerServices;
using PX86.PS1Emulator.Memory;
using ICacheEntry = PX86.R3000A.ICacheEntry;

namespace PX86.PS1Emulator.CPU
{
    using GTE = PX86.GTE;

    public unsafe partial class CPU
    {
        public long RunX(long cycles)
        {
            long cyclesRan = 0;
            runState->PollingMode = false;
            while (cyclesRan < cycles)
            {
                byte doJump = runState->isBranching;
                if (runState->GlobalMaxIndex >= 0 && (uint)runState->GlobalIndex > (uint)runState->GlobalMaxIndex)
                {
                    uint nextBase = 0, offset = 0;
                    uint[] backing = execRAM;
                    if (tlb.TranslateAddress(unchecked((uint)Position), ref nextBase, ref offset, ref backing) == 0)
                    {
                        execRAM = backing;
                        ICache = backing == RAM.MainRAM ? CPU_RAM_Cache : CPU_ROM0_Cache;
                        XCache = backing == RAM.MainRAM ? CPU_RAM_XCache : CPU_ROM0_XCache;
                        runState->BaseAddress = nextBase;
                        runState->GlobalIndex = (int)(offset >> 2);
                        runState->GlobalMaxIndex = backing.Length - 1;
                        runState->OldRam = (byte)(backing == RAM.MainRAM ? 1 : 0);
                    }
                }
                if ((uint)runState->GlobalIndex >= (uint)(runState->GlobalMaxIndex + 1) ||
                    ((uint)Position & 3u) != 0 || ((CPr[12] & 2) != 0 && (uint)Position >= 0x80000000u))
                {
                    // Preserve interrupt priority when no valid instruction can be fetched.
                    if (doJump == 0 && CheckInterrupts(0))
                    {
                        cyclesRan++;
                        continue;
                    }
                    runState->isInterrupted = false;
                    CPr[8] = unchecked((uint)Position);
                    if (breakOnException)
                        return EXC_AddrError_LoadFetch;
                    ProcessException(EXC_AddrError_LoadFetch);
                    cyclesRan++;
                    continue;
                }
                uint raw32 = execRAM[runState->GlobalIndex];
                uint pc = unchecked((uint)Position);
                if (pc < 0xA0000000 && (RAM.CACHE_CONTROL[0] & 0x800) != 0)
                {
                    int line = (int)((pc >> 4) & 255);
                    int word = (int)((pc >> 2) & 3);
                    uint tag = pc & 0xFFFFF000;
                    ref uint lineTag = ref RAM.ICACHE_TAG[line];
                    if ((lineTag & 0xFFFFF000) != tag)
                        lineTag = tag;
                    if ((lineTag & (1u << word)) == 0)
                    {
                        int end = (RAM.CACHE_CONTROL[0] & 0x300) == 0 && word == 0 ? 2 : 4;
                        for (int i = word; i < end && runState->GlobalIndex + i - word < execRAM.Length; i++)
                        {
                            RAM.ICACHE_DATA[line * 4 + i] = execRAM[runState->GlobalIndex + i - word];
                            lineTag |= 1u << i;
                        }
                    }
                    raw32 = RAM.ICACHE_DATA[line * 4 + word];
                }
                // Use the actual fetched word (including guest I-cache contents).
                // A simultaneous GTE command executes before interrupt entry.
                if (doJump == 0 && CheckInterrupts(raw32))
                {
                    cyclesRan++;
                    continue;
                }
                runState->isInterrupted = false;
                ref ICacheEntry icache = ref ICache[runState->GlobalIndex];
                ref XCacheEntry xcache = ref XCache[runState->GlobalIndex];

                if (EnableBreakpoints && icache.breakPointOpType == 1)
                {
                    if (icache.breakPointResume == 0)
                    {
                        icache.breakPointResume = 1;
                        runState->isParked = true;
                        break;
                    }
                    icache.breakPointResume = 0;
                }

                int rt = 0;
                runState->NextLoadReg = 0;
                if (raw32 == 0)
                {
                    if (!icache.cacheValid || icache.u32 != 0)
                    {
                        ClearPollingRange(runState->GlobalIndex);
                        icache.u32 = 0;
                        icache.Index = -1;
                        icache.cacheValid = true;
                    }
                }
                else
                {
                    if (!icache.cacheValid || icache.u32 != raw32)
                    {
                        ClearPollingRange(runState->GlobalIndex);
                        runState->recacheCounter++;
                        icache.u32 = raw32;
                        icache.Index = (short)R3000A.Fetch(raw32);
                        icache.cacheValid = false;

                        if (icache.Index == -1)
                        {
                            int index = GTE.Fetch(raw32);
                            if (index < 0)
                                return UnknownInstruction;

                            if (GTE.FetchRegs(raw32, index, (GTE.ICacheEntry*)Unsafe.AsPointer(ref xcache.GTECache)) < 0)
                                return UnknownInstruction;

                            xcache.GTEExec = gte.ExecTable[index];
                        }
                        else
                        {
                            xcache.Exec = ExecTable[icache.Index];
                            if (R3000A.Instructions[icache.Index].RegisterCount > 0)
                                R3000A.FetchRegs(raw32, icache.Index, (ICacheEntry*)Unsafe.AsPointer(ref icache), runState->BaseAddress);
                        }

                        icache.cacheValid = true;
                    }

                    if (icache.Index == -1)
                    {
                        if ((CPr[12] & 0x40000000u) == 0)
                        {
                            CPr[13] = (CPr[13] & ~0x30000000u) | 0x20000000u;
                            rt = EXC_CoprocessorUnusable;
                        }
                        else
                        {
                            rt = xcache.GTEExec(this, gte, ref xcache.GTECache);
                            gte.CommandCount++;
                        }
                    }
                    else
                        rt = xcache.Exec(this, ref icache);
                }
                if (rt < 0)
                {
                    if (breakOnException || rt < EXC_Overflow || rt == UnknownInstruction)
                        return rt;
                    ProcessException(rt);
                    cyclesRan++;
                    continue;
                }
                // The instruction just executed read the old value. A second load
                // to the same register replaces the pending load (LWL/LWR forward it).
                if (runState->LoadReg != 0 && runState->LoadReg != runState->NextLoadReg)
                    GPr[runState->LoadReg].u32 = runState->LoadValue;
                runState->LoadReg = runState->NextLoadReg;
                runState->LoadValue = runState->NextLoadValue;
                if (doJump == 1)
                {
                    int target = runState->GlobalNewIndex;
                    runState->PollingMode = false;
                    if (runState->BranchTaken != 0 && target >= 0 &&
                        target < runState->GlobalIndex - 1 && !EnableBreakpoints && cycles > 1)
                    {
                        if (!icache.isPolling)
                            DetectPollingLoop();
                        if (icache.isPolling && icache.pollStart == target &&
                            icache.pollEnd == runState->GlobalIndex &&
                            PollingReadsAreSafe(target, runState->GlobalIndex))
                        {
                            runState->PollingMode = true;
                            PollingCounter++;
                        }
                    }
                    if ((uint)target >= (uint)execRAM.Length)
                    {
                        uint address = unchecked(runState->BaseAddress + (uint)(target * 4));
                        Position = unchecked((int)address);
                    }
                    else
                        runState->GlobalIndex = target;
                    runState->isBranching = 0;
                    if (runState->PollingMode)
                    {
                        cyclesRan++; // The delay-slot instruction has executed.
                        break;
                    }
                }
                else if (doJump == 2)
                {
                    runState->isBranching = 0;
                    if (runState->NewRam == 2)
                    {
                        CPr[8] = unchecked((uint)runState->GlobalNewAddress);
                        runState->BaseAddress = CPr[8];
                        runState->GlobalIndex = 0;
                        runState->GlobalMaxIndex = -1;
                        cyclesRan++;
                        continue;
                    }
                    if (execRAM != newRAM)
                    {
                        ICache = newRAM == RAM.MainRAM ? CPU_RAM_Cache : CPU_ROM0_Cache;
                        XCache = newRAM == RAM.MainRAM ? CPU_RAM_XCache : CPU_ROM0_XCache;
                    }
                    execRAM = newRAM;
                    runState->BaseAddress = runState->NewBaseAddress;
                    runState->GlobalIndex = runState->GlobalNewIndex;
                    runState->GlobalMaxIndex = execRAM.Length - 1;
                    runState->OldRam = runState->NewRam;
                    runState->PollingMode = false;
                }
                else
                    runState->GlobalIndex++;
                cyclesRan++;
            }
            PerformanceCounter += cyclesRan;
            return cyclesRan;
        }
    }
}
