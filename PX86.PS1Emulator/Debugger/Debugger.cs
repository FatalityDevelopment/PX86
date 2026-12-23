using PX86.PS1Emulator.Memory;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Debugger
{
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // Keyed (ulong)space << 32 | address: space 0 = a CPU address, 2 = a main RAM offset,
        // 3 = a BIOS offset (Grpc.Spaces index + 1; no code runs from the others).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new()];

        // Sets (type 0 clears) one record in the breakpoint cache. False: no such memory.
        private static bool Install(Processor cpu, ulong key, byte bpType, byte bpFlags)
        {
            uint address = (uint)key;
            switch (key >> 32)
            {
                case 0: cpu.SetBreakpoint(address, bpType, bpFlags); return true;
                case 2 when address < RAM.SIZE_RAM: cpu.SetPhysicalBreakpoint(RAM.MainRAM, address, bpType, bpFlags); return true;
                case 3 when address < RAM.SIZE_ROM0: cpu.SetPhysicalBreakpoint(RAM.ROM0, address, bpType, bpFlags); return true;
                default: return false;
            }
        }

        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if (cpuIndex != 0 || backend == null || backend.DebuggerWindow.Paused != true || backend.running || CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;

            Processor cpu = backend.cpu;
            if (MemoryWatches.Stopped) return MemoryWatches.StepPastStop(cpu) >= 0;
            // A step runs a marked opcode instead of stopping on it.
            cpu.BreakpointResume = cpu.Breakpoints + cpu.runState->GlobalIndex;
            long cycles = cpu.RunX(1);
            cpu.BreakpointResume = null;
            if (cycles < 0)
                return false;
            if (backend.hw.SystemAdvance(cycles) < 0)
                return false;
            return backend.renderer.Advance(cycles) >= 0;
        }

        // A launch emptied the cache: every record goes back in.
        public static bool ReapplyBreakpoints()
        {
            lock (BreakPointLock)
            {
                Processor? cpu = Program.instance?.cpu;
                if (BreakPoints[0].Count != 0 && cpu == null)
                    return false;

                cpu?.ResetBreakpoints();
                foreach (var breakpoint in BreakPoints[0])
                    Install(cpu!, breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);
            }

            return true;
        }

        public static int ResetSystem() => Program.instance?.Restart() ?? -2;

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                Processor? cpu = Program.instance?.cpu;
                if (cpu == null)
                    return false;

                if (!Install(cpu, key, bpType, bpFlags))
                    return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
            }

            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, ulong key)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].ContainsKey(key))
                    return false;

                Processor? cpu = Program.instance?.cpu;
                if (cpu == null)
                    return false;

                Install(cpu, key, 0, 0);
                return BreakPoints[cpuIndex].Remove(key);
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (BreakPoints[cpuIndex].Count == 0)
                    return true;

                Processor? cpu = Program.instance?.cpu;
                if (cpu == null)
                    return false;

                foreach (ulong key in BreakPoints[cpuIndex].Keys)
                    Install(cpu, key, 0, 0);
                BreakPoints[cpuIndex].Clear();
            }

            return true;
        }
    }
}
