namespace PX86.GBCEmulator.Debugger
{
    // CPU stepping uses the initialized CPU while Program is paused.
    // Memory peek/patch still needs bank-aware, side-effect-free access.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = CPU. Keyed (ulong)space << 32 | address: space 0 = a CPU address,
        // 2 = a ROM offset, 3 = a save RAM offset, 4 = a work RAM offset, 5 = an HRAM offset
        // (Grpc.Spaces order).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new()];

        internal static CPU.CPU? cpu;

        // A halted CPU waits for its interrupt first, two frames at most: it stays halted then.
        private const int MostWaits = 2 * 2 * 70224 / 4;
        private static bool Execute()
        {
            int result, waits = 0;
            do result = cpu!.Exec1();
            while (result > 0 && ++waits < MostWaits && !MemoryWatches.Touched);
            return result >= 0;
        }

        public static bool CpuStep(int cpuIndex)
        {
            if (cpuIndex != 0 || cpu == null || cpu.runState == null) return false;
            if (Pending) ApplyRequests();
            MemoryWatches.Slice();
            bool stepped = Execute();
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

        // Sets (type 0 clears) one record in the breakpoint cache. False: nothing executes there.
        private static bool Install(ulong key, byte bpType, byte bpFlags)
        {
            if (cpu == null) return false;
            uint address = (uint)key;
            var cartridge = cpu.bus.cartridge;
            return (key >> 32) switch
            {
                0 => address <= 0xFFFF && cpu.SetBreakpoint((ushort)address, bpType, bpFlags),
                2 => address < (uint)cartridge.ROMSize && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_ROM + (int)address, bpType, bpFlags),
                3 => address < (uint)cartridge.SaveSize && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_SAVE + (int)address, bpType, bpFlags),
                4 => address < Memory.RAM.SIZE_WRAM && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_WRAM + (int)address, bpType, bpFlags),
                5 => address < Memory.RAM.SIZE_HRAM && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_HRAM + (int)address, bpType, bpFlags),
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
