namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPI
    {
        public void WriteControl(ushort value)
        {
            if ((value & 0x8000) == 0 || ((value ^ Control) & 0x0300) != 0)
            {
                selectedDevice = -1;
                firmware.Deselect();
                touchscreen.Deselect();
                powerManagement.Deselect();
                cyclesRemaining = 0;
                Control = 0;
            }
            Control = (ushort)((value & 0xCF03) | (Control & 0x80));
        }

        public int Transfer(byte value)
        {
            if ((Control & 0x8000) == 0 || (Control & 0x80) != 0) return 0;
            if ((Control & 0x400) != 0) return -2;
            int device = (Control >> 8) & 3;
            if (selectedDevice != device)
            {
                firmware.Deselect();
                touchscreen.Deselect();
                powerManagement.Deselect();
                selectedDevice = device;
            }
            switch (device)
            {
                case 0:
                    pendingData = powerManagement.Transfer(value);
                    break;
                case 1:
                    if (firmware.Transfer(value, out pendingData) < 0) return -2;
                    break;
                case 2: pendingData = touchscreen.Transfer(value); break;
                default: return -2;
            }
            cyclesRemaining = 64 << (Control & 3);
            Control |= 0x80;
            return 0;
        }

        public void Advance(int cycles)
        {
            firmware.Advance(cycles);
            if (cyclesRemaining == 0) return;
            cyclesRemaining -= cycles;
            if (cyclesRemaining > 0) return;
            cyclesRemaining = 0;
            Data = pendingData;
            Control &= 0xFF7F;
            if ((Control & 0x4000) != 0) cpuio.Request(23);
            if ((Control & 0x800) == 0)
            {
                firmware.Deselect();
                touchscreen.Deselect();
                selectedDevice = -1;
                powerManagement.Deselect();
            }
        }
    }
}
