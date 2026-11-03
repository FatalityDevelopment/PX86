using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.Debugger
{
    // Raw reads return guest byte order, independent of the PINE wire encoding.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = VR4300, 1 = RSP. Preserve the supplied addresses.
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        internal static CPU? cpu;
        internal static RSP? rsp;

        public static bool CpuStep(int cpuIndex)
        {
            if (cpuIndex == 0)
                return cpu != null && cpu.runState != null && cpu.Exec1() == 0;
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

        public static bool ReapplyBreakpoints()
        {
            // Keep the managed records across reset. CPU breakpoint setters are not implemented yet.
            lock (BreakPointLock)
            {
                foreach (var breakpoints in BreakPoints)
                {
                    if (breakpoints.Count != 0)
                        return false;
                }
            }
            return true;
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            // Management only; installing the CPU breakpoint remains unwired.
            lock (BreakPointLock)
                BreakPoints[cpuIndex][vAddr] = (bpType, bpFlags);

            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, uint vAddr)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
                return BreakPoints[cpuIndex].Remove(vAddr);
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
                BreakPoints[cpuIndex].Clear();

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
        // frame-boundary stop. PINE steps only while Program is paused.
    }
}
