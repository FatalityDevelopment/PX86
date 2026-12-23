using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.Debugger
{
    // Raw reads return bytes in guest order.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = VR4300, 1 = RSP. Keyed (ulong)space << 32 | address: space 0 = a CPU
        // address, 3 = an RDRAM offset, 4 = an SP memory offset (DMEM then IMEM) (Grpc.Spaces
        // order).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        internal static CPU? cpu;
        internal static RSP? rsp;

        public static bool CpuStep(int cpuIndex)
        {
            if (cpuIndex == 0)
            {
                if (cpu == null || cpu.runState == null) return false;
                if (MemoryWatches.Dirty) MemoryWatches.Apply(cpu);
                MemoryWatches.ClearHit();
                // The instruction a memory watch stopped runs once past its watches.
                return (MemoryWatches.Stopped ? MemoryWatches.StepPastStop(cpu) : cpu.Tracing ? cpu.TraceStep() : cpu.Exec1()) == 0;
            }
            if (cpuIndex == 1)
                return rsp != null && rsp.Exec1() == 0;

            return false;
        }

        // Match PS2: skip the current instruction without executing it.
        public static void CpuStepOver(int cpuIndex)
        {
            if (cpuIndex == 0 && cpu != null && cpu.runState != null)
            {
                cpu.runState->GlobalIndex++;
                if ((cpu.runState->GlobalIndex >> 10) != cpu.runState->ExecPage)
                    cpu.runState->ExecRAM = null;
            }
            else if (cpuIndex == 1 && rsp != null)
            {
                rsp.State->PC = (rsp.State->PC + 4) & 0xffc;
            }
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }

        // Sets (type 0 clears) one record in the breakpoint cache. False: nothing executes there.
        private static bool Install(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            uint address = (uint)key;
            if (cpuIndex == 1)
                return rsp != null && key >> 32 == 0 && address < 0x1000 && rsp.SetBreakpoint(address, bpType, bpFlags);
            if (cpuIndex != 0 || cpu == null) return false;
            return (key >> 32) switch
            {
                0 => cpu.SetBreakpoint(unchecked((ulong)(long)(int)address), bpType, bpFlags),
                3 => address < RAM.RDRAMSize && cpu.SetPhysicalBreakpoint((int)(address >> 2), bpType, bpFlags),
                4 => address < (uint)(CPU.SPICacheEntries << 2) && cpu.SetPhysicalBreakpoint(CPU.RDRAMICacheEntries + (int)(address >> 2), bpType, bpFlags),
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
                        all &= Install(cpu, breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);
                return all;
            }
        }

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (!Install(cpuIndex, key, bpType, bpFlags))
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
                Install(cpuIndex, key, 0, 0);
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
                    Install(cpuIndex, key, 0, 0);
                BreakPoints[cpuIndex].Clear();
            }

            return true;
        }

        public static byte[] Read(uint address, byte length)
        {
            if (length is not (1 or 2 or 4 or 8) || (ulong)address + length > 0x100000000UL)
                return [];

            if (address >= 0x80000000 && address < 0xc0000000)
                address &= 0x1fffffff;

            byte* source;
            uint offset, size;
            if (address < RAM.RDRAMSize)
            {
                source = RAM.RDRAMPtr;
                offset = address;
                size = RAM.RDRAMSize;
            }
            else if (address >= 0x04000000 && address < 0x04001000)
            {
                source = RAM.SPDMEMPtr;
                offset = address - 0x04000000;
                size = RAM.SPMemorySize;
            }
            else if (address >= 0x04001000 && address < 0x04002000)
            {
                source = RAM.SPIMEMPtr;
                offset = address - 0x04001000;
                size = RAM.SPMemorySize;
            }
            else
                return [];

            if (offset + length > size)
                return [];
            byte[] result = new byte[length];
            for (uint i = 0; i < length; i++)
                result[i] = source[(offset + i) ^ 3];
            return result;
        }

        // TODO: Writes must coordinate with GPU ownership of shared RDRAM and
        // VR4300/RSP recompiler invalidation. Link these at the execution boundary.
        // Live reads are not coherent CPU/RSP/GPU snapshots. Cartridge/save/PIF,
        // MMIO, translated virtual addresses and 64-bit addresses need owner access.
        // Managed breakpoints still need CPU installers; frame advance needs a
        // frame-boundary stop. Remote control steps only while Program is paused.
    }
}
