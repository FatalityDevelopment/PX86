using PX86.GCEmulator.Memory;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Debugger
{
    // Breakpoint records and stepping. CPU selectors: 0 = Gekko, 1 = DSP. Keyed (ulong)space << 32
    // | address: space 0 = a CPU address (Gekko: effective, translated when set; DSP: a word
    // address); 2 = a main RAM, 3 = an IPL, 4 = a locked-cache, 5 = a DSP IRAM, 6 = a DSP IROM
    // byte offset (Grpc.Spaces index + 1). The CPUs apply them on the emulation thread, which
    // owns the recompilers.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        // One instruction in the interpreter: a marked one runs instead of stopping on it.
        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if (cpuIndex == 1 && backend != null && backend.paused && !backend.running && backend.dsp != null &&
                !CrossThreadCMD.UI_MSG_READY && CrossThreadCMD.GameCMD == (int)CrossThreadCMD.CMD.None)
            {
                // The DSP's cycles count toward the slice it stopped in, so resuming stays in step.
                DSP.DSP dsp = backend.dsp;
                if (dsp.BreakpointRequestsPending) dsp.ApplyBreakpointRequests();
                dsp.BreakpointResume = dsp.BreakpointAt(dsp.PC);
                ulong start = dsp.runState->Cycles;
                long stepped = dsp.RunX(1);
                dsp.BreakpointResume = null;
                if (backend.dspResumeBudget > 0)
                    backend.dspResumeBudget = Math.Max(0, backend.dspResumeBudget - (long)(dsp.runState->Cycles - start));
                return stepped >= 0;
            }
            if (cpuIndex != 0 || backend == null || !backend.paused || backend.running || backend.gekko == null ||
                CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            Processor cpu = backend.gekko;
            if (cpu.BreakpointRequestsPending) cpu.ApplyBreakpointRequests();
            // An instruction a memory watch stopped steps past its watches.
            if (MemoryWatches.Stopped) return MemoryWatches.StepPastStop(cpu) >= 0;
            int index = cpu.BreakpointIndex(cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2));
            cpu.BreakpointResume = index >= 0 ? cpu.Breakpoints + index : null;
            cpu.runState->MappingValid = false;
            long ran = cpu.RunX(1);
            cpu.BreakpointResume = null;
            return ran >= 0;
        }

        private static bool Install(DSP.DSP? dsp, ulong key, byte bpType, byte bpFlags)
        {
            if (dsp == null) return false;
            uint address = (uint)key;
            return (key >> 32) switch
            {
                0 => dsp.SetBreakpoint(address, bpType, bpFlags),
                5 => address < RAM.SIZE_DSP_IRAM && dsp.SetPhysicalBreakpoint((int)(address >> 1), bpType, bpFlags),
                6 => address < RAM.SIZE_DSP_IROM && dsp.SetPhysicalBreakpoint(4096 + (int)(address >> 1), bpType, bpFlags),
                _ => false
            };
        }

        private static bool Install(Processor? cpu, ulong key, byte bpType, byte bpFlags)
        {
            if (cpu == null) return false;
            uint address = (uint)key;
            return (key >> 32) switch
            {
                0 => cpu.SetBreakpoint(address, bpType, bpFlags),
                2 => address < RAM.SIZE_MAIN_RAM && cpu.SetPhysicalBreakpoint((int)(address >> 2), bpType, bpFlags),
                3 => address < RAM.SIZE_IPL && cpu.SetPhysicalBreakpoint((int)((RAM.SIZE_MAIN_RAM + address) >> 2), bpType, bpFlags),
                4 => address < RAM.SIZE_LOCKED_CACHE && cpu.SetPhysicalBreakpoint((int)((RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL + address) >> 2), bpType, bpFlags),
                _ => false
            };
        }

        // A launch emptied the cache: every record goes back in.
        public static bool ReapplyBreakpoints()
        {
            lock (BreakPointLock)
            {
                bool all = true;
                for (int cpu = 0; cpu < BreakPoints.Length; cpu++)
                    foreach (var breakpoint in BreakPoints[cpu])
                        all &= cpu == 0 ? Install(Program.instance?.gekko, breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags)
                            : Install(Program.instance?.dsp, breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);
                return all;
            }
        }

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length) return false;
            lock (BreakPointLock)
            {
                bool installed = cpuIndex == 0 ? Install(Program.instance?.gekko, key, bpType, bpFlags) : Install(Program.instance?.dsp, key, bpType, bpFlags);
                if (!installed) return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
            }
            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, ulong key)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length) return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(key)) return false;
                if (cpuIndex == 0) Install(Program.instance?.gekko, key, 0, 0);
                else Install(Program.instance?.dsp, key, 0, 0);
            }
            return true;
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length) return false;
            lock (BreakPointLock)
            {
                foreach (ulong key in BreakPoints[cpuIndex].Keys)
                    if (cpuIndex == 0) Install(Program.instance?.gekko, key, 0, 0);
                    else Install(Program.instance?.dsp, key, 0, 0);
                BreakPoints[cpuIndex].Clear();
            }
            return true;
        }
    }
}
