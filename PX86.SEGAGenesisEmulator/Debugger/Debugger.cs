using PX86.SEGAGenesisEmulator.Memory;
using M68000Processor = PX86.SEGAGenesisEmulator.M68000.M68000;
using Z80Processor = PX86.SEGAGenesisEmulator.Z80.Z80;

namespace PX86.SEGAGenesisEmulator.Debugger
{
    // Breakpoint records and stepping. CPU selectors: 0 = 68000, 1 = Z80. Keyed (ulong)space << 32
    // | address: space 0 = a CPU address; 2 = a cartridge ROM, 3 = a main RAM (68000), 4 = a Z80
    // RAM offset (Grpc.Spaces index + 1). Both interpreters read the caches between
    // instructions: a record goes in at once.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        // One instruction: a marked one runs instead of stopping on it.
        public static bool CpuStep(int cpuIndex)
        {
            Program? backend = Program.instance;
            if (backend == null || !backend.paused || backend.running || backend.m68000 == null || CrossThreadCMD.UI_MSG_READY ||
                CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                return false;
            long ran;
            if (Pending) ApplyRequests();
            // The hit shown is the one this step makes, if any.
            MemoryWatches.BeginSlice(backend);
            if (cpuIndex == 0)
            {
                M68000Processor cpu = backend.m68000;
                cpu.BreakpointResume = cpu.BreakpointAt(cpu.Position);
                // Past the clocks its last instruction already took.
                ran = cpu.RunX(cpu.SliceOverrun + 1);
                cpu.BreakpointResume = null;
            }
            else if (cpuIndex == 1)
            {
                // The Z80 retires an instruction's clocks one call at a time: run until one
                // more instruction has executed (or it is held: halted, reset or bus-granted).
                Z80Processor cpu = backend.z80;
                cpu.BreakpointResume = cpu.BreakpointAt(cpu.Position);
                long count = cpu.runState->Count;
                ran = 0;
                for (int i = 0; i < 64 && ran >= 0 && cpu.runState->Count == count; i++)
                    ran = cpu.RunX(1);
                cpu.BreakpointResume = null;
            }
            else return false;
            MemoryWatches.Stops(-1);
            return ran >= 0;
        }

        // Something for the emulation thread between two slices: a trace that starts or ends, a
        // save to write.
        internal static volatile bool Pending;
        private static TaskCompletionSource? flush;

        internal static void ApplyRequests()
        {
            Pending = false;
            Trace.Apply();
            if (Interlocked.Exchange(ref flush, null) is not { } request) return;
            try
            {
                Program.instance?.hw?.cartridge.WriteSave(true);
                request.SetResult();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { request.SetException(error); }
        }

        // The save written to its file, by the emulation thread while it runs; here while it does not.
        internal static void FlushSave()
        {
            TaskCompletionSource request = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Program.instance?.running == true)
            {
                flush = request;
                Pending = true;
                for (int i = 0; i < 100; i++)
                {
                    if (Task.WaitAny([request.Task], 20) == 0)
                    {
                        request.Task.GetAwaiter().GetResult();
                        return;
                    }
                    if (Program.instance?.running != true) break;
                }
                // Taken after all: wait for it. Otherwise it is this thread's again.
                if (Interlocked.CompareExchange(ref flush, null, request) != request)
                {
                    request.Task.GetAwaiter().GetResult();
                    return;
                }
                if (Program.instance?.running == true) throw new InvalidOperationException("The console is busy: try again");
            }
            Program.instance?.hw?.cartridge.WriteSave(true);
        }

        private static bool Install(Program backend, int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            uint address = (uint)key;
            int space = (int)(key >> 32);
            if (cpuIndex == 0 && backend.m68000 != null)
                return space switch
                {
                    0 => backend.m68000.SetBreakpoint(address, bpType, bpFlags),
                    2 => address < 0x1000000 && backend.m68000.SetPhysicalBreakpoint(MemoryLayout.BREAKPOINT_ROM + (int)(address >> 1), bpType, bpFlags),
                    3 => address < RAM.SIZE_MAIN_RAM && backend.m68000.SetPhysicalBreakpoint(MemoryLayout.BREAKPOINT_MAIN_RAM + (int)(address >> 1), bpType, bpFlags),
                    _ => false
                };
            if (cpuIndex == 1 && backend.z80 != null)
                return space switch
                {
                    0 => backend.z80.SetBreakpoint(address, bpType, bpFlags),
                    4 => backend.z80.SetPhysicalBreakpoint((int)address, bpType, bpFlags),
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

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null) return false;
            lock (BreakPointLock)
            {
                // Before a launch there is no cache yet: the record waits for ReapplyBreakpoints.
                if (backend.m68000 != null && !Install(backend, cpuIndex, key, bpType, bpFlags)) return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
            }
            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, ulong key)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null) return false;
            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(key)) return false;
                Install(backend, cpuIndex, key, 0, 0);
            }
            return true;
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            Program? backend = Program.instance;
            if ((uint)cpuIndex >= (uint)BreakPoints.Length || backend == null) return false;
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
