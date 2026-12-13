namespace PX86.NDSEmulator.HWController
{
    public sealed partial class PowerManagement
    {
        public byte Transfer(byte value)
        {
            if (!commandReceived)
            {
                command = value;
                commandReceived = true;
                return 0;
            }

            // Original DS mirrors 0-3, DS Lite mirrors 0-7 (5-7 alias 4).
            int register = command & (lite ? 7 : 3);
            if (register > 4) register = 4;
            if ((command & 0x80) != 0)
            {
                return register switch
                {
                    0 => Control,
                    1 => BatteryStatus,
                    2 => MicrophoneControl,
                    3 => MicrophoneGain,
                    4 => (byte)((Backlight & 0x47) | (ExternalPower ? 8 : 0) |
                        (ExternalPower && (Backlight & 4) != 0 ? 3 : 0)),
                    _ => 0
                };
            }

            switch (register)
            {
                case 0:
                    Control = (byte)(value & (lite ? 0x7D : 0x7F));
                    break;
                case 1: // Battery status is read-only.
                    break;
                case 2:
                    MicrophoneControl = (byte)(value & 1);
                    break;
                case 3:
                    MicrophoneGain = (byte)(value & 3);
                    break;
                case 4:
                    Backlight = (byte)(0x40 | (value & 7));
                    break;
            }
            return 0;
        }
    }
}
