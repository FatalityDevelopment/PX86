using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using EEProcessor = PX86.PS2Emulator.EE.EE;
using IOPProcessor = PX86.PS2Emulator.IOP.IOP;

namespace PX86.PS2Emulator.Debugger
{
    // Hardware debugger operations. Keep remote transport details outside the core.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = EE, 1 = IOP. Preserve the supplied virtual addresses.
        // Keyed (ulong)space << 32 | address: space 0 = the CPU's virtual address, 2 = an EE RAM
        // offset, 3 = an IOP RAM offset (Grpc.Spaces index + 1).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        private static readonly GCHandle HlePin = GCHandle.Alloc(RAM.HLE_RAM, GCHandleType.Pinned);
        private static readonly GCHandle HwPin = GCHandle.Alloc(RAM.HW_REGS, GCHandleType.Pinned);
        private static readonly GCHandle GsPin = GCHandle.Alloc(RAM.GS_REGS, GCHandleType.Pinned);
        private static readonly GCHandle Rom1Pin = GCHandle.Alloc(RAM.ROM1, GCHandleType.Pinned);
        private static readonly GCHandle Rom2Pin = GCHandle.Alloc(RAM.ROM2, GCHandleType.Pinned);
        private static readonly GCHandle EromPin = GCHandle.Alloc(RAM.EROM, GCHandleType.Pinned);
        private static readonly GCHandle IopHwPin = GCHandle.Alloc(RAM.IOP_HW_REGS, GCHandleType.Pinned);
        private static readonly GCHandle CdvdPin = GCHandle.Alloc(RAM.CDVD_REGS, GCHandleType.Pinned);
        private static readonly GCHandle Vu0CodePin = GCHandle.Alloc(RAM.VU0_CODE, GCHandleType.Pinned);
        private static readonly GCHandle Vu0DataPin = GCHandle.Alloc(RAM.VU0_DATA, GCHandleType.Pinned);
        private static readonly GCHandle Vu1CodePin = GCHandle.Alloc(RAM.VU1_CODE, GCHandleType.Pinned);
        private static readonly GCHandle Vu1DataPin = GCHandle.Alloc(RAM.VU1_DATA, GCHandleType.Pinned);

        public static byte[] Read(uint vAddr, byte length)
        {
            if (length != 1 && length != 2 && length != 4 && length != 8 && length != 16)
                return [];

            byte[] data = new byte[length];
            for (uint i = 0; i < length; i++)
            {
                if ((ulong)vAddr + i > uint.MaxValue)
                    return [];

                byte* source = TranslateMemPtr(vAddr + i);
                if (source == null)
                    return [];

                data[i] = *source;
            }

            return data;
        }

        public static bool Write(uint vAddr, byte[] data, byte length)
        {
            if (length != 1 && length != 2 && length != 4 && length != 8 && length != 16)
                return false;

            if (data == null || data.Length != length || (ulong)vAddr + length > (ulong)uint.MaxValue + 1)
                return false;

            uint address = vAddr;
            if (address >= 0x80000000u && address < 0xC0000000u)
                address &= 0x1FFFFFFFu;

            if (address >= 0x20000000u && address < 0x22000000u)
                address -= 0x20000000u;
            else if (address >= 0x30000000u && address < 0x32000000u)
                address -= 0x30000000u;

            // BIOS and expansion ROMs are read-only, including their KSEG mirrors.
            if (address >= 0x1FC00000u && address - 0x1FC00000u < RAM.SIZE_ROM0 ||
                address >= 0x1E000000u && address - 0x1E000000u < RAM.SIZE_ROM1 ||
                address >= 0x1E400000u && address - 0x1E400000u < RAM.SIZE_ROM2 ||
                address >= 0x1A000000u && address - 0x1A000000u < RAM.SIZE_EROM)
                return false;

            byte* destination = TranslateMemPtr(vAddr);
            if (destination == null)
                return false;

            // Verify the entire range before writing; no partial writes across regions.
            for (uint i = 1; i < length; i++)
            {
                if (TranslateMemPtr(vAddr + i) != destination + i)
                    return false;
            }

            bool eeRam = address < RAM.SIZE_EE;
            bool iopRam = address >= 0x1C000000u && address - 0x1C000000u < RAM.SIZE_IOP;

            EEProcessor? ee = eeRam ? EEProcessor.instance : null;
            IOPProcessor? iop = iopRam ? IOPProcessor.instance : null;
            if (eeRam && ee == null || iopRam && iop == null)
                return false;

            // A stopped PS2 has no memory of its own in the unified block.
            if ((nuint)destination - (nuint)UnifiedMemory.Base < UnifiedMemory.Size && EEProcessor.instance?.CachesLive != true)
                return false;

            for (int i = 0; i < length; i++)
                destination[i] = data[i];

            // Only EE and IOP main RAM have cached instructions for debugger writes.
            if (eeRam)
            {
                int first = (int)(address >> 2);
                int last = (int)((address + length - 1) >> 2);
                ee!.InvalidateCacheRange(first, last, RAM.EE);
            }
            else if (iopRam)
            {
                uint offset = address - 0x1C000000u;
                int first = (int)(offset >> 2);
                int count = (int)(((offset & 3) + length + 3) >> 2);
                iop!.InvalidateICacheWriteRange(first, count, RAM.IOP);
            }

            return true;
        }

