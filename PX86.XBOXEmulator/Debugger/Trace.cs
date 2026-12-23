using PX86.XBOXEmulator.CPU;

// Execution traces (GrpcAdapter.TraceExecution): what each processor does while one is on.
namespace PX86.XBOXEmulator.CPU
{
    // The IA-32 CPU has no interpreter. Starting a trace empties the JIT cache, so every arrival at
    // an instruction misses to Recompile, which then runs that instruction alone as a breakpoint
    // does: its single-step tail, kept in the small recycled recovery region. Nothing is published
    // while tracing, so nothing links around it, and when the trace ends the next arrivals compile
    // again. Compiled code is the same with and without this.
    public sealed unsafe partial class CPU
    {
        internal bool Tracing { get; private set; }
        private volatile bool traceWanted;
        // The last instruction traced (PC | 1 << 32) and the count of retired ones when it was: a page
        // miss, a watch or a device brings the same instruction back before it has run.
        private ulong tracedPC, tracedAt;

        public void TraceExecution(bool on) => traceWanted = on;

        // Emulation thread, between slices. A device read whose instruction resumes inside compiled
        // code finishes first.
        private void ApplyTrace()
        {
            if (runState->BusPending != 0) return;
            Tracing = traceWanted;
            tracedPC = 0;
            if (Tracing) JITx86_x86ia32.Invalidate();
        }

        internal void TraceInstruction(uint pc)
        {
            ulong key = pc | 1UL << 32;
            // The elements of a REP string instruction retire one by one: it is one instruction.
            if (key == tracedPC && (runState->RetiredInstructions == tracedAt || RepeatedString(pc)))
            {
                tracedAt = runState->RetiredInstructions;
                return;
            }
            tracedPC = key;
            tracedAt = runState->RetiredInstructions;
            GameConsole.ActiveConsole?.Grpc?.Executed(0, pc);
        }

        private bool RepeatedString(uint pc)
        {
            bool repeat = false;
            for (uint i = 0; i < 14 && memory.ReadDebug(unchecked(pc + i), out byte code) >= 0; i++)
                switch (code)
                {
                    case 0xF2: case 0xF3: repeat = true; continue;
                    case 0x26: case 0x2E: case 0x36: case 0x3E: case 0x64: case 0x65: case 0x66: case 0x67: case 0xF0: continue;
                    default: return repeat && (code is >= 0x6C and <= 0x6F || code is >= 0xA4 and <= 0xA7 || code is >= 0xAA and <= 0xAF);
                }
            return false;
        }
    }
}

namespace PX86.XBOXEmulator.DSP
{
    // A DSP runs its interpreter while traced. The count of breakpoints is biased meanwhile, which
    // sends the loop into the cold side of its one test.
    public sealed unsafe partial class DSP
    {
        private const int TraceBias = 1 << 20;
        internal bool Tracing { get; private set; }
        private volatile bool traceWanted;
        internal bool Interpreting => !NativeMode || Tracing;

        public void TraceExecution(bool on) => traceWanted = on;

        private void ApplyTrace()
        {
            Tracing = traceWanted;
            BreakpointCount += Tracing ? TraceBias : -TraceBias;
        }
    }
}
