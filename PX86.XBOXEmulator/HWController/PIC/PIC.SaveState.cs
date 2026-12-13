using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed unsafe partial class PIC
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.WriteValue(w, Master);
        StateData.WriteValue(w, Slave);
        StateData.WriteValue(w, legacyPins);
        StateData.WriteValue(w, routedPins);
        StateData.Write(w, routes);
        StateData.Write(w, sources);
        StateData.WriteValue(w, assertedSources);
    }

    internal void LoadState(BinaryReader r)
    {
        Master = StateData.ReadValue<Controller>(r);
        Slave = StateData.ReadValue<Controller>(r);
        legacyPins = StateData.ReadValue<ushort>(r);
        routedPins = StateData.ReadValue<ushort>(r);
        StateData.Read(r, routes);
        StateData.Read(r, sources);
        assertedSources = StateData.ReadValue<byte>(r);
    }
}
