using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class PowerManagement
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Control);
            w.Write(BatteryStatus);
            w.Write(MicrophoneControl);
            w.Write(MicrophoneGain);
            w.Write(Backlight);
            w.Write(command);
            w.Write(ExternalPower);
            w.Write(lite);
            w.Write(commandReceived);
        }
        internal void ReadState(BinaryReader r)
        {
            Control = r.ReadByte();
            BatteryStatus = r.ReadByte();
            MicrophoneControl = r.ReadByte();
            MicrophoneGain = r.ReadByte();
            Backlight = r.ReadByte();
            command = r.ReadByte();
            ExternalPower = r.ReadBoolean();
            lite = r.ReadBoolean();
            commandReceived = r.ReadBoolean();
        }
    }
}
