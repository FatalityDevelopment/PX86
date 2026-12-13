using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class SMC
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.WriteValue(w, revision);
        StateData.WriteValue(w, revisionIndex);
        StateData.WriteValue(w, scratch);
        StateData.WriteValue(w, errorCode);
        StateData.WriteValue(w, ledMode);
        StateData.WriteValue(w, ledSequence);
        StateData.WriteValue(w, fanMode);
        StateData.WriteValue(w, fanSpeed);
        StateData.WriteValue(w, response0);
        StateData.WriteValue(w, expected0);
        StateData.WriteValue(w, expected1);
        StateData.WriteValue(w, interruptReason);
        StateData.WriteValue(w, trayState);
        StateData.WriteValue(w, interruptEnabled);
        StateData.WriteValue(w, ResetOnEject);
        StateData.WriteValue(w, mediaPresent);
        StateData.WriteValue(w, responseWritten);
        StateData.WriteValue(w, randomState);
        StateData.Write(w, challenge);
        StateData.WriteValue(w, watchdog);
        StateData.WriteValue(w, BootFailures);
        StateData.WriteValue(w, ChallengeReads);
        StateData.WriteValue(w, ResponseWrites);
        StateData.WriteValue(w, LastResponse0);
        StateData.WriteValue(w, LastResponse1);
        StateData.WriteValue(w, PowerRequest);
        StateData.WriteValue(w, BootCommand12);
        StateData.WriteValue(w, BootCommand13);
        StateData.WriteValue(w, WatchdogExpired);
        StateData.WriteValue(w, WatchdogPassed);
        StateData.WriteValue(w, ErrorWrites);
    }

    internal void LoadState(BinaryReader r)
    {
        revision = StateData.ReadValue<byte>(r);
        revisionIndex = StateData.ReadValue<byte>(r);
        scratch = StateData.ReadValue<byte>(r);
        errorCode = StateData.ReadValue<byte>(r);
        ledMode = StateData.ReadValue<byte>(r);
        ledSequence = StateData.ReadValue<byte>(r);
        fanMode = StateData.ReadValue<byte>(r);
        fanSpeed = StateData.ReadValue<byte>(r);
        response0 = StateData.ReadValue<byte>(r);
        expected0 = StateData.ReadValue<byte>(r);
        expected1 = StateData.ReadValue<byte>(r);
        interruptReason = StateData.ReadValue<byte>(r);
        trayState = StateData.ReadValue<byte>(r);
        interruptEnabled = StateData.ReadValue<bool>(r);
        ResetOnEject = StateData.ReadValue<bool>(r);
        mediaPresent = StateData.ReadValue<bool>(r);
        responseWritten = StateData.ReadValue<bool>(r);
        randomState = StateData.ReadValue<uint>(r);
        StateData.Read(r, challenge);
        watchdog = StateData.ReadValue<int>(r);
        BootFailures = StateData.ReadValue<int>(r);
        ChallengeReads = StateData.ReadValue<byte>(r);
        ResponseWrites = StateData.ReadValue<byte>(r);
        LastResponse0 = StateData.ReadValue<byte>(r);
        LastResponse1 = StateData.ReadValue<byte>(r);
        PowerRequest = StateData.ReadValue<byte>(r);
        BootCommand12 = StateData.ReadValue<byte>(r);
        BootCommand13 = StateData.ReadValue<byte>(r);
        WatchdogExpired = StateData.ReadValue<bool>(r);
        WatchdogPassed = StateData.ReadValue<bool>(r);
        ErrorWrites = StateData.ReadValue<uint>(r);
    }
}