        public static byte* TranslateMemPtr(uint vAddr)
        {
            // EE-visible KSEG0/KSEG1 addresses alias their physical backing regions.
            if (vAddr >= 0x80000000u && vAddr < 0xC0000000u)
                vAddr &= 0x1FFFFFFFu;

            // EE main RAM also has direct uncached aliases.
            if (vAddr >= 0x20000000u && vAddr < 0x22000000u)
                vAddr -= 0x20000000u;
            else if (vAddr >= 0x30000000u && vAddr < 0x32000000u)
                vAddr -= 0x30000000u;

            if (vAddr < RAM.SIZE_EE)
                return (byte*)RAM.EE + vAddr;

            if (vAddr >= 0x05390000u && vAddr - 0x05390000u < RAM.SIZE_HLE_RAM)
                return (byte*)HlePin.AddrOfPinnedObject() + (vAddr - 0x05390000u);

            if (vAddr >= 0x05400000u && vAddr - 0x05400000u < RAM.SIZE_EE_EXPANSION_RAM)
                return (byte*)RAM.EE_EXPANSION_RAM + (vAddr - 0x05400000u);

            if (vAddr >= 0x70000000u && vAddr - 0x70000000u < RAM.SIZE_EE_SCRATCHPAD)
                return (byte*)RAM.EE_SCRATCHPAD + (vAddr - 0x70000000u);

            if (vAddr >= 0x10000000u && vAddr - 0x10000000u < RAM.SIZE_HW_REGS)
                return (byte*)HwPin.AddrOfPinnedObject() + (vAddr - 0x10000000u);

            if (vAddr >= 0x12000000u && vAddr - 0x12000000u < RAM.SIZE_GS_REGS)
                return (byte*)GsPin.AddrOfPinnedObject() + (vAddr - 0x12000000u);

            if (vAddr >= 0x1FC00000u && vAddr - 0x1FC00000u < RAM.SIZE_ROM0)
                return (byte*)RAM.ROM0 + (vAddr - 0x1FC00000u);

            if (vAddr >= 0x1E000000u && vAddr - 0x1E000000u < RAM.SIZE_ROM1)
                return (byte*)Rom1Pin.AddrOfPinnedObject() + (vAddr - 0x1E000000u);

            if (vAddr >= 0x1E400000u && vAddr - 0x1E400000u < RAM.SIZE_ROM2)
                return (byte*)Rom2Pin.AddrOfPinnedObject() + (vAddr - 0x1E400000u);

            if (vAddr >= 0x1A000000u && vAddr - 0x1A000000u < RAM.SIZE_EROM)
                return (byte*)EromPin.AddrOfPinnedObject() + (vAddr - 0x1A000000u);

            if (vAddr >= 0x1C000000u && vAddr - 0x1C000000u < RAM.SIZE_IOP)
                return (byte*)RAM.IOP + (vAddr - 0x1C000000u);

            if (vAddr >= 0x1F000000u && vAddr - 0x1F000000u < RAM.SIZE_PS1_EXPANSION)
                return (byte*)RAM.PS1_EXPANSION + (vAddr - 0x1F000000u);

            if (vAddr >= 0x1F801000u && vAddr - 0x1F801000u < RAM.SIZE_IOP_HW_REGS)
                return (byte*)IopHwPin.AddrOfPinnedObject() + (vAddr - 0x1F801000u);

            if (vAddr >= 0x1F402000u && vAddr - 0x1F402000u < RAM.SIZE_CDVD_REGS)
                return (byte*)CdvdPin.AddrOfPinnedObject() + (vAddr - 0x1F402000u);

            if (vAddr >= 0x11000000u && vAddr - 0x11000000u < RAM.SIZE_VU0_CODE)
                return (byte*)Vu0CodePin.AddrOfPinnedObject() + (vAddr - 0x11000000u);

            if (vAddr >= 0x11004000u && vAddr - 0x11004000u < RAM.SIZE_VU0_DATA)
                return (byte*)Vu0DataPin.AddrOfPinnedObject() + (vAddr - 0x11004000u);

            if (vAddr >= 0x11008000u && vAddr - 0x11008000u < RAM.SIZE_VU1_CODE)
                return (byte*)Vu1CodePin.AddrOfPinnedObject() + (vAddr - 0x11008000u);

            if (vAddr >= 0x1100C000u && vAddr - 0x1100C000u < RAM.SIZE_VU1_DATA)
                return (byte*)Vu1DataPin.AddrOfPinnedObject() + (vAddr - 0x1100C000u);

            if (vAddr >= 0xFFFE0000u && vAddr - 0xFFFE0000u < RAM.SIZE_KSEG3)
                return (byte*)RAM.KSEG3 + (vAddr - 0xFFFE0000u);

            if (vAddr >= 0x0BC10000u && vAddr - 0x0BC10000u < RAM.SIZE_0BC1)
                return (byte*)RAM._0BC1 + (vAddr - 0x0BC10000u);

            return null;
        }

