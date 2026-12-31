using PX86.N64Emulator;

namespace PX86.N64Emulator.Memory
{
    public sealed unsafe partial class Bus
    {
        public int ReadHardware(uint address, out uint value)
        {
            if (address < RAM.InstalledRDRAMSize)
            {
                value = (uint)rdram.ReadData(address, 32);
                return 0;
            }
            if (address >= RAM.InstalledRDRAMSize && address < 0x03F00000)
            {
                value = 0;
                return 0;
            }
            if (address >= 0x03F00000 && address < 0x04000000)
            {
                value = rdram.Read(address);
                return 0;
            }
            // Cartridge domain 1, address 1: the 64DD's registers and IPL ROM. With
            // no drive attached the PI bus floats with the address lines, as past
            // the end of a cartridge ROM; games probe here to find the drive.
            if (address >= 0x05000000 && address < 0x08000000)
            {
                // An absent 64DD has an open-bus status value. Cartridges
                // probe this register before deciding whether to use the drive.
                value = address == 0x05000508 ? 0xffffffff : (address & 0xffff) * 0x10001;
                return 0;
            }
            // Cartridge domain 1, address 2 beyond the largest mapped ROM, and address 3: open bus.
            if (address >= 0x14000000 && address < 0x1FC00000 || address >= 0x1FD00000 && address < 0x80000000)
            {
                value = (address & 0xffff) * 0x10001;
                return 0;
            }
            switch (address & 0xffff0000)
            {
                // RSP-visible registers: the RSP is brought up to the CPU first (RcpSync).
                // An SP_SEMAPHORE read also acquires it, so that read is exact.
                case 0x04040000:
                case 0x04080000:
                    RcpSync.Access(address == 0x0404001c);
                    value = sp.Read(address);
                    return 0;
                case 0x04100000:
                    RcpSync.Access(false);
                    value = dpc.Read(address);
                    return 0;
                case 0x04300000:
                    RcpSync.Access(false);
                    value = mi.Read(address);
                    return 0;
                case 0x04600000:
                    value = pi.Read(address);
                    return 0;
                case 0x04700000:
                    value = ri.Read(address);
                    return 0;
                case 0x04800000:
                    value = si.Read(address);
                    return 0;
                case 0x04400000:
                    value = vi.Read(address);
                    return 0;
                case 0x04500000:
                    value = ai.Read(address);
                    return 0;
                default:
                    value = 0;
                    return CPU.HardwareUnavailable;
            }
        }

        public int WriteHardware(uint address, uint value)
        {
            if (address < RAM.InstalledRDRAMSize)
            {
                rdram.WriteData(address, value, 32);
                return 0;
            }
            if (address >= RAM.InstalledRDRAMSize && address < 0x03F00000)
                return 0;
            if (address >= 0x03F00000 && address < 0x04000000)
            {
                rdram.Write(address, value);
                return 0;
            }
            // No 64DD attached: its registers take no writes.
            if (address >= 0x05000000 && address < 0x08000000)
                return 0;
            // Cartridge ROM space beyond the largest mapped ROM: read-only.
            if (address >= 0x14000000 && address < 0x1FC00000 || address >= 0x1FD00000 && address < 0x80000000)
                return 0;
            switch (address & 0xffff0000)
            {
                case 0x04040000:
                case 0x04080000:
                    RcpSync.Access(true);
                    sp.Write(address, value);
                    return 0;
                case 0x04100000:
                    RcpSync.Access(true);
                    dpc.Write(address, value);
                    return 0;
                case 0x04300000:
                    RcpSync.Access(true);
                    mi.Write(address, value);
                    return 0;
                case 0x04600000:
                    pi.Write(address, value);
                    return 0;
                case 0x04700000:
                    ri.Write(address, value);
                    return 0;
                case 0x04800000:
                    si.Write(address, value);
                    return 0;
                case 0x04400000:
                    vi.Write(address, value);
                    return 0;
                case 0x04500000:
                    ai.Write(address, value);
                    return 0;
                default:
                    return CPU.HardwareUnavailable;
            }
        }
    }
}
