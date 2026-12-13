using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class NIC
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.WriteValue(w, miiControl);
        StateData.WriteValue(w, miiData);
        StateData.WriteValue(w, miiStatus);
        StateData.Write(w, mac);
        StateData.WriteValue(w, phyControl);
        StateData.WriteValue(w, phyAdvertisement);
    }

    internal void LoadState(BinaryReader r)
    {
        miiControl = StateData.ReadValue<uint>(r);
        miiData = StateData.ReadValue<uint>(r);
        miiStatus = StateData.ReadValue<uint>(r);
        StateData.Read(r, mac);
        phyControl = StateData.ReadValue<ushort>(r);
        phyAdvertisement = StateData.ReadValue<ushort>(r);
    }
}
