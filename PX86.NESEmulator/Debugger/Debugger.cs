namespace PX86.NESEmulator.Debugger
{
    // CPU stepping uses the initialized CPU while Program is paused.
    // Memory peek/patch still needs bank-aware, side-effect-free access.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = CPU. Keyed (ulong)space << 32 | address: space 0 = a CPU address,
        // 2 = a work RAM offset, 3 = a PRG-RAM offset, 4 = a PRG-ROM offset (Grpc.Spaces order).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new()];

        internal static CPU.CPU? cpu;

        public static bool CpuStep(int cpuIndex)
        {
            if (cpuIndex != 0 || cpu == null || cpu.runState == null) return false;
            if (Pending) ApplyRequests();
            MemoryWatches.Slice();
            bool stepped = cpu.Exec1() == 0;
            MemoryWatches.Stops();
            return stepped;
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
                cpu?.bus.cartridge.WriteSave(true);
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
                    if (!Program.instance?.running == true) break;
                }
                // Taken after all: wait for it. Otherwise it is this thread's again.
                if (Interlocked.CompareExchange(ref flush, null, request) != request)
                {
                    request.Task.GetAwaiter().GetResult();
                    return;
                }
                if (Program.instance?.running == true) throw new InvalidOperationException("The console is busy: try again");
            }
            cpu?.bus.cartridge.WriteSave(true);
        }

        // Match PS2: skip the current instruction without executing it.
        public static void CpuStepOver(int cpuIndex)
        {
            if (cpuIndex != 0 || cpu == null || cpu.runState == null)
                return;

            ushort address = cpu.runState->Address;
            // Skipping must not read PPU/APU/controller registers.
            if (address >= 0x2000 && address < 0x6000)
                return;
            byte opcode = address < 0x2000
                ? cpu.bus.ram.WRAM[address & 0x7ff] : cpu.bus.cartridge.ReadCPU(address);
            int index = M6502.Fetch(opcode);
            M6502.ICacheEntry instruction = default;
            if (index < 0 || M6502.FetchRegs([opcode, 0, 0], 0, index, &instruction) < 0)
                return;

            cpu.runState->Address += instruction.Width;
            cpu.runState->GlobalIndex = cpu.runState->Address;
        }

        // Sets (type 0 clears) one record in the breakpoint cache. False: nothing executes there.
        private static bool Install(ulong key, byte bpType, byte bpFlags)
        {
            if (cpu == null) return false;
            uint address = (uint)key;
            var cartridge = cpu.bus.cartridge;
            return (key >> 32) switch
            {
                0 => address <= 0xFFFF && cpu.SetBreakpoint((ushort)address, bpType, bpFlags),
                2 => address < Memory.RAM.SIZE_WRAM && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_WRAM + (int)address, bpType, bpFlags),
                3 => address < (uint)cartridge.SaveRAMSize && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_PRG_RAM + (int)address, bpType, bpFlags),
                4 => address < (uint)cartridge.PRGSize && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_PRG_ROM + (int)address, bpType, bpFlags),
                _ => false
            };
        }

        // A launch emptied the cache: every record goes back in.
        public static bool ReapplyBreakpoints()
        {
            lock (BreakPointLock)
            {
                bool all = true;
                foreach (var breakpoint in BreakPoints[0])
                    all &= Install(breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);
                return all;
            }
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (!Install(key, bpType, bpFlags))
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
                if (!BreakPoints[cpuIndex].Remove(key))
                    return false;
                Install(key, 0, 0);
                return true;
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                foreach (ulong key in BreakPoints[cpuIndex].Keys)
                    Install(key, 0, 0);
                BreakPoints[cpuIndex].Clear();
            }

            return true;
        }
    }
}
