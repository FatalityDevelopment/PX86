namespace PX86.SNESEmulator.Debugger;

// The debugger's side of an interpreter's loop: a CPU enters it before every instruction while its
// BreakpointCount is not zero. An execution trace of the CPU, or any memory watch (which wants to
// know the instruction that made an access), holds one count of it, so a loop with neither runs
// exactly as it would without them.
// CPUs: 0 = S-CPU, 1 = SMP, 2 = GSU (whose accesses are watched as a device's).
internal static unsafe class Trace
{
    private const int Cpus = 3;
    private static readonly bool[] wanted = new bool[Cpus], tracing = new bool[Cpus], counted = new bool[Cpus];
    // The instruction each CPU is in, known while it is counted. An interrupt's own stack accesses
    // are the instruction's it came after.
    internal static readonly uint[] At = new uint[Cpus];

    // Any thread: the emulation thread applies it between two slices, a debugger step before it.
    internal static void Execution(int cpu, bool on)
    {
        Volatile.Write(ref wanted[cpu], on);
        Debugger.Pending = true;
    }

    internal static void Apply()
    {
        // The debugger's threads change the counts with their breakpoints.
        lock (Debugger.BreakPointLock)
            for (int cpu = 0; cpu < Cpus; cpu++)
            {
                tracing[cpu] = Volatile.Read(ref wanted[cpu]);
                bool count = tracing[cpu] || MemoryWatches.Active && cpu != 2;
                if (count == counted[cpu]) continue;
                switch (cpu)
                {
                    case 0 when Debugger.scpu is { } scpu: scpu.BreakpointCount += count ? 1 : -1; break;
                    case 1 when Debugger.smp is { } smp: smp.BreakpointCount += count ? 1 : -1; break;
                    case 2 when Debugger.gsu is { } gsu:
                        gsu.PipelineAddress = GSU.GSUProcessor.NotFollowed;
                        gsu.BreakpointCount += count ? 1 : -1;
                        break;
                    default: continue;
                }
                counted[cpu] = count;
            }
    }

    // What a CPU's BreakpointCount starts from at a reset, which empties its breakpoints.
    internal static int Held(int cpu) => counted[cpu] ? 1 : 0;

    // Before an instruction, on that side of the loop.
    internal static void Instruction(int cpu, uint pc)
    {
        At[cpu] = pc;
        if (tracing[cpu]) Program.instance?.Grpc.Executed(cpu, pc);
    }
}
