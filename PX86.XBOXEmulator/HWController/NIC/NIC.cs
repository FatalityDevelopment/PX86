namespace PX86.XBOXEmulator.HWController
{
    // MCPX Ethernet MAC and MDIO management with a disconnected 10/100 PHY.
    // No cable means neither RX nor TX can start packet DMA. Configuration,
    // descriptor reset, and management access are available independently.
    // The documented register offsets follow the nForce/forcedeth register map;
    // unrecognized offsets still report hardware unavailable.
    public sealed partial class NIC
    {
        public const uint MMIO_SIZE = 0x400;
        private uint miiControl, miiData, miiStatus;
        // One fixed backing store for the recognized MAC register latches.
        private readonly uint[] mac = new uint[MMIO_SIZE / 4];
        private ushort phyControl = 0x3000, phyAdvertisement = 0x01E1;

        public void Reset()
        {
            Array.Clear(mac);
            mac[0x144 >> 2] = 8; // DMA idle
            miiControl = miiData = miiStatus = 0;
            phyControl = 0x3000;
            phyAdvertisement = 0x01E1;
        }

        public int Read(uint address, int width, out uint value)
        {
            value = 0;
            if (width is not (8 or 16 or 32) || address >= MMIO_SIZE ||
                (address & (uint)(width / 8 - 1)) != 0) return -2;
            uint reg = address & ~3u;
            switch (reg)
            {
                case 0x180: value = miiStatus; break;
                case 0x190: value = miiControl; break;
                case 0x194: value = miiData; break;
                // Interrupt status/mask, setup and polling interval.
                case 0x000: case 0x004: case 0x008: case 0x00C:
                // MAC mode, TX/RX control and status, filter, receive buffer size,
                // slot time, deferral parameters, MAC and multicast addresses/masks.
                case >= 0x080 and <= 0x0BC:
                // Descriptor ring bases/length, link speed, current and next
                // descriptor and buffer pointers, setup and DMA control.
                case 0x100: case 0x104: case 0x108: case 0x10C: case 0x110:
                case 0x11C: case 0x120: case 0x124: case 0x12C:
                case 0x130: case 0x134: case 0x138: case 0x13C: case 0x140: case 0x144:
                // MII mask, adapter control, serial clock divider, wake/power latches.
                case 0x184: case 0x188: case 0x18C:
                case 0x200: case 0x204: case 0x208: case 0x268: case 0x26C:
                    value = mac[reg >> 2]; break;
                default: return -2;
            }
            value = (value >> (int)((address & 3) * 8)) &
                (width == 32 ? uint.MaxValue : width == 16 ? 0xFFFFu : 0xFFu);
            return 0;
        }

        public int Write(uint address, int width, uint value)
        {
            if (width is not (8 or 16 or 32) || address >= MMIO_SIZE ||
                (address & (uint)(width / 8 - 1)) != 0) return -2;
            uint reg = address & ~3u;
            int shift = (int)((address & 3) * 8);
            uint mask = (width == 32 ? uint.MaxValue : width == 16 ? 0xFFFFu : 0xFFu) << shift;
            uint bits = (value << shift) & mask;
            uint data = (mac[reg >> 2] & ~mask) | bits;
            switch (reg)
            {
                case 0x000: // IRQ status is write-one-to-clear.
                    mac[0] &= ~bits;
                    return 0;
                case 0x088: case 0x098: // TX/RX status, BUSY is not writable.
                    mac[reg >> 2] &= ~(bits & ~1u);
                    return 0;
                case 0x004: case 0x008: case 0x00C:
                case 0x080: case 0x084: case 0x08C: case 0x090: case 0x094:
                case >= 0x09C and <= 0x0BC:
                case 0x100: case 0x104: case 0x108: case 0x10C: case 0x110:
                case 0x13C: case 0x140: case 0x184: case 0x18C:
                case 0x200: case 0x204: case 0x208:
                    mac[reg >> 2] = data;
                    return 0;
                case 0x11C: case 0x120: case 0x124: case 0x12C:
                case 0x134: case 0x138: case 0x268:
                    // Device-owned DMA cursors and capability register.
                    return 0;
                case 0x130: // DMA initialization ready is device-owned.
                    mac[reg >> 2] = (mac[reg >> 2] & 0x80000000u) | (data & 0x7FFFFFFFu);
                    return 0;
                case 0x144:
                    // RESET reloads both descriptor cursors. KICK is a command,
                    // not a latched status bit. The disconnected MAC cannot start
                    // TX/RX, so descriptors remain owned by the guest/device as
                    // programmed; no buffers, packet counters or IRQs are fabricated.
                    // Internal MAC/PHY loopback is not modeled.
                    if ((bits & 1) != 0 && ((mac[0x08C >> 2] & 0x10) != 0 || (phyControl & 0x4000) != 0)) return -2;
                    if ((bits & 0x10) != 0)
                    {
                        mac[0x11C >> 2] = mac[0x134 >> 2] = mac[0x100 >> 2];
                        mac[0x120 >> 2] = mac[0x138 >> 2] = mac[0x104 >> 2];
                        mac[0x124 >> 2] = mac[0x12C >> 2] = 0;
                        mac[0x130 >> 2] &= 0x7FFFFFFFu;
                    }
                    else if ((data & 0x10) == 0)
                    {
                        mac[0x130 >> 2] |= 0x80000000u;
                    }
                    if ((bits & 2) != 0) mac[0] = 0;
                    mac[reg >> 2] = (data & ~1u) | 8u;
                    return 0;
                case 0x180:
                    miiStatus &= ~(bits & 0xF);
                    return 0;
                case 0x188:
                    // LINKUP is supplied by the PHY, not by a driver write.
                    mac[reg >> 2] = data & ~4u;
                    return 0;
                case 0x194:
                    miiData = ((miiData & ~mask) | bits) & 0xFFFF;
                    return 0;
                case 0x190:
                    // MDIO command strobes use dword writes.
                    if (width != 32) return -2;
                    return WriteMDIO(value);
                case 0x26C:
                    // Only D0 operation is implemented; do not fake a low-power
                    // transition or a wake event.
                    if ((data & 3) != 0) return -2;
                    mac[reg >> 2] = data;
                    return 0;
                default: return -2;
            }
        }

        private int WriteMDIO(uint value)
        {
            // Software clears a stale in-use transaction with bit 15.
            // There is no pending serial transaction in this synchronous model.
            if (value == 0x8000) { miiControl &= ~0x8000u; return 0; }
            uint phy = (value >> 5) & 31;
            uint reg = value & 31;
            bool write = (value & 0x400) != 0;
            if (phy != 1)
            {
                // No other PHY answers management frames on this bus.
                if (!write) miiData = 0xFFFF;
                miiStatus |= 1;
            }
            else if (write)
            {
                switch (reg)
                {
                    case 0:
                        if ((miiData & 0x8000) != 0)
                        {
                            phyControl = 0x3000;
                            phyAdvertisement = 0x01E1;
                        }
                        else
                        {
                            // Reset/restart are self-clearing; no link can
                            // be negotiated with a disconnected cable.
                            phyControl = (ushort)(miiData & 0x7D80);
                        }
                        break;
                    case 4: phyAdvertisement = (ushort)(miiData & 0xBFFF); break;
                    case 1: case 2: case 3: case 5: case 6:
                    case 24: // reserved on ICS1893AF; no writable state
                        break;
                    default: return -2;
                }
            }
            else
            {
                switch (reg)
                {
                    case 0: miiData = phyControl; break;
                    case 1: miiData = 0x7809; break; // capabilities, no link/negotiation complete
                    case 2: miiData = 0x0015; break;
                    case 3: miiData = 0xF440; break;
                    case 4: miiData = phyAdvertisement; break;
                    case 5: case 6: miiData = 0; break; // no partner
                    case 24: miiData = 0; break; // reserved PHY register probed by retail kernel
                    default: return -2;
                }
            }
            // A management frame has completed, not an Ethernet packet.
            miiControl = value & 0x07FF;
            return 0;
        }
    }
}
