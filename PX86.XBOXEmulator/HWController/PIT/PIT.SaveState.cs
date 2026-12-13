using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class PIT
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.Write(w, counters);
        StateData.WriteValue(w, remainder);
        StateData.WriteValue(w, port61);
    }

    internal void LoadState(BinaryReader r)
    {
        StateData.Read(r, counters);
        remainder = StateData.ReadValue<ulong>(r);
        port61 = StateData.ReadValue<byte>(r);
    }
}
