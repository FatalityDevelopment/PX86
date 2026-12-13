using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed unsafe partial class OHCI
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.Write(w, ports);
        StateData.Write(w, rootResets);
        StateData.WriteValue(w, revision);
        StateData.WriteValue(w, doneDelay);
        StateData.WriteValue(w, CompletedTransfers);
        StateData.WriteValue(w, FailedTransfers);
        StateData.WriteValue(w, failedEd);
        StateData.WriteValue(w, failedTd);
        StateData.WriteValue(w, failedEdFlags);
        StateData.WriteValue(w, failedTdFlags);
        StateData.WriteValue(w, failedCbp);
        StateData.WriteValue(w, failedEnd);
        StateData.WriteValue(w, failedCondition);
        StateData.WriteValue(w, failedSetup);
        StateData.WriteValue(w, failedSetupValid);
        StateData.WriteValue(w, control);
        StateData.WriteValue(w, command);
        StateData.WriteValue(w, interrupts);
        StateData.WriteValue(w, enabled);
        StateData.WriteValue(w, hcca);
        StateData.WriteValue(w, periodicCurrent);
        StateData.WriteValue(w, controlHead);
        StateData.WriteValue(w, controlCurrent);
        StateData.WriteValue(w, bulkHead);
        StateData.WriteValue(w, bulkCurrent);
        StateData.WriteValue(w, doneHead);
        StateData.WriteValue(w, interval);
        StateData.WriteValue(w, remainingToggle);
        StateData.WriteValue(w, periodicStart);
        StateData.WriteValue(w, lowSpeed);
        StateData.WriteValue(w, descriptorA);
        StateData.WriteValue(w, descriptorB);
        StateData.WriteValue(w, hubStatus);
        StateData.WriteValue(w, frame);
        StateData.WriteValue(w, phase);
        daughterboard?.SaveState(w);
        controllerHub?.SaveState(w);
        controller?.SaveState(w);
    }

    internal void LoadState(BinaryReader r)
    {
        Reset(revision);
        StateData.Read(r, ports);
        StateData.Read(r, rootResets);
        revision = StateData.ReadValue<byte>(r);
        doneDelay = StateData.ReadValue<int>(r);
        CompletedTransfers = StateData.ReadValue<long>(r);
        FailedTransfers = StateData.ReadValue<long>(r);
        failedEd = StateData.ReadValue<uint>(r);
        failedTd = StateData.ReadValue<uint>(r);
        failedEdFlags = StateData.ReadValue<uint>(r);
        failedTdFlags = StateData.ReadValue<uint>(r);
        failedCbp = StateData.ReadValue<uint>(r);
        failedEnd = StateData.ReadValue<uint>(r);
        failedCondition = StateData.ReadValue<int>(r);
        failedSetup = StateData.ReadValue<ulong>(r);
        failedSetupValid = StateData.ReadValue<bool>(r);
        control = StateData.ReadValue<uint>(r);
        command = StateData.ReadValue<uint>(r);
        interrupts = StateData.ReadValue<uint>(r);
        enabled = StateData.ReadValue<uint>(r);
        hcca = StateData.ReadValue<uint>(r);
        periodicCurrent = StateData.ReadValue<uint>(r);
        controlHead = StateData.ReadValue<uint>(r);
        controlCurrent = StateData.ReadValue<uint>(r);
        bulkHead = StateData.ReadValue<uint>(r);
        bulkCurrent = StateData.ReadValue<uint>(r);
        doneHead = StateData.ReadValue<uint>(r);
        interval = StateData.ReadValue<uint>(r);
        remainingToggle = StateData.ReadValue<uint>(r);
        periodicStart = StateData.ReadValue<uint>(r);
        lowSpeed = StateData.ReadValue<uint>(r);
        descriptorA = StateData.ReadValue<uint>(r);
        descriptorB = StateData.ReadValue<uint>(r);
        hubStatus = StateData.ReadValue<uint>(r);
        frame = StateData.ReadValue<ushort>(r);
        phase = StateData.ReadValue<ulong>(r);
        daughterboard?.LoadState(r);
        controllerHub?.LoadState(r);
        controller?.LoadState(r);
        keyboard.InputLost();
        LastError = string.Empty;
    }
}
