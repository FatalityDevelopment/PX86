namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPI
    {
        private readonly CPUIO cpuio;
        private readonly Firmware firmware;
        public readonly Touchscreen touchscreen = new();
        public ushort Control;
        public byte Data;
        private byte pendingData;
        private int cyclesRemaining;
        private int selectedDevice = -1;
        public readonly PowerManagement powerManagement = new();

        public SPI(CPUIO cpuio, Firmware firmware)
        {
            this.cpuio = cpuio;
            this.firmware = firmware;
        }

        public void Reset()
        {
            Control = 0;
            Data = pendingData = 0;
            cyclesRemaining = 0;
            selectedDevice = -1;
            powerManagement.Reset(firmware.IsLite);
            touchscreen.IsLite = firmware.IsLite;
            firmware.Reset();
            touchscreen.Deselect();
            touchscreen.ResetCalibration(firmware.Data);
            touchscreen.PenIRQEnabled = true;
        }
    }
}
