namespace PX86.N64Emulator
{
    // Execution traces. A traced CPU runs its interpreter (Program.ApplyExecutionModes), which
    // records each instruction, so compiled code never tests for a trace.
    public sealed unsafe partial class CPU
    {
        internal volatile bool Tracing;

        private bool InterruptDue => (CPr[Status] & 7) == 1 && (CPr[Status] & CPr[Cause] & 0xff00) != 0;

        // A debugger's step, recorded unless an interrupt or the fetch's own fault comes instead.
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
    }
}

namespace PX86.N64Emulator.Debugger
{
    public sealed unsafe partial class Grpc
    {
        public override bool SupportsTrace(int processor) => processor is 0 or 1;
        public override void TraceExecution(int processor, bool on)
        {
            if (processor == 0 && Debugger.cpu != null) Debugger.cpu.Tracing = on;
            else if (processor == 1 && Debugger.rsp != null) Debugger.rsp.Tracing = on;
            Program.instance?.ApplyExecutionModes();
        }
    }
}