        // Sets (type 0 clears) one record in its CPU's breakpoint cache. False: that CPU or space
        // has no cache, or the CPU is not there.
        private static bool Install(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            uint address = (uint)key;
            int space = (int)(key >> 32);
            if (cpuIndex == 0)
            {
                EEProcessor? ee = EEProcessor.instance;
                if (ee == null || space is not (0 or 2)) return false;
                if (space == 0) ee.SetBreakpoint(address, bpType, bpFlags);
                else if (address < RAM.SIZE_EE) ee.SetPhysicalBreakpoint(RAM.EE, address, bpType, bpFlags);
                else return false;
                return true;
            }
            IOPProcessor? iop = IOPProcessor.instance;
            if (iop == null || space is not (0 or 3)) return false;
            if (space == 3)
            {
                if (address >= RAM.SIZE_IOP) return false;
                iop.SetPhysicalBreakpoint(RAM.IOP, address, bpType, bpFlags);
                return true;
            }
            // Callers may supply the EE-visible IOP RAM window instead of an IOP PC.
            uint physical = address >= 0x80000000u && address < 0xC0000000u ? address & 0x1FFFFFFFu : address;
            iop.SetBreakpoint(physical >= 0x1C000000u && physical - 0x1C000000u < RAM.SIZE_IOP
                ? physical - 0x1C000000u : address, bpType, bpFlags);
            return true;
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
                if (!BreakPoints[cpuIndex].ContainsKey(key) || !Install(cpuIndex, key, 0, 0))
                    return false;
                return BreakPoints[cpuIndex].Remove(key);
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                foreach (ulong key in BreakPoints[cpuIndex].Keys)
                    if (!Install(cpuIndex, key, 0, 0))
                        return false;
                BreakPoints[cpuIndex].Clear();
            }

            return true;
        }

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

        public static bool CpuStep(int cpuIndex)
        {
            EEProcessor? ee = EEProcessor.instance;
            IOPProcessor? iop = IOPProcessor.instance;

            if (cpuIndex == 0 ? ee == null || ee.runState == null : cpuIndex != 1 || iop == null || iop.runState == null)
                return false;
            return ExecutionTrace.Step(cpuIndex) && (cpuIndex == 0 ? ee!.Exec1() : iop!.Exec1()) == 0;
        }

        public static void CpuStepOver(int cpuIndex)
        {
            EEProcessor? ee = EEProcessor.instance;
            IOPProcessor? iop = IOPProcessor.instance;

            if (cpuIndex == 0 && ee != null && ee.runState != null)
                ee.runState->GlobalIndex++;
            else if (cpuIndex == 1 && iop != null && iop.runState != null)
                iop.runState->GlobalIndex++;
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }
    }
}
