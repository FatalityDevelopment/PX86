namespace PX86.NDSEmulator.Debugger
{
    // The backend is a placeholder. Version and host audio commands are handled
    // by its remote adapter; hardware commands must wait for the console core.
    // TODO: Link the implemented processor/TLB/renderer/input owners when available.
    // Define register/CPU selectors, loaded-game metadata and completion callbacks
    // before adding memory, execution control, save states or debugger services.
    public static class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = ARM9, 1 = ARM7 (reserved for the cores). Preserve the supplied addresses.
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        public static bool CpuStep(int cpuIndex)
        {
            // This backend has no executable CPU yet.
            return false;
        }

        public static void CpuStepOver(int cpuIndex)
        {
            // This backend has no executable CPU yet.
        }

        public static bool ReapplyBreakpoints()
        {
            // Keep the managed records across reset. CPU breakpoint setters are not implemented yet.
            lock (BreakPointLock)
            {
                foreach (var breakpoints in BreakPoints)
                {
                    if (breakpoints.Count != 0)
                        return false;
                }
            }
            return true;
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            // Management only; installing the CPU breakpoint remains unwired.
            lock (BreakPointLock)
                BreakPoints[cpuIndex][vAddr] = (bpType, bpFlags);

            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, uint vAddr)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
                return BreakPoints[cpuIndex].Remove(vAddr);
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
                BreakPoints[cpuIndex].Clear();

            return true;
        }

    }
}
