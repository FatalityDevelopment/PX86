using PX86.NDSEmulator.Memory;
using ARM9Processor = PX86.NDSEmulator.ARM9.ARM9;
using ARM7Processor = PX86.NDSEmulator.ARM7.ARM7;

namespace PX86.NDSEmulator.Debugger
{
    // Breakpoint records and stepping. CPU selectors: 0 = ARM9, 1 = ARM7. Keyed (ulong)space << 32
    // | address: space 0 = a CPU address; ARM9: 2 = main RAM, 3 = shared WRAM, 4 = ITCM, 5 = its
    // BIOS offsets; ARM7: 6 = main RAM, 7 = shared WRAM, 8 = ARM7 WRAM, 9 = its BIOS offsets
    // (Grpc.Spaces index + 1). The interpreters read the caches between instructions: a record
    // goes in at once, as the PS2 debugger's do.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        // One instruction: a marked one runs instead of stopping on it.
        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if (backend == null || !backend.paused || backend.running || backend.arm9 == null || CrossThreadCMD.UI_MSG_READY ||
                CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            // The instruction a memory watch stopped runs once past its watches.
            if (cpuIndex == MemoryWatches.StoppedCpu) return MemoryWatches.StepPastStop(backend) >= 0;
            if (cpuIndex == 0)
            {
                ARM9Processor cpu = backend.arm9;
                cpu.BreakpointResume = cpu.BreakpointAt(cpu.Position);
                long ran = cpu.RunX(1);
                cpu.BreakpointResume = null;
                return ran >= 0 || MemoryWatches.StoppedCpu == 0;
            }
            if (cpuIndex == 1)
            {
                ARM7Processor cpu = backend.arm7;
                cpu.BreakpointResume = cpu.BreakpointAt(cpu.Position);
                long ran = cpu.RunX(1);
                cpu.BreakpointResume = null;
                return ran >= 0 || MemoryWatches.StoppedCpu == 1;
            }
            return false;
        }

        // Sets (type 0 clears) one record in a CPU's breakpoint cache. False: nothing executes there.
        private static bool Install(Program backend, int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            uint address = (uint)key;
            int space = (int)(key >> 32);
            if (cpuIndex == 0 && backend.arm9 != null)
                return space switch
                {
                    0 => backend.arm9.SetBreakpoint(address, bpType, bpFlags),
                    2 => backend.arm9.SetPhysicalBreakpoint(0, (int)(address >> 1), bpType, bpFlags),
                    3 => backend.arm9.SetPhysicalBreakpoint(1, (int)(address >> 1), bpType, bpFlags),
                    4 => backend.arm9.SetPhysicalBreakpoint(7, (int)(address >> 1), bpType, bpFlags),
                    5 => backend.arm9.SetPhysicalBreakpoint(3, (int)(address >> 1), bpType, bpFlags),
                    _ => false
                };
            if (cpuIndex == 1 && backend.arm7 != null)
                return space switch
                {
                    0 => backend.arm7.SetBreakpoint(address, bpType, bpFlags),
                    6 => backend.arm7.SetPhysicalBreakpoint(0, (int)(address >> 1), bpType, bpFlags),
                    7 => backend.arm7.SetPhysicalBreakpoint(1, (int)(address >> 1), bpType, bpFlags),
                    8 => backend.arm7.SetPhysicalBreakpoint(2, (int)(address >> 1), bpType, bpFlags),
                    9 => backend.arm7.SetPhysicalBreakpoint(4, (int)(address >> 1), bpType, bpFlags),
                    // The whole of VRAM, of which the ARM7 executes banks C and D.
                    12 => backend.arm7.SetPhysicalBreakpoint(Memory.TLB.VRAM, ((int)address - Memory.RAM.ARM7_VRAM_OFFSET) >> 1, bpType, bpFlags),
                    _ => false
                };
            return false;
        }

        // A launch emptied the caches: every record goes back in.
        public static bool ReapplyBreakpoints()
        {
            Program? backend = Program.instance;
            if (backend == null) return false;
            lock (BreakPointLock)
            {
                bool all = true;
                for (int cpu = 0; cpu < BreakPoints.Length; cpu++)
                    foreach (var breakpoint in BreakPoints[cpu])
                        all &= Install(backend, cpu, breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);
                return all;
            }
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null)
                return false;
            lock (BreakPointLock)
            {
                // Before a launch there is no cache yet: the record waits for ReapplyBreakpoints.
                if (backend.arm9 != null && !Install(backend, cpuIndex, key, bpType, bpFlags))
                    return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
            }
            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, ulong key)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null)
                return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(key))
                    return false;
                Install(backend, cpuIndex, key, 0, 0);
            }
            return true;
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null)
                return false;
            lock (BreakPointLock)
            {
                foreach (ulong key in BreakPoints[cpuIndex].Keys)
                    Install(backend, cpuIndex, key, 0, 0);
                BreakPoints[cpuIndex].Clear();
            }
            return true;
        }
    }
}
