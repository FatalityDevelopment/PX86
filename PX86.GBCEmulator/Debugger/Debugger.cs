namespace PX86.GBCEmulator.Debugger
{
    // CPU stepping uses the initialized CPU while Program is paused.
    // Breakpoint records are retained until this CPU has a breakpoint installer.
    // Memory peek/patch still needs bank-aware, side-effect-free access.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = CPU. Preserve the supplied addresses.
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new()];

        internal static CPU.CPU? cpu;

        public static bool CpuStep(int cpuIndex)
        {
            return cpuIndex == 0 && cpu != null && cpu.runState != null && cpu.Exec1() == 0;
        }

        // Match PS2: skip the current instruction without executing it.
        public static void CpuStepOver(int cpuIndex)
        {
            if (cpuIndex != 0 || cpu == null || cpu.runState == null)
                return;

            ushort address = cpu.runState->Address;
            if (address >= 0xff00 && address < 0xff80)
                return;
            byte opcode = cpu.bus.Read(address);
            ushort extensionAddress = (ushort)(address + (cpu.HaltBug ? 0 : 1));
            if (opcode == 0xcb && extensionAddress >= 0xff00 && extensionAddress < 0xff80)
                return;
            byte extension = opcode == 0xcb ? cpu.bus.Read(extensionAddress) : (byte)0;
            if (SM83.Fetch(opcode, extension, out SM83.DecodeEntry layout) < 0)
                return;

            cpu.runState->Address += (ushort)(layout.Width - (cpu.HaltBug ? 1 : 0));
            cpu.runState->GlobalIndex = cpu.runState->Address;
            cpu.HaltBug = false;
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
