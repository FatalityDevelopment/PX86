using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

internal sealed partial class USBDevice
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.Write(w, ports);
        StateData.Write(w, resets);
        StateData.Write(w, data);
        StateData.Write(w, report);
        StateData.Write(w, previousReport);
        StateData.WriteValue(w, dataLength);
        StateData.WriteValue(w, dataOffset);
        StateData.WriteValue(w, expectedOut);
        StateData.WriteValue(w, pendingAddress);
        StateData.WriteValue(w, pendingConfiguration);
        StateData.WriteValue(w, inRequest);
        StateData.WriteValue(w, controlActive);
        StateData.WriteValue(w, previousValid);
        StateData.WriteValue(w, remoteWake);
        StateData.WriteValue(w, endpointHalt);
        StateData.WriteValue(w, Address);
        StateData.WriteValue(w, Configured);
        StateData.WriteValue(w, LeftMotor);
        StateData.WriteValue(w, RightMotor);
        StateData.WriteValue(w, InputReports);
        StateData.WriteValue(w, controlReports);
        StateData.WriteValue(w, lastSetup);
        StateData.WriteValue(w, lastSetupResult);
    }

    internal void LoadState(BinaryReader r)
    {
        StateData.Read(r, ports);
        StateData.Read(r, resets);
        StateData.Read(r, data);
        StateData.Read(r, report);
        StateData.Read(r, previousReport);
        dataLength = StateData.ReadValue<int>(r);
        dataOffset = StateData.ReadValue<int>(r);
        expectedOut = StateData.ReadValue<int>(r);
        pendingAddress = StateData.ReadValue<int>(r);
        pendingConfiguration = StateData.ReadValue<int>(r);
        inRequest = StateData.ReadValue<bool>(r);
        controlActive = StateData.ReadValue<bool>(r);
        previousValid = StateData.ReadValue<bool>(r);
        remoteWake = StateData.ReadValue<bool>(r);
        endpointHalt = StateData.ReadValue<byte>(r);
        Address = StateData.ReadValue<int>(r);
        Configured = StateData.ReadValue<int>(r);
        LeftMotor = StateData.ReadValue<ushort>(r);
        RightMotor = StateData.ReadValue<ushort>(r);
        InputReports = StateData.ReadValue<long>(r);
        controlReports = StateData.ReadValue<long>(r);
        lastSetup = StateData.ReadValue<ulong>(r);
        lastSetupResult = StateData.ReadValue<int>(r);
    }
}
