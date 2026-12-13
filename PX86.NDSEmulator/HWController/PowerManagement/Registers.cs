namespace PX86.NDSEmulator.HWController
{
    public sealed partial class PowerManagement
    {
        public byte Control { get; private set; }
        public byte BatteryStatus { get; private set; }
        public byte MicrophoneControl { get; private set; }
        public byte MicrophoneGain { get; private set; }
        public byte Backlight { get; private set; }
        public bool ExternalPower { get; set; }
        private bool lite;
        private byte command;
        private bool commandReceived;

        public void Reset(bool lite)
        {
            this.lite = lite;
            Control = 0x0D;
            BatteryStatus = 0;
            MicrophoneControl = 0;
            MicrophoneGain = 0;
            Backlight = 0x40;
            Deselect();
        }

        public void Deselect()
        {
            command = 0;
            commandReceived = false;
        }
    }
}
