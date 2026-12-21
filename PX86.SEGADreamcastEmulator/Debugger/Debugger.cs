using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.Debugger
{
    // Debugger services for the remote interface: breakpoints, single step and reset.
    // CPU selectors: 0 = SH4, 1 = ARM7 (AICA sound CPU).
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex > 1 || backend == null || backend.DebuggerWindow.Paused != true || backend.Running ||
                CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            return cpuIndex == 0 ? backend.sh4.Exec1() == 0 : backend.arm7.Exec1() == 0;
        }

        private static bool SetBreakpoint(Program backend, int cpuIndex, uint vAddr, byte type, byte flags) =>
            cpuIndex == 0 ? backend.sh4.SetBreakpoint(vAddr, type, flags) : backend.arm7.SetBreakpoint(vAddr, type, flags);

        public static bool ReapplyBreakpoints()
        {
            Program? backend = Program.instance;
            if (backend == null || backend.sh4 == null || backend.arm7 == null)
                return false;
            bool all = true;
            lock (BreakPointLock)
                for (int cpu = 0; cpu < 2; cpu++)
                    foreach (var point in BreakPoints[cpu])
                        all &= SetBreakpoint(backend, cpu, point.Key, point.Value.Type, point.Value.Flags);
            return all;
        }

        public static int ResetSystem() => Program.instance?.Restart() ?? -2;

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpType, byte bpFlags)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex > 1 || bpType is 0 or > 4 || backend == null || backend.sh4 == null || !backend.DebuggerWindow.Paused || backend.Running)
                return false;
            lock (BreakPointLock)
            {
                if (!SetBreakpoint(backend, cpuIndex, vAddr, bpType, bpFlags))
                    return false;
                BreakPoints[cpuIndex][vAddr] = (bpType, bpFlags);
                return true;
            }
        }

        public static bool ClearBreakPoint(int cpuIndex, uint vAddr)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex > 1 || backend == null || backend.sh4 == null || !backend.DebuggerWindow.Paused || backend.Running)
                return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(vAddr))
                    return false;
                SetBreakpoint(backend, cpuIndex, vAddr, 0, 0);
                return true;
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex > 1 || Program.instance?.DebuggerWindow.Paused != true)
                return false;
            lock (BreakPointLock)
            {
                foreach (uint address in BreakPoints[cpuIndex].Keys.ToArray())
                    if (!ClearBreakPoint(cpuIndex, address))
                        return false;
            }
            return true;
        }
    }
}
