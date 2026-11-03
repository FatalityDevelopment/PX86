using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using EEProcessor = PX86.PS2Emulator.EE.EE;
using IOPProcessor = PX86.PS2Emulator.IOP.IOP;

namespace PX86.PS2Emulator.Debugger
{
    // Hardware debugger operations. No PINE protocol or socket logic belongs here.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = EE, 1 = IOP. Preserve the supplied virtual addresses.
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new(), new()];

        private static readonly GCHandle HlePin = GCHandle.Alloc(RAM.HLE_RAM, GCHandleType.Pinned);
        private static readonly GCHandle ExpansionPin = GCHandle.Alloc(RAM.EE_EXPANSION_RAM, GCHandleType.Pinned);
        private static readonly GCHandle EePin = GCHandle.Alloc(RAM.EE, GCHandleType.Pinned);
        private static readonly GCHandle ScratchpadPin = GCHandle.Alloc(RAM.EE_SCRATCHPAD, GCHandleType.Pinned);
        private static readonly GCHandle HwPin = GCHandle.Alloc(RAM.HW_REGS, GCHandleType.Pinned);
        private static readonly GCHandle GsPin = GCHandle.Alloc(RAM.GS_REGS, GCHandleType.Pinned);
        private static readonly GCHandle Rom0Pin = GCHandle.Alloc(RAM.ROM0, GCHandleType.Pinned);
        private static readonly GCHandle Rom1Pin = GCHandle.Alloc(RAM.ROM1, GCHandleType.Pinned);
        private static readonly GCHandle Rom2Pin = GCHandle.Alloc(RAM.ROM2, GCHandleType.Pinned);
        private static readonly GCHandle EromPin = GCHandle.Alloc(RAM.EROM, GCHandleType.Pinned);
        private static readonly GCHandle IopPin = GCHandle.Alloc(RAM.IOP, GCHandleType.Pinned);
        private static readonly GCHandle Ps1ExpansionPin = GCHandle.Alloc(RAM.PS1_EXPANSION, GCHandleType.Pinned);
        private static readonly GCHandle IopHwPin = GCHandle.Alloc(RAM.IOP_HW_REGS, GCHandleType.Pinned);
        private static readonly GCHandle CdvdPin = GCHandle.Alloc(RAM.CDVD_REGS, GCHandleType.Pinned);
        private static readonly GCHandle Vu0CodePin = GCHandle.Alloc(RAM.VU0_CODE, GCHandleType.Pinned);
        private static readonly GCHandle Vu0DataPin = GCHandle.Alloc(RAM.VU0_DATA, GCHandleType.Pinned);
        private static readonly GCHandle Vu1CodePin = GCHandle.Alloc(RAM.VU1_CODE, GCHandleType.Pinned);
        private static readonly GCHandle Vu1DataPin = GCHandle.Alloc(RAM.VU1_DATA, GCHandleType.Pinned);
        private static readonly GCHandle Kseg3Pin = GCHandle.Alloc(RAM.KSEG3, GCHandleType.Pinned);
        private static readonly GCHandle SpecialWindowPin = GCHandle.Alloc(RAM._0BC1, GCHandleType.Pinned);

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
                return (byte*)EePin.AddrOfPinnedObject() + vAddr;

            if (vAddr >= 0x05390000u && vAddr - 0x05390000u < RAM.SIZE_HLE_RAM)
                return (byte*)HlePin.AddrOfPinnedObject() + (vAddr - 0x05390000u);

            if (vAddr >= 0x05400000u && vAddr - 0x05400000u < RAM.SIZE_EE_EXPANSION_RAM)
                return (byte*)ExpansionPin.AddrOfPinnedObject() + (vAddr - 0x05400000u);

            if (vAddr >= 0x70000000u && vAddr - 0x70000000u < RAM.SIZE_EE_SCRATCHPAD)
                return (byte*)ScratchpadPin.AddrOfPinnedObject() + (vAddr - 0x70000000u);

            if (vAddr >= 0x10000000u && vAddr - 0x10000000u < RAM.SIZE_HW_REGS)
                return (byte*)HwPin.AddrOfPinnedObject() + (vAddr - 0x10000000u);

            if (vAddr >= 0x12000000u && vAddr - 0x12000000u < RAM.SIZE_GS_REGS)
                return (byte*)GsPin.AddrOfPinnedObject() + (vAddr - 0x12000000u);

            if (vAddr >= 0x1FC00000u && vAddr - 0x1FC00000u < RAM.SIZE_ROM0)
                return (byte*)Rom0Pin.AddrOfPinnedObject() + (vAddr - 0x1FC00000u);

            if (vAddr >= 0x1E000000u && vAddr - 0x1E000000u < RAM.SIZE_ROM1)
                return (byte*)Rom1Pin.AddrOfPinnedObject() + (vAddr - 0x1E000000u);

            if (vAddr >= 0x1E400000u && vAddr - 0x1E400000u < RAM.SIZE_ROM2)
                return (byte*)Rom2Pin.AddrOfPinnedObject() + (vAddr - 0x1E400000u);

            if (vAddr >= 0x1A000000u && vAddr - 0x1A000000u < RAM.SIZE_EROM)
                return (byte*)EromPin.AddrOfPinnedObject() + (vAddr - 0x1A000000u);

            if (vAddr >= 0x1C000000u && vAddr - 0x1C000000u < RAM.SIZE_IOP)
                return (byte*)IopPin.AddrOfPinnedObject() + (vAddr - 0x1C000000u);

            if (vAddr >= 0x1F000000u && vAddr - 0x1F000000u < RAM.SIZE_PS1_EXPANSION)
                return (byte*)Ps1ExpansionPin.AddrOfPinnedObject() + (vAddr - 0x1F000000u);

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
                return (byte*)Kseg3Pin.AddrOfPinnedObject() + (vAddr - 0xFFFE0000u);

            if (vAddr >= 0x0BC10000u && vAddr - 0x0BC10000u < RAM.SIZE_0BC1)
                return (byte*)SpecialWindowPin.AddrOfPinnedObject() + (vAddr - 0x0BC10000u);

            return null;
        }

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (cpuIndex == 0)
                {
                    EEProcessor? ee = EEProcessor.instance;
                    if (ee == null)
                        return false;

                    ee.SetBreakpoint(vAddr, bpType, bpFlags);
                }
                else
                {
                    IOPProcessor? iop = IOPProcessor.instance;
                    if (iop == null)
                        return false;

                    // PINE may supply the EE-visible IOP RAM window instead of an IOP PC.
                    uint address = vAddr >= 0x80000000u && vAddr < 0xC0000000u
                        ? vAddr & 0x1FFFFFFFu : vAddr;
                    uint iopAddress = address >= 0x1C000000u && address - 0x1C000000u < RAM.SIZE_IOP
                        ? address - 0x1C000000u : vAddr;
                    iop.SetBreakpoint(iopAddress, bpType, bpFlags);
                }

                BreakPoints[cpuIndex][vAddr] = (bpType, bpFlags);
            }

            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, uint vAddr)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].ContainsKey(vAddr))
                    return false;

                if (cpuIndex == 0)
                {
                    EEProcessor? ee = EEProcessor.instance;
                    if (ee == null)
                        return false;

                    ee.SetBreakpoint(vAddr, 0, 0);
                }
                else
                {
                    IOPProcessor? iop = IOPProcessor.instance;
                    if (iop == null)
                        return false;

                    uint address = vAddr >= 0x80000000u && vAddr < 0xC0000000u
                        ? vAddr & 0x1FFFFFFFu : vAddr;
                    uint iopAddress = address >= 0x1C000000u && address - 0x1C000000u < RAM.SIZE_IOP
                        ? address - 0x1C000000u : vAddr;
                    iop.SetBreakpoint(iopAddress, 0, 0);
                }

                return BreakPoints[cpuIndex].Remove(vAddr);
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (BreakPoints[cpuIndex].Count == 0)
                    return true;

                if (cpuIndex == 0)
                {
                    EEProcessor? ee = EEProcessor.instance;
                    if (ee == null)
                        return false;

                    foreach (uint address in BreakPoints[cpuIndex].Keys)
                        ee.SetBreakpoint(address, 0, 0);
                }
                else
                {
                    IOPProcessor? iop = IOPProcessor.instance;
                    if (iop == null)
                        return false;

                    foreach (uint vAddr in BreakPoints[cpuIndex].Keys)
                    {
                        uint address = vAddr >= 0x80000000u && vAddr < 0xC0000000u
                            ? vAddr & 0x1FFFFFFFu : vAddr;
                        uint iopAddress = address >= 0x1C000000u && address - 0x1C000000u < RAM.SIZE_IOP
                            ? address - 0x1C000000u : vAddr;
                        iop.SetBreakpoint(iopAddress, 0, 0);
                    }
                }

                BreakPoints[cpuIndex].Clear();
            }

            return true;
        }

        public static bool ReapplyBreakpoints()
        {
            lock (BreakPointLock)
            {
                EEProcessor? ee = EEProcessor.instance;
                IOPProcessor? iop = IOPProcessor.instance;
                if ((BreakPoints[0].Count != 0 && ee == null) ||
                    (BreakPoints[1].Count != 0 && iop == null))
                    return false;

                foreach (var breakpoint in BreakPoints[0])
                    ee!.SetBreakpoint(breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);

                foreach (var breakpoint in BreakPoints[1])
                {
                    uint vAddr = breakpoint.Key;
                    uint address = vAddr >= 0x80000000u && vAddr < 0xC0000000u
                        ? vAddr & 0x1FFFFFFFu : vAddr;
                    uint iopAddress = address >= 0x1C000000u && address - 0x1C000000u < RAM.SIZE_IOP
                        ? address - 0x1C000000u : vAddr;
                    iop!.SetBreakpoint(iopAddress, breakpoint.Value.Type, breakpoint.Value.Flags);
                }
            }

            return true;
        }

        public static bool CpuStep(int cpuIndex)
        {
            EEProcessor? ee = EEProcessor.instance;
            IOPProcessor? iop = IOPProcessor.instance;

            if (cpuIndex == 0)
                return ee != null && ee.runState != null && ee.Exec1() == 0;
            if (cpuIndex == 1)
                return iop != null && iop.runState != null && iop.Exec1() == 0;

            return false;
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
