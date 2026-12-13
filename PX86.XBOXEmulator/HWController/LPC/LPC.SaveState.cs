using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class LPC
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.WriteValue(w, pmStatus);
        StateData.WriteValue(w, pmEnable);
        StateData.WriteValue(w, pmControl);
        StateData.WriteValue(w, gpeStatus);
        StateData.WriteValue(w, gpeEnable);
        StateData.WriteValue(w, reg26);
        StateData.WriteValue(w, reg49);
        StateData.WriteValue(w, globalSticky);
        StateData.WriteValue(w, globalEnable);
        StateData.WriteValue(w, globalControl);
        StateData.WriteValue(w, smiCommand);
        StateData.Write(w, gpio);
        StateData.WriteValue(w, remainder);
        StateData.WriteValue(w, timer);
    }

    internal void LoadState(BinaryReader r)
    {
        pmStatus = StateData.ReadValue<ushort>(r);
        pmEnable = StateData.ReadValue<ushort>(r);
        pmControl = StateData.ReadValue<ushort>(r);
        gpeStatus = StateData.ReadValue<ushort>(r);
        gpeEnable = StateData.ReadValue<ushort>(r);
        reg26 = StateData.ReadValue<ushort>(r);
        reg49 = StateData.ReadValue<byte>(r);
        globalSticky = StateData.ReadValue<ushort>(r);
        globalEnable = StateData.ReadValue<ushort>(r);
        globalControl = StateData.ReadValue<ushort>(r);
        smiCommand = StateData.ReadValue<byte>(r);
        StateData.Read(r, gpio);
        remainder = StateData.ReadValue<ulong>(r);
        timer = StateData.ReadValue<uint>(r);
    }
}
