using PX86.NDSEmulator.Memory;
using ICacheEntry = PX86.ARM946ES.ICacheEntry;

namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        public long RunX(long cycles)
        {
            long cyclesRan = 0;
            while (cyclesRan < cycles)
            {
                if (Halted || BusStalled || dmac.CPUBlocked)
                {
                    // A bus wait is not interruptible and retires no instruction.
                    if (BusStalled || dmac.CPUBlocked || !cpuio.IRQ) return cycles;
                    Halted = false;
                }
                if (cpuio.IRQ && (*CPSR & I) == 0)
                {
                    uint previous = *CPSR;
                    SetStatus((previous & ~(31u | T)) | 0x12u | I);
                    *SPSR = previous;
                    GPr[LR].u32 = runState->Address + 4;
                    runState->Address = VectorBase + 0x18;
                }
                uint address = runState->Address;
                uint status = *CPSR;
                bool thumb = (status & T) != 0;
                int width = thumb ? 2 : 4;
                ref TLB.MapEntry entry = ref tlb.fetchTable[address >> 12];
                if (entry.ramType != TLB.RAM_TYPE_CACHED && entry.ramType != TLB.RAM_TYPE_ROM)
                {
                    LastError = $"ARM9 instruction fetch: {address:X8}";
                    return -2;
                }
                uint offset = (address & ~(uint)(width - 1)) - entry.vBase;
                uint word = thumb ? entry.mem16[offset >> 1] : entry.mem32[offset >> 2];
                int region = entry.region;
                int physicalIndex = (int)(offset >> 1);
                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = RegionBreakpoints[region] + physicalIndex;
                    if (breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {address:X8}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    if (tracing) TraceInstruction(address);
                }
                ref ICacheEntry icache = ref RegionCaches[region][physicalIndex];
                ref XCacheEntry xcache = ref RegionXCaches[region][physicalIndex];
                if (icache.Width != width || icache.Raw32 != word)
                {
                    int index = thumb ? ARM946ES.FetchThumb((ushort)word) : ARM946ES.FetchARM(word);
                    if (index < 0)
                    {
                        LastError = $"ARM9 unknown instruction: {address:X8} = {word:X8}";
                        return -1;
                    }
                    if (icache.Width == 0) CacheCounter++; else RecacheCounter++;
                    fixed (ICacheEntry* p = &icache)
                    {
                        if (thumb) ARM946ES.FetchRegsThumb((ushort)word, index, p);
                        else ARM946ES.FetchRegsARM(word, index, p);
                    }
                    xcache.Exec = ExecTable[index];
                    DecodedPages[region][offset >> 12] = true;
                }

                runState->Opcode = word;
                runState->Address = address + (uint)width;
                GPr[PC].u32 = address + (thumb ? 4u : 8u);
                if (!thumb)
                {
                    bool execute = (word >> 28) switch
                    {
                        0 => (status & Z) != 0,
                        1 => (status & Z) == 0,
                        2 => (status & C) != 0,
                        3 => (status & C) == 0,
                        4 => (status & N) != 0,
                        5 => (status & N) == 0,
                        6 => (status & V) != 0,
                        7 => (status & V) == 0,
                        8 => (status & C) != 0 && (status & Z) == 0,
                        9 => (status & C) == 0 || (status & Z) != 0,
                        10 => ((status & N) != 0) == ((status & V) != 0),
                        11 => ((status & N) != 0) != ((status & V) != 0),
                        12 => (status & Z) == 0 && (((status & N) != 0) == ((status & V) != 0)),
                        13 => (status & Z) != 0 || (((status & N) != 0) != ((status & V) != 0)),
                        14 => true,
                        _ => true
                    };
                    if (!execute)
                    {
                        cyclesRan++;
                        runState->Count++;
                        continue;
                    }
                }
                int result = xcache.Exec(this, ref icache);
                if (result < 0)
                {
                    runState->Address = address;
                    if (Debugger.MemoryWatches.StoppedCpu == 0) return BreakPointOperation;
                    LastError = $"ARM9 execution: {address:X8} = {word:X8} {(thumb ? ARM946ES.DisassembleThumb((ushort)word) : ARM946ES.Disassemble(word))} ({result})";
                    return result;
                }
                cyclesRan++;
                runState->Count++;
            }
            return cyclesRan;
        }
    }
}
