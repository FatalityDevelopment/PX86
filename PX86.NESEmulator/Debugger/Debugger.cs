namespace PX86.NESEmulator.Debugger
{
    // TODO: Link the existing CPU, bus, cartridge, renderer and input instances.
    // They are private to Program; do not create replacement devices or use
    // reflection to bypass that ownership from the PINE socket thread.
    // Memory peek/patch must account for banking, mapper state and I/O effects.
    // Pause/resume and file save/load queue through CrossThreadCMD; slot loads
    // use Program.PrepareState. Completion/status still needs an owner reply.
    // Register snapshots, stepping, breakpoints, frame advance and input
    // injection need owner access and execution-boundary synchronization.
    // Slot saves need the loaded-game path and the owner's slot path resolver.
    // Loaded title/ID/version and measured FPS need authoritative owner values.
    public static class Debugger
    {
        private static readonly object BreakPointLock = new();
        // CPU selectors: 0 = CPU. Preserve the supplied addresses.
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
