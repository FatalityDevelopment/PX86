using PX86.SEGASaturnEmulator.Memory;
using ISA = PX86.M68000;

namespace PX86.SEGASaturnEmulator.M68000
{
    public unsafe partial class M68000
    {
        private ISA.ICacheEntry* ICache;
        private delegate* managed<M68000, ref ISA.ICacheEntry, int>* XCache;

        internal int BusBusyClocks;

        public long RunX(long cycles)
        {
            ushort* execRAM = tlb.ExecRAM;
            long ran = 0;
            Debugger.MemoryWatches.Cpu = 2;
            while (ran < cycles)
            {
                if (BusBusyClocks != 0)
                {
                    int elapsed = (int)Math.Min(cycles - ran, BusBusyClocks);
                    BusBusyClocks -= elapsed;
                    ran += elapsed;
                    continue;
                }
                int level = scsp.InterruptLevel;
                if (level > ((*SR & I) >> 8))
                {
                    // A memory watch the last instruction hit holds the CPU right after it.
                    if (Debugger.MemoryWatches.HoldSound)
                    {
                        Debugger.MemoryWatches.HoldSound = false;
                        BreakpointClocks = ran;
                        return BreakPointOperation;
                    }
                    Cycles = 0;
                    tlb.WaitClocks = 0;
                    int result = EnterException(24 + level, Position, level);
                    if (result < 0) return result;
                    BusBusyClocks = Cycles + tlb.WaitClocks;
                    continue;
                }
                if (Stopped) break;
                uint address = Position & 0xFFFFFF;
                if (address >= 0x100000 || (address & 1) != 0)
                {
                    LastError = $"Sound M68000 instruction address {address:X6}";
                    return -2;
                }
                uint index = (address & 0x7FFFF) >> 1;
                if (BreakpointCount != 0)
                {
                    // Memory watches count in BreakpointCount while any is set.
                    if (Debugger.MemoryWatches.HoldSound)
                    {
                        Debugger.MemoryWatches.HoldSound = false;
                        BreakpointClocks = ran;
                        return BreakPointOperation;
                    }
                    if (Breakpoints[index].OpType != 0)
                    {
                        if ((Breakpoints[index].Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {address:X6}");
                        int brt = HandleBreakpoint(Breakpoints + index);
                        if (brt < 0)
                        {
                            BreakpointClocks = ran;
                            return brt;
                        }
                    }
                    if (Traced) Program.instance?.Grpc.Executed(2, address);
                }
                ref ISA.ICacheEntry instruction = ref ICache[index];
                ref delegate* managed<M68000, ref ISA.ICacheEntry, int> execute = ref XCache[index];
                ushort word = execRAM[index];
                word = (ushort)(word << 8 | word >> 8);
                UInt128 raw = word;
                if (execute != null)
                {
                    for (uint i = 2; i < instruction.Width; i += 2)
                    {
                        ushort extension = execRAM[(index + (i >> 1)) & 0x3FFFF];
                        raw = raw << 16 | (ushort)(extension << 8 | extension >> 8);
                    }
                }
                if (execute == null || raw != instruction.Raw128)
                {
                    int decoded = ISA.Fetch(word, out ISA.DecodeEntry layout);
                    if (decoded < 0) { LastError = $"Sound M68000 unknown instruction {address:X6} = {word:X4}"; return -1; }
                    raw = word;
                    for (uint i = 2; i < layout.Width; i += 2)
                    {
                        ushort extension = execRAM[(index + (i >> 1)) & 0x3FFFF];
                        raw = raw << 16 | (ushort)(extension << 8 | extension >> 8);
                    }
                    ISA.FetchRegs(raw, decoded, in layout, out instruction);
                    execute = ExecTable[decoded];
                }
                uint old = Position;
                runState->Opcode = word;
                Position = old + instruction.Width;
                // Guest instruction fetches occupy the physical sound bus even
                // when the decoded instruction is cached on the host.
                Cycles = instruction.Cycles;
                tlb.WaitClocks = (int)(instruction.Width / 2) * SoundTLB.WaitClocksPerAccess;
                int status = execute(this, ref instruction);
                if (status < 0)
                {
                    Position = old;
                    LastError = $"Sound M68000 PC={address:X6} OPCODE={word:X4} bus={tlb.LastAccessAddress:X6}";
                    return status;
                }
                GPr[PC].u32 = Position;
                ran++;
                runState->Count++;
                BusBusyClocks = Cycles + tlb.WaitClocks - 1;
            }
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
