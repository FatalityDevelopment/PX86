using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.HWController
{
    // Physical MMIO and I/O port ownership. Unknown device behavior is a
    // reported failure, not a zero-filled register array.
    public sealed partial class HWController : IDisposable
    {
        internal static HWController instance = null!;
        public readonly PCI pci;
        public readonly LPC lpc;
        public readonly PIC pic = new PIC();
        public readonly PIT pit;
        public readonly RTC rtc;
        public readonly SMBus smbus;
        public readonly NV2A gpu;
        public readonly IDE ide;
        public readonly APU apu;
        public readonly AC97 ac97;
        public readonly OHCI usb0, usb1;
        public readonly NIC nic = new NIC();
        internal readonly RAM ram;
        public string LastError { get; private set; } = string.Empty;
        public HWController(RAM memory, CPU.CPU cpu)
        {
            instance = this;
            ram = memory;
            pci = new PCI(ram, pic);
            lpc = new LPC(pic);
            smbus = new SMBus(pic, lpc);
            gpu = new NV2A(ram, pci, pic, smbus);
            lpc.FieldCount = () => gpu.VBlankStartCount;
            Memory.TLB.DeviceWrite = ObserveDeviceWrite;
            pit = new PIT(pic);
            rtc = new RTC(pic);
            ide = new IDE(pic, ram, cpu, pci, smbus.smc);
            apu = new APU(ram, cpu, pic);
            ac97 = new AC97(ram, pci, pic);
            apu.Output = ac97;
            usb0 = new OHCI(cpu, pic, PCI_USB: 0);
            usb1 = new OHCI(cpu, pic, PCI_USB: 1);
        }
        public unsafe void Dispose()
        {
            pic.Bind(null);
            ide.Close();
            apu.gp.DisposeNative();
            apu.ep.DisposeNative();
            if (ReferenceEquals(instance, this)) { instance = null!; Memory.TLB.DeviceWrite = null; }
        }
        public const int ResetRequested = 1, PowerCycleRequested = 2, PowerOffRequested = 3, BootFailed = -96;
        public void Reset(bool cold = true) { LastError = string.Empty; pic.Reset(); pci.Reset(); lpc.Reset(); pit.Reset(); rtc.Reset(); smbus.Revision = pci.Revision; smbus.Reset(cold); gpu.Reset(); ide.Reset(cold); apu.Reset(); ac97.Reset(); usb0.Reset(pci.Revision); usb1.Reset(pci.Revision); nic.Reset(); }
        public int HW_Read(uint address, int width, out uint value) => HW_Read(this, address, width, out value);

        internal static int HW_Read(HWController hw, uint address, int width, out uint value)
        {
            value = 0;
            switch (address - hw.pci.GPUBase)
            {
                case < NV2A.MMIO_SIZE when (hw.pci.GPUCommand & 2) != 0:
                    if (hw.gpu.Read(address - hw.pci.GPUBase, width, out value) == 0) return 0;
                    break;
            }
            if (hw.pci.APUBase != 0 && (hw.pci.APUCommand & 2) != 0 && address - hw.pci.APUBase < APU.MMIO_SIZE)
            {
                if (hw.apu.Read(address - hw.pci.APUBase, width, out value) == 0) return 0;
                if (hw.apu.LastError.Length != 0) { hw.LastError = hw.apu.LastError; return -2; }
            }
            if (hw.pci.AC97Base != 0 && (hw.pci.AC97Command & 2) != 0 && address - hw.pci.AC97Base < AC97.MMIO_SIZE)
                if (hw.ac97.Read(address - hw.pci.AC97Base, width, out value) == 0) return 0;
            if (hw.pci.USB0Base != 0 && (hw.pci.USB0Command & 2) != 0 && address - hw.pci.USB0Base < OHCI.MMIO_SIZE)
                if (hw.usb0.Read(address - hw.pci.USB0Base, width, out value) == 0) return 0;
            if (hw.pci.USB1Base != 0 && (hw.pci.USB1Command & 2) != 0 && address - hw.pci.USB1Base < OHCI.MMIO_SIZE)
                if (hw.usb1.Read(address - hw.pci.USB1Base, width, out value) == 0) return 0;
            if (hw.pci.NICBase != 0 && (hw.pci.NICCommand & 2) != 0 && address - hw.pci.NICBase < NIC.MMIO_SIZE)
                if (hw.nic.Read(address - hw.pci.NICBase, width, out value) == 0) return 0;
            hw.LastError = $"Xbox {DeviceName(address)} MMIO read unavailable: {address:X8} width={width}."; return -2;
        }
        public int HW_Write(uint address, int width, uint value) => HW_Write(this, address, width, value);

        internal static int HW_Write(HWController hw, uint address, int width, uint value)
        {
            switch (address - hw.pci.GPUBase)
            {
                case < NV2A.MMIO_SIZE when (hw.pci.GPUCommand & 2) != 0:
                    if (hw.gpu.Write(address - hw.pci.GPUBase, width, value) == 0) return 0;
                    break;
            }
            if (hw.pci.APUBase != 0 && (hw.pci.APUCommand & 2) != 0 && address - hw.pci.APUBase < APU.MMIO_SIZE)
            {
                if (hw.apu.Write(address - hw.pci.APUBase, width, value) == 0) return 0;
                if (hw.apu.LastError.Length != 0) { hw.LastError = hw.apu.LastError; return -2; }
            }
            if (hw.pci.AC97Base != 0 && (hw.pci.AC97Command & 2) != 0 && address - hw.pci.AC97Base < AC97.MMIO_SIZE)
                if (hw.ac97.Write(address - hw.pci.AC97Base, width, value) == 0) return 0;
            if (hw.pci.USB0Base != 0 && (hw.pci.USB0Command & 2) != 0 && address - hw.pci.USB0Base < OHCI.MMIO_SIZE)
                if (hw.usb0.Write(address - hw.pci.USB0Base, width, value) == 0) return 0;
            if (hw.pci.USB1Base != 0 && (hw.pci.USB1Command & 2) != 0 && address - hw.pci.USB1Base < OHCI.MMIO_SIZE)
                if (hw.usb1.Write(address - hw.pci.USB1Base, width, value) == 0) return 0;
            if (hw.pci.NICBase != 0 && (hw.pci.NICCommand & 2) != 0 && address - hw.pci.NICBase < NIC.MMIO_SIZE)
                if (hw.nic.Write(address - hw.pci.NICBase, width, value) == 0) return 0;
            hw.LastError = $"Xbox {DeviceName(address)} MMIO write unavailable: {address:X8} width={width} value={value:X8}."; return -2;
        }
        private static string DeviceName(uint address) => address switch
        {
            >= 0xFD000000 and < 0xFE000000 => "NV2A",
            >= 0xFE800000 and < 0xFE880000 => "MCPX APU",
            >= 0xFEC00000 and < 0xFEC01000 => "AC97",
            >= 0xFED00000 and < 0xFED01000 => "USB0",
            >= 0xFED08000 and < 0xFED09000 => "USB1",
            >= 0xFEF00000 and < 0xFEF00400 => "NIC",
            _ => "unmapped"
        };
        public int IO_Read(ushort port, int width, out uint value) => IO_Read(this, port, width, out value);

        internal static int IO_Read(HWController hw, ushort port, int width, out uint value)
        {
            value = 0;
            switch (port)
            {
                // Retail hardware has no LPC47M157 debug board on these ports.
                case 0x002E or 0x002F or 0x0060 or 0x0064 or (>= 0x03F8 and <= 0x03FF) when width == 8: value = 0xFF; return 0;
                case 0x20 or 0x21 or 0xA0 or 0xA1 or 0x4D0 or 0x4D1: if (hw.pic.Read(port, width, out value) == 0) return 0; break;
                case >= 0x40 and <= 0x43 or 0x61: if (hw.pit.Read(port, width, out value) == 0) return 0; break;
                case >= 0x70 and <= 0x73: if (hw.rtc.Read(port, width, out value) == 0) return 0; break;
                case >= 0x1F0 and <= 0x1F7 or 0x3F6 or 0x3F7:
                    if (hw.ide.Read(port, width, out value) == 0) return 0;
                    break;
                case >= 0x170 and <= 0x177 or 0x376 or 0x377:
                    value = width == 32 ? uint.MaxValue : width == 16 ? 0xFFFFu : 0xFFu; return 0; // absent secondary channel
                case ushort p when (hw.pci.AC97Command & 1) != 0 && hw.pci.AC97CodecBase != 0 && (uint)p - hw.pci.AC97CodecBase < 0x100:
                    if (hw.ac97.Read((uint)p - hw.pci.AC97CodecBase, width, out value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.AC97Command & 1) != 0 && hw.pci.AC97BusBase != 0 && (uint)p - hw.pci.AC97BusBase < 0x80:
                    if (hw.ac97.Read(0x100 + (uint)p - hw.pci.AC97BusBase, width, out value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.IDECommand & 1) != 0 && hw.pci.IDEBase != 0 && (uint)p - hw.pci.IDEBase < 16:
                    if (hw.ide.DMARead((uint)p - hw.pci.IDEBase, width, out value) == 0) return 0;
                    break;
                case >= 0xCF8 and <= 0xCFF:
                    if (hw.pci.Read(port, width, out value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.LPCCommand & 1) != 0 && hw.pci.LPCBase != 0 && (uint)p - hw.pci.LPCBase < 0x100:
                    if (hw.lpc.Read((uint)p - hw.pci.LPCBase, width, out value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.SMBCommand & 1) != 0 && hw.pci.SMBBase != 0 && (uint)p - hw.pci.SMBBase < 0x10:
                    if (hw.smbus.Read((uint)p - hw.pci.SMBBase, width, out value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.SMBCommand & 1) != 0 && hw.pci.SMBAuxBase != 0 && (uint)p - hw.pci.SMBAuxBase == 0 && width == 8:
                    value = hw.smbus.AuxControl; return 0;
            }
            hw.LastError = $"Xbox I/O read unavailable: {port:X4} width={width}. PCI={hw.pci.Address:X8}."; return -2;
        }
        public int IO_Write(ushort port, int width, uint value) => IO_Write(this, port, width, value);

        internal static int IO_Write(HWController hw, ushort port, int width, uint value)
        {
            switch (port)
            {
                // No device is attached to the retail Super I/O configuration ports.
                case 0x002E or 0x002F or 0x0060 or 0x0064 or (>= 0x03F8 and <= 0x03FF) when width == 8: return 0;
                case 0x20 or 0x21 or 0xA0 or 0xA1 or 0x4D0 or 0x4D1: if (hw.pic.Write(port, width, value) == 0) return 0; break;
                case >= 0x40 and <= 0x43 or 0x61: if (hw.pit.Write(port, width, value) == 0) return 0; break;
                case >= 0x70 and <= 0x73: if (hw.rtc.Write(port, width, value) == 0) return 0; break;
                case >= 0x1F0 and <= 0x1F7 or 0x3F6 or 0x3F7:
                    if (hw.ide.Write(port, width, value) == 0) return 0;
                    break;
                case >= 0x170 and <= 0x177 or 0x376 or 0x377: return 0; // absent secondary channel
                case ushort p when (hw.pci.AC97Command & 1) != 0 && hw.pci.AC97CodecBase != 0 && (uint)p - hw.pci.AC97CodecBase < 0x100:
                    if (hw.ac97.Write((uint)p - hw.pci.AC97CodecBase, width, value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.AC97Command & 1) != 0 && hw.pci.AC97BusBase != 0 && (uint)p - hw.pci.AC97BusBase < 0x80:
                    if (hw.ac97.Write(0x100 + (uint)p - hw.pci.AC97BusBase, width, value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.IDECommand & 1) != 0 && hw.pci.IDEBase != 0 && (uint)p - hw.pci.IDEBase < 16:
                    if (hw.ide.DMAWrite((uint)p - hw.pci.IDEBase, width, value) == 0) return 0;
                    break;
                // FERR is not asserted by the current CPU; MCPX ignores this write when inactive.
                case 0xF0 when width == 8: return 0;
                case >= 0xCF8 and <= 0xCFF:
                    if (hw.pci.Write(port, width, value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.LPCCommand & 1) != 0 && hw.pci.LPCBase != 0 && (uint)p - hw.pci.LPCBase < 0x100:
                    if (hw.lpc.Write((uint)p - hw.pci.LPCBase, width, value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.SMBCommand & 1) != 0 && hw.pci.SMBBase != 0 && (uint)p - hw.pci.SMBBase < 0x10:
                    if (hw.smbus.Write((uint)p - hw.pci.SMBBase, width, value) == 0) return 0;
                    break;
                case ushort p when (hw.pci.SMBCommand & 1) != 0 && hw.pci.SMBAuxBase != 0 && (uint)p - hw.pci.SMBAuxBase == 0 && width == 8:
                    hw.smbus.AuxControl = (byte)value; return 0;
            }
            hw.LastError = $"Xbox I/O write unavailable: {port:X4} width={width} value={value:X8}. PCI={hw.pci.Address:X8}."; return -2;
        }
    }
}
