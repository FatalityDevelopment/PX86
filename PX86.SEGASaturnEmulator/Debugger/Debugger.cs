using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.Debugger
{
    // Breakpoint records and stepping. CPU selectors: 0 = master SH-2, 1 = slave SH-2, 2 = sound
    // 68000. Keyed (ulong)space << 32 | address: space 0 = a CPU address; 2 = a BIOS, 3 = a low
    // work RAM, 4 = a high work RAM, 5 = a sound RAM offset (Grpc.Spaces index + 1). The
    // interpreters read the caches between instructions: a record goes in at once.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new(), new()];

        // One instruction, outside the scheduler: a marked one runs instead of stopping on it.
        // Its clocks count toward the slice the CPU stopped in, so resuming stays in step.
        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if (backend == null || !backend.paused || backend.running || backend.sh2Master == null || CrossThreadCMD.UI_MSG_READY ||
                CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            // A CPU the SMPC holds off runs nothing.
            if (cpuIndex == 1 && !backend.hw.smpc.SlaveEnabled || cpuIndex == 2 && !backend.hw.smpc.SoundEnabled) return false;
            long ran;
            MemoryWatches.BeginStep();
            if (cpuIndex is 0 or 1)
            {
                SH2.SH2 cpu = cpuIndex == 0 ? backend.sh2Master : backend.sh2Slave;
                // An instruction a memory watch stopped before runs past it.
                if (MemoryWatches.StoppedOn(cpuIndex)) ran = MemoryWatches.StepPastStop(cpu, cpuIndex);
                else
                {
                    cpu.BreakpointResume = cpu.BreakpointAt(cpu.Position);
                    // First the clocks the last branch still refills the pipeline for.
                    var retired = cpu.runState->Count;
                    long clocks = 0;
                    do { ran = cpu.RunX(1); clocks += ran; } while (ran > 0 && cpu.runState->Count == retired);
                    if (ran > 0) ran = clocks;
                    cpu.BreakpointResume = null;
                    // Stopped before a watched access: the stop is the step's result.
                    if (ran == SH2.SH2.BreakPointOperation && MemoryWatches.StoppedOn(cpuIndex)) ran = 0;
                }
                if (ran > 0 && backend.busPhase == cpuIndex + 1) backend.busRan += ran;
            }
            else if (cpuIndex == 2)
            {
                M68000.M68000 cpu = backend.m68000;
                cpu.BreakpointResume = cpu.BreakpointAt(cpu.Position);
                // First the clocks the last instruction still holds the bus for.
                var retired = cpu.runState->Count;
                long clocks = 0;
                do { ran = cpu.RunX(1); clocks += ran; } while (ran > 0 && cpu.runState->Count == retired && !cpu.Stopped);
                if (ran > 0) ran = clocks;
                cpu.BreakpointResume = null;
                if (ran > 0 && backend.hw.soundResumeStep != 0)
                    backend.hw.soundResumeRun = Math.Max(0, backend.hw.soundResumeRun - ran);
            }
            else return false;
            MemoryWatches.EndStep();
            return ran >= 0;
        }

        //---------------------------------------------------------------- Execution traces
        private static readonly bool[] traced = new bool[3];

        internal static void TraceExecution(int cpuIndex, bool on)
        {
            Volatile.Write(ref traced[cpuIndex], on);
            Program? backend = Program.instance;
            if (backend == null || !Live(backend)) return;
            // While running, the start of the next slice takes it.
            if (backend.paused && !backend.running) SelectTrace(backend);
            MemoryWatches.Pending = true;
        }

        // Tracing is a count in the CPU's BreakpointCount: an interpreter meets it only where it
        // looks for breakpoints.
        internal static void SelectTrace(Program backend)
        {
            foreach (SH2.SH2 cpu in (ReadOnlySpan<SH2.SH2>)[backend.sh2Master, backend.sh2Slave])
            {
                bool on = Volatile.Read(ref traced[cpu == backend.sh2Master ? 0 : 1]);
                if (cpu.Traced == on) continue;
                cpu.Traced = on;
                cpu.TraceStop = 1;
                cpu.BreakpointCount += on ? 1 : -1;
            }
            bool sound = Volatile.Read(ref traced[2]);
            if (backend.m68000.Traced == sound) return;
            backend.m68000.Traced = sound;
            backend.m68000.BreakpointCount += sound ? 1 : -1;
        }

        // The launch emptied the breakpoint caches: nothing is counted until the records, the
        // watches and the traces go in again.
        internal static void CachesCleared(Program backend)
        {
            backend.sh2Master.BreakpointCount = backend.sh2Slave.BreakpointCount = backend.m68000.BreakpointCount = 0;
            backend.sh2Master.Traced = backend.sh2Slave.Traced = backend.m68000.Traced = false;
            backend.m68000.BreakpointResume = null;
            MemoryWatches.Counted = false;
        }

        // A session owns the caches (Unified Memory holds them only while it runs or is paused).
        private static bool Live(Program backend) => backend.sh2Master != null && (backend.running || backend.paused);

        private static int SH2Index(int space, uint offset) => space switch
        {
            2 => offset < RAM.SIZE_BIOS ? MemoryLayout.BREAKPOINT_BIOS + (int)(offset >> 1) : -1,
            3 => offset < RAM.SIZE_LOW_RAM ? MemoryLayout.BREAKPOINT_LOW_RAM + (int)(offset >> 1) : -1,
            4 => offset < RAM.SIZE_HIGH_RAM ? MemoryLayout.BREAKPOINT_HIGH_RAM + (int)(offset >> 1) : -1,
            5 => offset < RAM.SIZE_SCSP_RAM ? MemoryLayout.BREAKPOINT_SCSP_RAM + (int)(offset >> 1) : -1,
            _ => -1
        };

        private static bool Install(Program backend, int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            uint address = (uint)key;
            int space = (int)(key >> 32);
            if (cpuIndex is 0 or 1)
            {
                SH2.SH2 cpu = cpuIndex == 0 ? backend.sh2Master : backend.sh2Slave;
                if (space == 0) return cpu.SetBreakpoint(address, bpType, bpFlags);
                int index = SH2Index(space, address);
                return index >= 0 && cpu.SetPhysicalBreakpoint(index, bpType, bpFlags);
            }
            if (cpuIndex == 2)
                return space switch
                {
                    0 => backend.m68000.SetBreakpoint(address, bpType, bpFlags),
                    5 => address < RAM.SIZE_SCSP_RAM && backend.m68000.SetPhysicalBreakpoint((int)(address >> 1), bpType, bpFlags),
                    _ => false
                };
            return false;
        }

        // A launch or load emptied the caches: every record goes back in.
        public static bool ReapplyBreakpoints()
        {
            Program? backend = Program.instance;
            if (backend == null || backend.sh2Master == null) return false;
            lock (BreakPointLock)
            {
                bool all = true;
                for (int cpu = 0; cpu < BreakPoints.Length; cpu++)
                    foreach (var breakpoint in BreakPoints[cpu])
                        all &= Install(backend, cpu, breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);
                return all;
            }
        }

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null) return false;
            lock (BreakPointLock)
            {
                // Before a launch there is no cache yet: the record waits for ReapplyBreakpoints.
                if (Live(backend) && !Install(backend, cpuIndex, key, bpType, bpFlags)) return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
            }
            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, ulong key)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null) return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(key)) return false;
                if (Live(backend)) Install(backend, cpuIndex, key, 0, 0);
            }
            return true;
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null) return false;
            lock (BreakPointLock)
            {
                if (Live(backend))
                    foreach (ulong key in BreakPoints[cpuIndex].Keys)
                        Install(backend, cpuIndex, key, 0, 0);
                BreakPoints[cpuIndex].Clear();
            }
            return true;
        }
    }
}
