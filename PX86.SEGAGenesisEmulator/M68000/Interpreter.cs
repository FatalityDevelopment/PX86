using PX86.SEGAGenesisEmulator.Memory;
using ISA = PX86.M68000;

namespace PX86.SEGAGenesisEmulator.M68000
{
    public unsafe partial class M68000
    {
        public long RunX(long cycles)
        {
            SliceCycles = 0;
            Debugger.MemoryWatches.Cpu = 0;
            // Clocks of the last instruction that extended past the previous slice.
            long cyclesRan = SliceOverrun;
            while (cyclesRan < cycles)
            {
                SliceCycles = cyclesRan;
                if (cyclesRan * 7 >= vdp.NextEvent)
                {
                    int status = vdp.Synchronize((int)(cyclesRan * 7));
                    if (status < 0)
                        return status;
                }
                if (vdp.BusBlocked)
                {
                    // The 68000 bus is held by the VDP, not the host scheduler.
                    // Resume at the next hardware event within the same fixed slice.
                    cyclesRan = Math.Min(cycles, (vdp.NextEvent + 6L) / 7);
                    continue;
                }
                int level = vdp.InterruptLevel;
                if (level > ((*SR & I) >> 8))
                {
                    // A memory watch the last instruction hit holds the machine right after it.
                    if (Debugger.MemoryWatches.Hold68000 && Debugger.MemoryWatches.Stops(0))
                    {
                        Debugger.MemoryWatches.Cpu = -1;
                        SliceOverrun = 0;
                        return BreakPointOperation;
                    }
                    Cycles = 0;
                    int status = EnterException(24 + level, runState->Address, level);
                    if (status < 0)
                        return status;
                    vdp.AcknowledgeInterrupt(level);
                    cyclesRan += Cycles;
                    continue;
                }
                if (Stopped)
                {
                    cyclesRan = Math.Min(cycles, (vdp.NextEvent + 6L) / 7);
                    continue;
                }

                uint address = runState->Address & 0xFFFFFF;
                if ((address & 1) != 0)
                {
                    LastError = $"M68000 odd instruction address: {address:X6}";
                    return -2;
                }
                ref TLB.MapEntry entry = ref tlb.table[address >> 12];
                if (entry.ramType != TLB.RAM_TYPE_RAM && entry.ramType != TLB.RAM_TYPE_ROM &&
                    entry.ramType != TLB.RAM_TYPE_CARTRIDGE && entry.ramType != TLB.RAM_TYPE_DBGWATCH)
                {
                    LastError = $"M68000 instruction fetch: {address:X6}";
                    return -2;
                }
                if (BreakpointCount != 0)
                {
                    // Memory watches and traces count here while any is set: a hit of the last
                    // instruction stops before this one; this one's fetch reads are not watched
                    // accesses.
                    if (Debugger.MemoryWatches.Hold68000 && Debugger.MemoryWatches.Stops(0))
                    {
                        Debugger.MemoryWatches.Cpu = -1;
                        SliceOverrun = 0;
                        return BreakPointOperation;
                    }
                    Debugger.MemoryWatches.FetchCount68000 = runState->Count;
                    Debugger.MemoryWatches.FetchAt68000 = runState->Address;
                    BreakpointEntry* breakpoint = BreakpointAt(address);
                    if (breakpoint != null && breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {address:X6}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0)
                        {
                            Debugger.MemoryWatches.Cpu = -1;
                            SliceOverrun = 0;
                            return brt;
                        }
                    }
                    Debugger.Trace.Instruction(0, address);
                }
                int fetchResult = tlb.TLB_Read(address, 16, out uint word);
                if (fetchResult < 0)
                    return fetchResult;
                int index = ISA.Fetch((ushort)word, out ISA.DecodeEntry layout);
                if (index < 0)
                {
                    LastError = $"M68000 unknown instruction: {address:X6} = {word:X4}";
                    return -1;
                }
                UInt128 raw = word;
                for (uint i = 2; i < layout.Width; i += 2)
                {
                    fetchResult = tlb.TLB_Read(address + i, 16, out uint extension);
                    if (fetchResult < 0)
                        return fetchResult;
                    raw = (raw << 16) | extension;
                }
                ISA.FetchRegs(raw, index, in layout, out ISA.ICacheEntry instruction);

                int width = instruction.Width;
                uint opcode = (uint)(instruction.Raw128 >> ((width - 2) * 8));
                uint previousAddress = runState->Address;
                runState->Opcode = opcode;
                Position = previousAddress + (uint)width;
                Cycles = instruction.Cycles;
                int result = ExecTable[index](this, ref instruction);
                if (result < 0)
                {
                    Position = previousAddress;
                    LastError = $"M68000 execution: {address:X6} = {opcode:X4} ({result})";
                    return result;
                }
                GPr[PC].u32 = runState->Address;
                cyclesRan += Cycles;
                runState->Count++;
            }
            SliceCycles = 0;
            SliceOverrun = cyclesRan - cycles;
            Debugger.MemoryWatches.Cpu = -1;
            return cycles;
        }

        private int EnterException(int vector, uint address, int level)
        {
            Cycles = ISA.ExceptionCycles(vector, Cycles);
            ushort status = *SR;
            ushort nextStatus = (ushort)((status | S) & ~T);
            if (level != 0)
                nextStatus = (ushort)((nextStatus & ~I) | (level << 8));
            SetStatus(nextStatus);
            Stopped = false;
            GPr[A7].u32 -= 4;
            int result = tlb.TLB_Write(GPr[A7].u32, 32, address);
            if (result < 0)
                return result;
            GPr[A7].u32 -= 2;
            result = tlb.TLB_Write(GPr[A7].u32, 16, status);
            if (result < 0)
                return result;
            result = tlb.TLB_Read((uint)vector * 4, 32, out uint target);
            if (result < 0)
                return result;
            Position = target;
            return 0;
        }
    }
}
