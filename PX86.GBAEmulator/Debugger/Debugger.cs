using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.Debugger
{
    // Debugger backing-memory access; does not issue CPU bus cycles or touch I/O.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = ARM7TDMI. Keyed (ulong)space << 32 | address: space 0 = a CPU address,
        // 2 = a BIOS offset, 3 = an EWRAM offset, 4 = an IWRAM offset, 5 = a ROM offset (Grpc.Spaces order).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new()];

        internal static CPU.CPU? cpu;

        // A halted CPU waits for its interrupt first, two frames at most: it stays halted then.
        private const int MostWaits = 2 * 280896;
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
            if (MemoryWatches.Dirty) MemoryWatches.Apply();
            // A memory watch stop held after its instruction: the step reports only its own hit.
            MemoryWatches.ClearHit(cpu);
            bool stepped = Execute();
            MemoryWatches.Stops(cpu);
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
                cpu?.bus.cartridge.StoreSave(true);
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
            cpu?.bus.cartridge.StoreSave(true);
        }

        // Match PS2: skip the current instruction without executing it.
        public static void CpuStepOver(int cpuIndex)
        {
            if (cpuIndex != 0 || cpu == null || cpu.runState == null)
                return;

            bool thumb = (*cpu.CPSR & CPU.CPU.T) != 0;
            cpu.runState->Address += thumb ? 2u : 4u;
            cpu.runState->GlobalIndex = uint.MaxValue;
            cpu.runState->Sequential = false;
        }

        // Sets (type 0 clears) one record in the breakpoint cache. False: nothing executes there.
        private static bool Install(ulong key, byte bpType, byte bpFlags)
        {
            if (cpu == null) return false;
            uint address = (uint)key;
            return (key >> 32) switch
            {
                0 => cpu.SetBreakpoint(address, bpType, bpFlags),
                2 => address < 0x4000 && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_BIOS + (int)(address >> 1), bpType, bpFlags),
                3 => address < Memory.RAM.SIZE_EWRAM && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_EWRAM + (int)(address >> 1), bpType, bpFlags),
                4 => address < Memory.RAM.SIZE_IWRAM && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_IWRAM + (int)(address >> 1), bpType, bpFlags),
                5 => address < (uint)cpu.bus.cartridge.ROMSize && cpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_ROM + (int)(address >> 1), bpType, bpFlags),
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

        public static byte[] Read(uint address, byte length)
        {
            if (length is not (1 or 2 or 4 or 8) || (ulong)address + length > 0x100000000UL)
                return [];

            ReadOnlySpan<byte> source;
            uint offset, mask;
            switch (address >> 24)
            {
                case 0x00 when address < RAM.BIOS.Length:
                    source = RAM.BIOS;
                    offset = address;
                    mask = 0x3fff;
                    break;
                case 0x02:
                    source = new(RAM.EWRAM, RAM.SIZE_EWRAM);
                    offset = address & 0x3ffff;
                    mask = 0x3ffff;
                    break;
                case 0x03:
                    source = new(RAM.IWRAM, RAM.SIZE_IWRAM);
                    offset = address & 0x7fff;
                    mask = 0x7fff;
                    break;
                case 0x05:
                    source = new(RAM.Palette, RAM.SIZE_Palette);
                    offset = address & 0x3ff;
                    mask = 0x3ff;
                    break;
                case 0x06:
                    source = new(RAM.VRAM, RAM.SIZE_VRAM);
                    offset = address & 0x1ffff;
                    if (offset >= 0x18000) offset -= 0x8000;
                    mask = offset < 0x10000 ? 0xffffu : 0x7fffu;
                    break;
                case 0x07:
                    source = new(RAM.OAM, RAM.SIZE_OAM);
                    offset = address & 0x3ff;
                    mask = 0x3ff;
                    break;
                case >= 0x08 and <= 0x0D when cpu != null && !cpu.bus.cartridge.IsEEPROM(address):
                    source = cpu.bus.cartridge.ROM.AsSpan(0, cpu.bus.cartridge.ROMSize);
                    offset = address & 0x1ffffff;
                    mask = 0x1ffffff;
                    break;
                case 0x0E or 0x0F when cpu != null:
                    source = cpu.bus.cartridge.Save;
                    offset = (uint)cpu.bus.cartridge.SaveOffset(address);
                    mask = cpu.bus.cartridge.IsFlash ? 0xffffu : 0x7fffu;
                    break;
                default:
                    return [];
            }

            // Reject a request spanning a mirror/region boundary as a whole.
            if ((address & mask) + length > mask + 1 || offset + length > source.Length)
                return [];
            return source.Slice((int)offset, length).ToArray();
        }

        public static bool Write(uint address, byte[] data, byte length)
        {
            if (length is not (1 or 2 or 4 or 8) || data == null || data.Length != length)
                return false;

            // Work RAM is fetched from its backing on every instruction. The
            // interpreter already compares raw bytes before reusing decoded data.
            Span<byte> destination;
            uint offset;
            switch (address >> 24)
            {
                case 0x02:
                    destination = new(RAM.EWRAM, RAM.SIZE_EWRAM);
                    offset = address & 0x3ffff;
                    break;
                case 0x03:
                    destination = new(RAM.IWRAM, RAM.SIZE_IWRAM);
                    offset = address & 0x7fff;
                    break;
                default:
                    return false;
            }
            if (offset + length > destination.Length)
                return false;
            data.CopyTo(destination.Slice((int)offset));
            return true;
        }

        // I/O and video/save writes still need owner synchronization.
        // Managed breakpoints still need a CPU installer.
        // RAM reads/writes above are live observations/patches, not atomic snapshots.
    }
}
