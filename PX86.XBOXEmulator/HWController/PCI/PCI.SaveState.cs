using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class PCI
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.WriteValue(w, Address);
        StateData.WriteValue(w, Revision);
        StateData.Write(w, config);
        StateData.WriteValue(w, ROMDisabled);
        StateData.WriteValue(w, GPUBase);
        StateData.WriteValue(w, LPCBase);
        StateData.WriteValue(w, SMBBase);
        StateData.WriteValue(w, SMBAuxBase);
        StateData.WriteValue(w, GPUCommand);
        StateData.WriteValue(w, LPCCommand);
        StateData.WriteValue(w, SMBCommand);
        StateData.WriteValue(w, IDEBase);
        StateData.WriteValue(w, USB0Base);
        StateData.WriteValue(w, USB1Base);
        StateData.WriteValue(w, NICBase);
        StateData.WriteValue(w, APUBase);
        StateData.WriteValue(w, AC97Base);
        StateData.WriteValue(w, AC97CodecBase);
        StateData.WriteValue(w, AC97BusBase);
    }

    internal void LoadState(BinaryReader r)
    {
        Address = StateData.ReadValue<uint>(r);
        Revision = StateData.ReadValue<byte>(r);
        StateData.Read(r, config);
        ROMDisabled = StateData.ReadValue<bool>(r);
        GPUBase = StateData.ReadValue<uint>(r);
        LPCBase = StateData.ReadValue<uint>(r);
        SMBBase = StateData.ReadValue<uint>(r);
        SMBAuxBase = StateData.ReadValue<uint>(r);
        GPUCommand = StateData.ReadValue<uint>(r);
        LPCCommand = StateData.ReadValue<uint>(r);
        SMBCommand = StateData.ReadValue<uint>(r);
        IDEBase = StateData.ReadValue<uint>(r);
        USB0Base = StateData.ReadValue<uint>(r);
        USB1Base = StateData.ReadValue<uint>(r);
        NICBase = StateData.ReadValue<uint>(r);
        APUBase = StateData.ReadValue<uint>(r);
        AC97Base = StateData.ReadValue<uint>(r);
        AC97CodecBase = StateData.ReadValue<uint>(r);
        AC97BusBase = StateData.ReadValue<uint>(r);
    }
}
