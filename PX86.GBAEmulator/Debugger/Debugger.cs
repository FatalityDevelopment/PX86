using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.Debugger
{
    // Debugger backing-memory access; does not issue CPU bus cycles or touch I/O.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = ARM7TDMI. Preserve the supplied addresses.
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new()];

        internal static CPU.CPU? cpu;

        public static bool CpuStep(int cpuIndex)
        {
            return cpuIndex == 0 && cpu != null && cpu.runState != null && cpu.Exec1() == 0;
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
