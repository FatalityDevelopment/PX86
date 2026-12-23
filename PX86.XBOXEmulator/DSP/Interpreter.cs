using ICacheEntry = PX86.DSP56300.ICacheEntry;
using static PX86.DSP56300;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        public int RunX(int cycles)
        {
            if (cycles <= 0 || !Running || Waiting)
                return 0;

            int ran = 0;
            // P memory and decoded cache are stable for the entire synchronous slice.
            fixed (XCacheEntry* entries = cache)
            while (ran < cycles && Running && !Waiting)
            {
                uint pc = runState.GlobalIndex;
                if (pc >= p.Length)
                {
                    LastError = $"Xbox {Name} DSP P-memory address unavailable: PC={pc:X6}.";
                    runState.TotalCycles += (uint)ran;
                    runState.RetiredInstructions += (uint)ran;
                    return -2;
                }

                // Also entered while tracing (the count is biased).
                if (BreakpointCount != 0)
                {
                    if (Breakpoints[pc].OpType != 0)
                    {
                        if ((Breakpoints[pc].Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] {Name} DSP Marker Hit: {pc:X6}");
                        int brt = HandleBreakpoint(Breakpoints + pc);
                        if (brt < 0)
                        {
                            runState.TotalCycles += (uint)ran;
                            runState.RetiredInstructions += (uint)ran;
                            return brt;
                        }
                    }
                    if (Tracing) GameConsole.ActiveConsole?.Grpc?.Executed(Global ? 1 : 2, pc * 4);
                }
                ref XCacheEntry execution = ref entries[pc];
                if (!execution.Valid)
                {
                    int result = Fetch(pc, ref execution);
                    if (result < 0)
                    {
                        LastError = $"Xbox {Name} DSP instruction unavailable: PC={pc:X6} opcode={p[pc]:X6} decode={result}.";
                        runState.TotalCycles += (uint)ran;
                        runState.RetiredInstructions += (uint)ran;
                        return -2;
                    }
                }

                ref ICacheEntry instruction = ref execution.Instruction;
                runState.GlobalIndex = (pc + (uint)instruction.Width) & 0xFFFFFF;
                int resultExec = execution.Exec(this, ref instruction);
                if (resultExec < 0)
                {
                    runState.GlobalIndex = pc;
                    string detail = LastError;
                    string stack = string.Empty;
                    for (int n = 1; n <= runState.StackDepth; n++)
                        stack += $" [{n}:{stackPC[n]:X6}/{stackSR[n]:X6}]";
                    LastError = $"Xbox {Name} DSP execution failed: PC={pc:X6} opcode={p[pc]:X6}, extension={(instruction.Width == 2 ? p[pc + 1] : 0):X6}, error={resultExec}. {detail} SP={Reg[SP]:X6} SC={Reg[SC]:X6} LA={Reg[LA]:X6} LC={Reg[LC]:X6} SR={Reg[SR]:X6} Stack:{stack}";
                    runState.TotalCycles += (uint)ran;
                    runState.RetiredInstructions += (uint)ran;
                    return resultExec;
                }

                if (runState.RepeatRemaining != 0 && pc == runState.RepeatAddress)
                {
                    if (--runState.RepeatRemaining != 0)
                    {
                        Reg[LC] = runState.RepeatRemaining & 0xFFFFFF;
                        runState.GlobalIndex = pc;
                    }
                    else
                        Reg[LC] = runState.RepeatSavedLC;
                }
                else if ((Reg[SR] & 0x8000) != 0 && ((pc + (uint)instruction.Width - 1) & 0xFFFFFF) == Reg[LA])
                {
                    if ((Reg[SR] & 0x10000) != 0 || Reg[LC] != 1)
                    {
                        Reg[LC] = (Reg[LC] - 1) & 0xFFFFFF;
                        runState.GlobalIndex = stackPC[runState.StackDepth];
                    }
                    else if (EndLoop() < 0)
                    {
                        LastError = $"Xbox {Name} DSP hardware-loop stack underflow at {pc:X6}.";
                        runState.TotalCycles += (uint)ran;
                        runState.RetiredInstructions += (uint)ran;
                        return -2;
                    }
                }

                // Handler return values report success/failure, not scheduling cost.
                ran++;
            }

            runState.TotalCycles += (uint)ran;
            runState.RetiredInstructions += (uint)ran;
            return ran;
        }
    }
}
