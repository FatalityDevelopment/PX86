using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class SMBus
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.WriteValue(w, status);
        StateData.WriteValue(w, control);
        StateData.WriteValue(w, address);
        StateData.WriteValue(w, command);
        StateData.WriteValue(w, data);
        StateData.WriteValue(w, remaining);
        StateData.WriteValue(w, activeAddress);
        StateData.WriteValue(w, activeCommand);
        StateData.WriteValue(w, activeControl);
        StateData.WriteValue(w, activeData);
        StateData.WriteValue(w, AuxControl);
        StateData.WriteValue(w, CompletedTransfers);
        StateData.WriteValue(w, FailedTransfers);
        StateData.WriteValue(w, LastAddress);
        StateData.WriteValue(w, LastCommand);
        StateData.WriteValue(w, LastStatus);
        StateData.WriteValue(w, LastData);
        StateData.WriteValue(w, Revision);
        StateData.Write(w, encoder);
        StateData.WriteValue(w, EncoderClockRevision);
        StateData.Write(w, EEPROM);
        StateData.WriteValue(w, EEPROMReady);
        StateData.WriteValue(w, EEPROMDirty);
        StateData.WriteValue(w, EEPROMWrites);
        smc.SaveState(w);
    }

    internal void LoadState(BinaryReader r)
    {
        status = StateData.ReadValue<byte>(r);
        control = StateData.ReadValue<byte>(r);
        address = StateData.ReadValue<byte>(r);
        command = StateData.ReadValue<byte>(r);
        data = StateData.ReadValue<ushort>(r);
        remaining = StateData.ReadValue<int>(r);
        activeAddress = StateData.ReadValue<byte>(r);
        activeCommand = StateData.ReadValue<byte>(r);
        activeControl = StateData.ReadValue<byte>(r);
        activeData = StateData.ReadValue<ushort>(r);
        AuxControl = StateData.ReadValue<byte>(r);
        CompletedTransfers = StateData.ReadValue<uint>(r);
        FailedTransfers = StateData.ReadValue<uint>(r);
        LastAddress = StateData.ReadValue<byte>(r);
        LastCommand = StateData.ReadValue<byte>(r);
        LastStatus = StateData.ReadValue<byte>(r);
        LastData = StateData.ReadValue<ushort>(r);
        Revision = StateData.ReadValue<byte>(r);
        StateData.Read(r, encoder);
        EncoderClockRevision = StateData.ReadValue<uint>(r);
        StateData.Read(r, EEPROM);
        EEPROMReady = StateData.ReadValue<bool>(r);
        EEPROMDirty = StateData.ReadValue<bool>(r);
        EEPROMWrites = StateData.ReadValue<uint>(r);
        smc.LoadState(r);
        EEPROMDirty = true;
    }
}
