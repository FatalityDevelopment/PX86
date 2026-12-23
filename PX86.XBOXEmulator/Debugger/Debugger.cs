namespace PX86.XBOXEmulator.Debugger
{
    // The debugger's breakpoint records. CPU selectors: 0 = IA-32, 1 = GP DSP, 2 = EP DSP. Keyed
    // (ulong)space << 32 | address: space 0 = a CPU address (IA-32: linear, translated through
    // the guest page tables when applied; a DSP: its P word x 4, the debugger's byte address);
    // 3 = a main RAM, 4 = a flash, 5 = a GP P, 6 = an EP P-memory byte offset (Grpc.Spaces index
    // + 1). The processors apply them on the emulation thread and keep them across launches.
    public static class Debugger
    {
        internal static readonly object BreakPointLock = new();
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new(), new()];

        // One IA-32 instruction while paused.
        public static bool CpuStep(Program backend, int cpuIndex)
        {
            if (cpuIndex != 0 || !backend.initialized || !backend.paused || backend.running ||
                CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            return (MemoryWatches.Stopped ? MemoryWatches.StepPastStop(backend.cpu, backend.hw)
                : backend.cpu.StepInstruction(backend.hw)) >= 0;
        }

        // One DSP instruction while paused, in the interpreter; its clocks count toward the slice
        // it stopped in, so resuming stays in step.
        public static unsafe bool DspStep(Program backend, int cpuIndex)
        {
            if (cpuIndex is not (1 or 2) || !backend.initialized || !backend.paused || backend.running ||
                CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            DSP.DSP dsp = cpuIndex == 1 ? backend.hw.apu.gp : backend.hw.apu.ep;
            if (dsp.BreakpointRequestsPending) dsp.ApplyBreakpointRequests();
            dsp.BreakpointResume = dsp.BreakpointAt(dsp.GlobalIndex);
            ulong start = dsp.runState.TotalCycles;
            int ran = dsp.RunX(1);
            dsp.BreakpointResume = null;
            if (backend.dspResumeStage == cpuIndex)
                backend.dspResumeBudget = Math.Max(0, backend.dspResumeBudget - (int)(dsp.runState.TotalCycles - start));
            return ran >= 0;
        }

        private static bool Install(Program backend, int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            if (!backend.initialized) return false;
            uint address = (uint)key;
            int space = (int)(key >> 32);
            if (cpuIndex is 1 or 2)
            {
                DSP.DSP dsp = cpuIndex == 1 ? backend.hw.apu.gp : backend.hw.apu.ep;
                return (space == 0 || space == cpuIndex + 4) && (address & 3) == 0 && dsp.SetBreakpoint(address >> 2, bpType, bpFlags);
            }
            CPU.CPU cpu = backend.cpu;
            switch (space)
            {
                case 0: cpu.SetBreakpoint(address, bpType, bpFlags); return true;
                case 3 when address < Memory.RAM.SIZE_RAM: cpu.SetPhysicalBreakpoint(address, bpType, bpFlags); return true;
                case 4 when address < Memory.RAM.FLASH_SIZE: cpu.SetPhysicalBreakpoint(Memory.RAM.FLASH_BASE + address, bpType, bpFlags); return true;
                default: return false;
            }
        }

        // A launch emptied the DSP caches with the rest of Unified Memory: their records go back
        // in (the CPU keeps its own list).
        public static void ReapplyDSPBreakpoints(DSP.DSP gp, DSP.DSP ep)
        {
            gp.ResetBreakpoints();
            ep.ResetBreakpoints();
            lock (BreakPointLock)
                for (int cpu = 1; cpu <= 2; cpu++)
                    foreach (var breakpoint in BreakPoints[cpu])
                        (cpu == 1 ? gp : ep).SetBreakpoint((uint)breakpoint.Key >> 2, breakpoint.Value.Type, breakpoint.Value.Flags);
        }

        public static bool SetBreakPoint(Program backend, int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length) return false;
            lock (BreakPointLock)
            {
                if (!Install(backend, cpuIndex, key, bpType, bpFlags)) return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
            }
            return true;
        }

        public static bool ClearBreakPoint(Program backend, int cpuIndex, ulong key)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length) return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(key)) return false;
                Install(backend, cpuIndex, key, 0, 0);
            }
            return true;
        }

        public static bool ClearAllBreakPoints(Program backend, int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length) return false;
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
