using PX86.PS1Emulator.Memory;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Debugger
{
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new()];

        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if (cpuIndex != 0 || backend == null || backend.DebuggerWindow.Paused != true || backend.running || CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;

            Processor cpu = backend.cpu;
            bool enabled = cpu.EnableBreakpoints;
            cpu.EnableBreakpoints = false;
            long cycles = cpu.RunX(1);
            cpu.EnableBreakpoints = enabled;
            if (cycles < 0)
                return false;
            if (backend.hw.SystemAdvance(cycles) < 0)
                return false;
            return backend.renderer.Advance(cycles) >= 0;
        }

        public static bool ReapplyBreakpoints()
        {
            Program? backend = Program.instance;
            if (backend == null || backend.cpu == null)
                return false;
            lock (BreakPointLock)
            {
                foreach (var point in BreakPoints[0])
                {
                    uint baseAddress = 0, offset = 0;
                    uint[] backing = null!;
                    if (backend.cpu.tlb.TranslateAddress(point.Key, ref baseAddress, ref offset, ref backing) < 0)
                        return false;
                    var cache = backing == RAM.MainRAM ? backend.cpu.CPU_RAM_Cache : backend.cpu.CPU_ROM0_Cache;
                    ref var entry = ref cache[offset >> 2];
                    entry.breakPointOpType = point.Value.Type;
                    entry.breakPointFlags = point.Value.Flags;
                    entry.breakPointResume = 0;
                }
                backend.cpu.EnableBreakpoints = BreakPoints[0].Count != 0;
            }
            return true;
        }

        public static int ResetSystem() => Program.instance?.Restart() ?? -2;

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpType, byte bpFlags)
        {
            Program? backend = Program.instance;
            if (cpuIndex != 0 || bpType != 1 || backend == null || backend.cpu == null || !backend.DebuggerWindow.Paused || backend.running)
                return false;
            uint baseAddress = 0, offset = 0;
            uint[] backing = null!;
            if (backend.cpu.tlb.TranslateAddress(vAddr, ref baseAddress, ref offset, ref backing) < 0)
                return false;
            lock (BreakPointLock)
            {
                BreakPoints[0][vAddr] = (bpType, bpFlags);
                return ReapplyBreakpoints();
            }
        }

        public static bool ClearBreakPoint(int cpuIndex, uint vAddr)
        {
            Program? backend = Program.instance;
            if (cpuIndex != 0 || backend == null || backend.cpu == null || !backend.DebuggerWindow.Paused || backend.running)
                return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[0].Remove(vAddr))
                    return false;
                uint baseAddress = 0, offset = 0;
                uint[] backing = null!;
                if (backend.cpu.tlb.TranslateAddress(vAddr, ref baseAddress, ref offset, ref backing) == 0)
                {
                    var cache = backing == RAM.MainRAM ? backend.cpu.CPU_RAM_Cache : backend.cpu.CPU_ROM0_Cache;
                    ref var entry = ref cache[offset >> 2];
                    entry.breakPointOpType = entry.breakPointFlags = entry.breakPointResume = 0;
                }
                return ReapplyBreakpoints();
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if (cpuIndex != 0 || Program.instance?.DebuggerWindow.Paused != true)
                return false;
            lock (BreakPointLock)
            {
                foreach (uint address in BreakPoints[0].Keys.ToArray())
                    if (!ClearBreakPoint(0, address))
                        return false;
            }
            return true;
        }
    }
}
