using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.Debugger
{
    // Debugger services for the remote interface: breakpoints, single step and reset.
    // CPU selectors: 0 = SH4, 1 = ARM7 (AICA sound CPU).
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // Keyed (ulong)space << 32 | address: space 0 = a CPU address; SH4: 2 = main RAM, 3 = BIOS,
        // 4 = flash, 5 = wave memory offsets; ARM7: 8 = a wave memory offset (Grpc.Spaces index + 1).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex > 1 || backend == null || backend.DebuggerWindow.Paused != true || backend.Running ||
                CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            if (cpuIndex == 0 && MemoryWatches.Stopped) return MemoryWatches.StepPastStop(backend.sh4) >= 0;
            return cpuIndex == 0 ? backend.sh4.Exec1() == 0 : backend.arm7.Exec1() == 0;
        }

        // Sets (type 0 clears) one record in a CPU's breakpoint cache. Emulation thread, or a
        // stopped machine. False: nothing executes there.
        private static bool Install(Program backend, int cpuIndex, ulong key, byte type, byte flags)
        {
            if (type == TraceRequest)
            {
                SelectTrace(backend);
                return true;
            }
            uint address = (uint)key;
            int space = (int)(key >> 32);
            if (cpuIndex == 1)
                return space is 0 or 8 && backend.arm7.SetBreakpoint(address, type, flags);
            return space switch
            {
                0 => backend.sh4.SetBreakpoint(address, type, flags),
                2 => backend.sh4.SetPhysicalBreakpoint(TLB.REGION_MAIN_RAM, (int)(address >> 1), type, flags),
                3 => backend.sh4.SetPhysicalBreakpoint(TLB.REGION_BIOS, (int)(address >> 1), type, flags),
                4 => backend.sh4.SetPhysicalBreakpoint(TLB.REGION_FLASH, (int)(address >> 1), type, flags),
                5 => backend.sh4.SetPhysicalBreakpoint(TLB.REGION_AICA_RAM, (int)(address >> 1), type, flags),
                _ => false
            };
        }

        // Changes made while the machine runs: the emulation thread applies them between slices
        // (the recompilers' caches are its own).
        private static readonly System.Collections.Concurrent.ConcurrentQueue<(int Cpu, ulong Key, byte Type, byte Flags)> requests = new();
        internal static bool RequestsPending => !requests.IsEmpty;

        internal static void ApplyBreakpointRequests()
        {
            Program? backend = Program.instance;
            while (requests.TryDequeue(out var request))
                if (backend?.sh4 != null && backend.arm7 != null)
                    Install(backend, request.Cpu, request.Key, request.Type, request.Flags);
        }

        // Where the change goes: straight in while stopped, else through the queue.
        private static bool Apply(Program backend, int cpuIndex, ulong key, byte type, byte flags)
        {
            if (backend.Running && !backend.DebuggerWindow.Paused)
            {
                requests.Enqueue((cpuIndex, key, type, flags));
                return true;
            }
            // Changes the last run stopped before applying come first.
            ApplyBreakpointRequests();
            return Install(backend, cpuIndex, key, type, flags);
        }

        public static bool ReapplyBreakpoints()
        {
            Program? backend = Program.instance;
            if (backend == null || backend.sh4 == null || backend.arm7 == null)
                return false;
            bool all = true;
            SelectTrace(backend);
            lock (BreakPointLock)
                for (int cpu = 0; cpu < 2; cpu++)
                    foreach (var point in BreakPoints[cpu])
                        all &= Install(backend, cpu, point.Key, point.Value.Type, point.Value.Flags);
            return all;
        }

        //---------------------------------------------------------------- Execution traces
        // Not a breakpoint type: the request to follow `traced`.
        private const byte TraceRequest = 0xFF;
        private static readonly bool[] traced = new bool[2];

        internal static void TraceExecution(int cpuIndex, bool on)
        {
            Volatile.Write(ref traced[cpuIndex], on);
            Program? backend = Program.instance;
            if (backend?.sh4 != null && backend.arm7 != null) Apply(backend, cpuIndex, 0, TraceRequest, 0);
        }

        // Tracing is a count in the CPU's BreakpointCount, so an interpreter meets it only where it
        // looks for breakpoints; compiled code has no such place and is left out meanwhile.
        private static void SelectTrace(Program backend)
        {
            bool sh4 = Volatile.Read(ref traced[0]), arm7 = Volatile.Read(ref traced[1]);
            if (backend.sh4.Traced != sh4)
            {
                backend.sh4.Traced = sh4;
                backend.sh4.TraceStop = 1;
                backend.sh4.BreakpointCount += sh4 ? 1 : -1;
            }
            if (backend.arm7.Traced != arm7)
            {
                backend.arm7.Traced = arm7;
                backend.arm7.BreakpointCount += arm7 ? 1 : -1;
            }
            backend.SelectExecution();
        }

        public static int ResetSystem() => Program.instance?.Restart() ?? -2;

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex > 1 || bpType is 0 or > 4 || backend == null || backend.sh4 == null || backend.arm7 == null)
                return false;
            lock (BreakPointLock)
            {
                if (!Apply(backend, cpuIndex, key, bpType, bpFlags))
                    return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
                return true;
            }
        }

        public static bool ClearBreakPoint(int cpuIndex, ulong key)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex > 1 || backend == null || backend.sh4 == null || backend.arm7 == null)
                return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(key))
                    return false;
                Apply(backend, cpuIndex, key, 0, 0);
                return true;
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex > 1)
                return false;
            lock (BreakPointLock)
            {
                foreach (ulong key in BreakPoints[cpuIndex].Keys.ToArray())
                    if (!ClearBreakPoint(cpuIndex, key))
                        return false;
            }
            return true;
        }
    }
}
