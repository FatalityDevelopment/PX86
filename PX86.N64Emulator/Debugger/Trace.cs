using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    // Execution traces. The console calls a CPU through RunX86Chain, the recompiler's dispatcher;
    // while a CPU is traced that pointer names its interpreter instead, so compiled code never
    // tests for a trace. Both keep the same state and meet the same contract (clocks run, or a
    // stop), so either can take over from the other at any call.
    public sealed unsafe partial class CPU
    {
        internal volatile bool Tracing;

        // From any thread: the next slice runs so.
        internal void Trace(bool on)
        {
            Tracing = on;
            RunX86Chain = on ? &RunTraced : (delegate* unmanaged<long, long>)JITx86_VR4300._vrChainCode;
        }

        [UnmanagedCallersOnly]
        private static long RunTraced(long cycles)
        {
            CPU cpu = JITx86_VR4300._cpu;
            RuntimeState* state = cpu.runState;
            for (long ran = 0; ran < cycles; ran++)
            {
                // An interrupt comes before the word's breakpoint, as in the dispatcher.
                if (cpu.BreakpointCount != 0 && !cpu.InterruptDue &&
                    cpu.BreakpointIndex(state->GlobalIndex << 2) is var marked and >= 0 && cpu.Breakpoints[marked].OpType != 0)
                {
                    int handled = cpu.HandleBreakpoint(cpu.Breakpoints + marked);
                    if (handled < 0)
                    {
                        if (handled != BreakPointOperation)
                            cpu.LastError = $"VR4300 breakpoint operation {cpu.Breakpoints[marked].OpType} is unknown.";
                        return handled;
                    }
                }
                // What the bus brings the RCP up to on a hardware access.
                state->SliceTicks = (ulong)ran;
                // Only a debugger's step spends the breakpoint the CPU stopped at.
                BreakpointEntry* resume = cpu.BreakpointResume;
                int result = cpu.TraceStep();
                cpu.BreakpointResume = resume;
                if (result != 0) return result;
            }
            return cycles;
        }

        private bool InterruptDue => (CPr[Status] & 7) == 1 && (CPr[Status] & CPr[Cause] & 0xff00) != 0;

        // One instruction, recorded unless an interrupt or the fetch's own fault comes instead.
        internal int TraceStep()
        {
            ulong address = runState->GlobalIndex << 2;
            if (!InterruptDue && tlb.Peek(address, out _)) Program.instance!.Grpc.Executed(0, address);
            return Exec1();
        }
    }

    public sealed unsafe partial class RSP
    {
        // Execute records each instruction while set.
        internal volatile bool Tracing;

        internal void Trace(bool on)
        {
            // The interpreter's alone, for its pairing; a taken branch's slot is known by itself.
            if (on && !Tracing) singleIssue = false;
            Tracing = on;
            RunX86Chain = on ? &RunTraced : (delegate* unmanaged<long, long>)JITx86_RSP._rspChainCode;
        }

        [UnmanagedCallersOnly]
        private static long RunTraced(long cycles) => JITx86_VR4300._cpu.bus.sp.Processor.RunX((int)cycles);
    }
}

namespace PX86.N64Emulator.Debugger
{
    public sealed unsafe partial class Grpc
    {
        public override bool SupportsTrace(int processor) => processor is 0 or 1;
        public override void TraceExecution(int processor, bool on)
        {
            if (processor == 0) Debugger.cpu?.Trace(on);
            else if (processor == 1) Debugger.rsp?.Trace(on);
        }
    }
}
