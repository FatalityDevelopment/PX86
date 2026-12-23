using PX86.SEGAGenesisEmulator.Memory;
using ISA = PX86.Z80;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80
    {
        public long Synchronize(long masterCount)
        {
            long elapsed = masterCount - synchronizedCount;
            if (elapsed <= 0)
                return 0;

            // A catch-up inside a 68000 access leaves the accessor that one's.
            int accessor = Debugger.MemoryWatches.Cpu;
            Debugger.MemoryWatches.Z80CatchUp = accessor == 0;
            long result = RunX(elapsed);
            Debugger.MemoryWatches.Cpu = accessor;
            // A breakpoint stops the Z80 where it is: a later call runs the rest of the slice. A
            // watch hit holds it there through catch-ups; the slice's own run stops on it.
            if (result == BreakPointOperation)
            {
                synchronizedCount = SliceCycles;
                return accessor == 0 && Debugger.MemoryWatches.HoldZ80 ? 0 : result;
            }
            synchronizedCount = masterCount;
            SliceCycles = synchronizedCount;
            return result;
        }

        public long RunX(long cycles)
        {
            long cyclesRan = 0;
            Debugger.MemoryWatches.Cpu = 1;
            while (cyclesRan < cycles)
            {
                SliceCycles = synchronizedCount + cyclesRan;
                if (cpuio.ResetAsserted || cpuio.BusGranted || cpuio.BusRequest)
                    return cycles;
                if (runState->ClocksRemaining != 0)
                {
                    int elapsed = (int)Math.Min(cycles - cyclesRan, runState->ClocksRemaining);
                    runState->ClocksRemaining -= elapsed;
                    cyclesRan += elapsed;
                    continue;
                }
                if (vdp.Z80Interrupt && *IFF1 != 0 && InterruptDelay == 0)
                {
                    // A memory watch the last instruction hit holds the machine right after it.
                    if (Debugger.MemoryWatches.HoldZ80 && Debugger.MemoryWatches.Stops(1)) return BreakPointOperation;
                    *IFF1 = *IFF2 = 0;
                    Halted = false;
                    GPr[IR].u8 = (byte)((GPr[IR].u8 & 0x80) | ((GPr[IR].u8 + 1) & 0x7F));
                    uint address = runState->Address;
                    GPr[SP].u16--;
                    int status = tlb.TLB_Write(GPr[SP].u16, 8, address >> 8);
                    if (status < 0)
                        return status;
                    GPr[SP].u16--;
                    status = tlb.TLB_Write(GPr[SP].u16, 8, address & 255);
                    if (status < 0)
                        return status;
                    if (*IM == 2)
                    {
                        ushort table = (ushort)((GPr[IR].u8H << 8) | 0xFF);
                        status = tlb.TLB_Read(table, 8, out uint low);
                        if (status < 0)
                            return status;
                        status = tlb.TLB_Read(unchecked((ushort)(table + 1)), 8, out uint high);
                        if (status < 0)
                            return status;
                        Position = low | (high << 8);
                    }
                    else
                    {
                        Position = 0x38;
                    }
                    // Interrupt acknowledge and stack writes consume 13 T-states;
                    // IM 2 additionally reads the two-byte vector from memory.
                    runState->ClocksRemaining = *IM == 2 ? 19 : 13;
                    continue;
                }
                if (Halted)
                {
                    GPr[IR].u8 = (byte)((GPr[IR].u8 & 0x80) | ((GPr[IR].u8 + 1) & 0x7F));
                    runState->ClocksRemaining = 4;
                    continue;
                }

                ushort pc = (ushort)runState->Address;
                if (BreakpointCount != 0)
                {
                    // Memory watches and traces count here while any is set: a hit of the last
                    // instruction stops before this one; this one's fetch reads are not watched
                    // accesses.
                    if (Debugger.MemoryWatches.HoldZ80 && Debugger.MemoryWatches.Stops(1)) return BreakPointOperation;
                    Debugger.MemoryWatches.FetchCountZ80 = runState->Count;
                    Debugger.MemoryWatches.FetchAtZ80 = runState->Address;
                    BreakpointEntry* breakpoint = BreakpointAt(pc);
                    if (breakpoint != null && breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {pc:X4}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    Debugger.Trace.Instruction(1, pc);
                }
                ref TLB.MapEntry map = ref tlb.table[pc >> 12];
                switch (map.ramType)
                {
                    case TLB.RAM_TYPE_RAM:
                    case TLB.RAM_TYPE_DBGWATCH:
                        break;
                    case TLB.RAM_TYPE_M68000_BANK:
                    {
                        uint bankAddress = cpuio.Z80Bank | (uint)(pc - 0x8000);
                        switch (tlb.peer.table[bankAddress >> 12].ramType)
                        {
                            case TLB.RAM_TYPE_RAM:
                            case TLB.RAM_TYPE_ROM:
                            case TLB.RAM_TYPE_CARTRIDGE:
                            case TLB.RAM_TYPE_DBGWATCH:
                                break;
                            default:
                                LastError = $"Z80 instruction fetch: {pc:X4}; M68000 address={bankAddress:X6}";
                                return -2;
                        }
                        break;
                    }
                    default:
                        LastError = $"Z80 instruction fetch: {pc:X4}";
                        return -2;
                }
                int fetchResult = tlb.TLB_Read(pc, 8, out uint first);
                if (fetchResult < 0)
                    return fetchResult;
                int ignoredPrefixes = 0;
                ushort fetchAddress = pc;
                uint raw = first;
                byte opcode = (byte)first;
                int page = ISA.PrefixTable[opcode];
                int fetched = 1;
                int refresh = 1;
                if (page != 0)
                {
                    fetchResult = tlb.TLB_Read(unchecked((ushort)(fetchAddress + 1)), 8, out uint second);
                    if (fetchResult < 0)
                        return fetchResult;
                    while ((page == 3 || page == 4) &&
                        (second == 0xDD || second == 0xFD || second == 0xED))
                    {
                        ignoredPrefixes++;
                        if (ignoredPrefixes == 0x10000)
                        {
                            LastError = $"Z80 prefix stream spans the entire address space: {pc:X4}";
                            return -1;
                        }
                        fetchAddress = unchecked((ushort)(fetchAddress + 1));
                        raw = second;
                        page = ISA.PrefixTable[(byte)second];
                        fetchResult = tlb.TLB_Read(unchecked((ushort)(fetchAddress + 1)), 8, out second);
                        if (fetchResult < 0)
                            return fetchResult;
                    }
                    opcode = (byte)second;
                    raw |= second << 8;
                    fetched = refresh = 2;
                    if ((page == 3 || page == 4) && opcode == 0xCB)
                    {
                        fetchResult = tlb.TLB_Read(unchecked((ushort)(fetchAddress + 2)), 8, out uint displacement);
                        if (fetchResult < 0)
                            return fetchResult;
                        fetchResult = tlb.TLB_Read(unchecked((ushort)(fetchAddress + 3)), 8, out uint extension);
                        if (fetchResult < 0)
                            return fetchResult;
                        raw |= (displacement << 16) | (extension << 24);
                        opcode = (byte)extension;
                        page += 2;
                        fetched = 4;
                    }
                }
                int index = ISA.Fetch(page, opcode, out ISA.DecodeEntry layout);
                if (index < 0)
                {
                    LastError = $"Z80 unknown instruction: {pc:X4} = {raw:X8}";
                    return -1;
                }
                for (int i = fetched; i < layout.Width; i++)
                {
                    fetchResult = tlb.TLB_Read(unchecked((ushort)(fetchAddress + i)), 8, out uint part);
                    if (fetchResult < 0)
                        return fetchResult;
                    raw |= part << (i * 8);
                }
                ISA.FetchRegs(raw, index, in layout, out ISA.ICacheEntry instruction);

                uint rawOpcode = instruction.Raw32;
                runState->Opcode = rawOpcode;
                Position = unchecked((ushort)(fetchAddress + instruction.Width));
                GPr[IR].u8 = (byte)((GPr[IR].u8 & 0x80) | ((GPr[IR].u8 + refresh + ignoredPrefixes) & 0x7F));
                // Every M1 fetch uses four clocks; ordinary operand reads use three.
                // The handler accounts for its data-bus and internal machine cycles.
                instructionClocks = instruction.Width * 3 + refresh + ignoredPrefixes * 4;
                int result = ExecTable[index](this, ref instruction);
                if (result < 0)
                {
                    Position = pc;
                    LastError = $"Z80 execution: {pc:X4} = {rawOpcode:X8} ({result})";
                    return result;
                }
                runState->Address &= 0xFFFF;
                GPr[PC].u16 = (ushort)runState->Address;
                if (InterruptDelay != 0)
                    InterruptDelay--;
                runState->ClocksRemaining = instructionClocks;
                runState->Count++;
            }
            SliceCycles = synchronizedCount + cyclesRan;
            return cyclesRan;
        }
    }
}
