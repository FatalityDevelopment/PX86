using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.Debugger
{
    // Debugger backing-memory access; does not issue CPU bus cycles or touch I/O.
    public static class Debugger
    {
        private static readonly object BreakPointLock = new();
        // CPU selectors: 0 = ARM7TDMI. Preserve the supplied addresses.
        private static readonly Dictionary<uint, byte>[] BreakPoints = [new()];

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
            if (length is not (1 or 2 or 4 or 8) || (ulong)address + length > 0x100000000UL)
                return [];

            byte[]? source;
            uint offset, mask;
            switch (address >> 24)
            {
                case 0x00 when address < RAM.BIOS.Length:
                    source = RAM.BIOS;
                    offset = address;
                    mask = 0x3fff;
                    break;
                case 0x02:
                    source = RAM.EWRAM;
                    offset = address & 0x3ffff;
                    mask = 0x3ffff;
                    break;
                case 0x03:
                    source = RAM.IWRAM;
                    offset = address & 0x7fff;
                    mask = 0x7fff;
                    break;
                case 0x05:
                    source = RAM.Palette;
                    offset = address & 0x3ff;
                    mask = 0x3ff;
                    break;
                case 0x06:
                    source = RAM.VRAM;
                    offset = address & 0x1ffff;
                    if (offset >= 0x18000) offset -= 0x8000;
                    mask = offset < 0x10000 ? 0xffffu : 0x7fffu;
                    break;
                case 0x07:
                    source = RAM.OAM;
                    offset = address & 0x3ff;
                    mask = 0x3ff;
                    break;
                default:
                    return [];
            }

            // Reject a request spanning a mirror/region boundary as a whole.
            if ((address & mask) + length > mask + 1 || offset + length > source.Length)
                return [];
            return source.AsSpan((int)offset, length).ToArray();
        }

        public static bool Write(uint address, byte[] data, byte length)
        {
            if (length is not (1 or 2 or 4 or 8) || data == null || data.Length != length)
                return false;

            // Work RAM is fetched from its backing on every instruction. The
            // interpreter already compares raw bytes before reusing decoded data.
            byte[] destination;
            uint offset;
            switch (address >> 24)
            {
                case 0x02:
                    destination = RAM.EWRAM;
                    offset = address & 0x3ffff;
                    break;
                case 0x03:
                    destination = RAM.IWRAM;
                    offset = address & 0x7fff;
                    break;
                default:
                    return false;
            }
            if (offset + length > destination.Length)
                return false;
            data.CopyTo(destination, (int)offset);
            return true;
        }

        // TODO: Link the live CPU/bus/cartridge and an emulation-thread completion
        // point for registers, ARM/Thumb disassembly, I/O, video/save writes,
        // status/step, breakpoints and controller injection. Pause/resume and
        // file save/load already queue through CrossThreadCMD; slot loads use
        // Program.PrepareState. Completion and slot saves need owner access.
        // RAM reads/writes above are live observations/patches, not atomic snapshots.
    }
}
