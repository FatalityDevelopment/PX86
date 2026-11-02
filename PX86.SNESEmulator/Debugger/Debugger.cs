using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.Debugger
{
    // S-CPU work-RAM access only. PPU memory and SMP ARAM are separate address spaces.
    public static class Debugger
    {
        private static readonly object BreakPointLock = new();
        // CPU selectors: 0 = S-CPU, 1 = SMP, 2 = GSU. Preserve the supplied addresses.
        private static readonly Dictionary<uint, byte>[] BreakPoints = [new(), new(), new()];

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            // Management only; installing the CPU breakpoint remains unwired.
            lock (BreakPointLock)
                BreakPoints[cpuIndex][vAddr] = bpFlags;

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
            if (length is not (1 or 2 or 4 or 8) || address > 0xffffff)
                return [];

            uint bank = address >> 16;
            uint offset = address & 0xffff;
            if (bank is 0x7e or 0x7f)
                offset = address - 0x7e0000;
            else if ((bank & 0x7f) < 0x40 && offset + length <= 0x2000)
                offset = address & 0x1fff;
            else
                return [];

            if (offset + length > RAM.WRAM.Length)
                return [];
            return RAM.WRAM.AsSpan((int)offset, length).ToArray();
        }

        public static bool Write(uint address, byte[] data, byte length)
        {
            if (length is not (1 or 2 or 4 or 8) || data == null || data.Length != length || address > 0xffffff)
                return false;

            uint bank = address >> 16;
            uint offset = address & 0xffff;
            if (bank is 0x7e or 0x7f)
                offset = address - 0x7e0000;
            else if ((bank & 0x7f) < 0x40 && offset + length <= 0x2000)
                offset = address & 0x1fff;
            else
                return false;

            if (offset + length > RAM.WRAM.Length)
                return false;
            // S-CPU instruction reuse already checks the current opcode/operands.
            data.CopyTo(RAM.WRAM, (int)offset);
            return true;
        }

        // TODO: Link CPU/bus/cartridge/renderer instances. Disassembly needs the
        // live M/X widths and a CPU selector for S-CPU/SMP/GSU; do not guess them.
        // Stepping, coherent snapshots, I/O and auxiliary memory access,
        // breakpoints and input injection need owner-thread hooks.
        // Pause/resume and file save/load already queue through CrossThreadCMD;
        // slot loads use Program.PrepareState. Completion and slot saves need
        // owner access.
    }
}
