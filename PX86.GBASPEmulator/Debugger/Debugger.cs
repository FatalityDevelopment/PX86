namespace PX86.GBASPEmulator.Debugger
{
    // The backend is a placeholder. Version and host audio commands are handled
    // by its IPINE adapter; hardware commands must wait for the console core.
    // TODO: Link the implemented CPU/bus/renderer/input owners when available.
    // Define register/CPU selectors, loaded-game metadata and completion callbacks
    // before adding memory, execution control, save states or debugger services.
    public static class Debugger
    {
        private static readonly object BreakPointLock = new();
        // CPU selectors: 0 = ARM7TDMI (reserved for the core). Preserve the supplied addresses.
        private static readonly Dictionary<uint, byte>[] BreakPoints = [new()];

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            // Management only; installing the CPU breakpoint remains unwired.
            lock (BreakPointLock)
                BreakPoints[cpuIndex][vAddr] = bpFlags;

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
