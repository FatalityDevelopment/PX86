using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class APU
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.Write(w, registers);
        StateData.WriteValue(w, interruptStatus);
        StateData.WriteValue(w, framePhase);
        StateData.WriteValue(w, sampleCount);
        StateData.Write(w, methods);
        StateData.Write(w, parameters);
        StateData.WriteValue(w, head);
        StateData.WriteValue(w, queued);
        StateData.WriteValue(w, decodedMethod);
        StateData.WriteValue(w, decodedParameter);
        StateData.WriteValue(w, inSGE);
        StateData.WriteValue(w, outSGE);
        StateData.WriteValue(w, sslPage);
        StateData.WriteValue(w, hrtfEntry);
        StateData.Write(w, submixHeadroom);
        StateData.Write(w, hrtf);
        StateData.Write(w, outBase);
        StateData.Write(w, outLength);
        StateData.Write(w, sslA);
        StateData.Write(w, sslB);
        StateData.Write(w, voiceLocked);
        StateData.WriteValue(w, hrtfHeadroom);
        StateData.WriteValue(w, hrtfSubmix);
        StateData.Write(w, tracking);
        StateData.WriteValue(w, notifyContext);
        StateData.WriteValue(w, sslContext);
        StateData.WriteValue(w, notifyControl);
        StateData.Write(w, streamIndex);
        StateData.Write(w, pitchPhase);
        StateData.Write(w, streamSegment);
        StateData.Write(w, filterI1);
        StateData.Write(w, filterI2);
        StateData.Write(w, hrtfHistory);
        StateData.Write(w, hrtfTaps);
        StateData.Write(w, hrtfDelay);
        StateData.Write(w, hrtfPosition);
        StateData.Write(w, hrtfRevision);
        StateData.Write(w, hrtfVoiceRevision);
        StateData.Write(w, hrtfVoiceHandle);
        StateData.Write(w, dspDMA);
        StateData.WriteValue(w, epFrame);
        w.Write(epFramePending);
        gp.SaveState(w);
        ep.SaveState(w);
        for (int i = 0; i < 2; i++) for (int j = 0; j < 6; j++) w.Write(dspControl[i,j]);
    }

    internal void LoadState(BinaryReader r, int version = 3)
    {
        StateData.Read(r, registers);
        interruptStatus = StateData.ReadValue<uint>(r);
        framePhase = StateData.ReadValue<ulong>(r);
        sampleCount = StateData.ReadValue<uint>(r);
        StateData.Read(r, methods);
        StateData.Read(r, parameters);
        head = StateData.ReadValue<int>(r);
        queued = StateData.ReadValue<int>(r);
        decodedMethod = StateData.ReadValue<uint>(r);
        decodedParameter = StateData.ReadValue<uint>(r);
        inSGE = StateData.ReadValue<uint>(r);
        outSGE = StateData.ReadValue<uint>(r);
        sslPage = StateData.ReadValue<uint>(r);
        hrtfEntry = StateData.ReadValue<uint>(r);
        StateData.Read(r, submixHeadroom);
        StateData.Read(r, hrtf);
        StateData.Read(r, outBase);
        StateData.Read(r, outLength);
        StateData.Read(r, sslA);
        StateData.Read(r, sslB);
        StateData.Read(r, voiceLocked);
        hrtfHeadroom = StateData.ReadValue<uint>(r);
        hrtfSubmix = StateData.ReadValue<uint>(r);
        StateData.Read(r, tracking);
        notifyContext = StateData.ReadValue<uint>(r);
        sslContext = StateData.ReadValue<uint>(r);
        notifyControl = StateData.ReadValue<uint>(r);
        StateData.Read(r, streamIndex);
        StateData.Read(r, pitchPhase);
        StateData.Read(r, streamSegment);
        StateData.Read(r, filterI1);
        StateData.Read(r, filterI2);
        StateData.Read(r, hrtfHistory);
        StateData.Read(r, hrtfTaps);
        StateData.Read(r, hrtfDelay);
        StateData.Read(r, hrtfPosition);
        StateData.Read(r, hrtfRevision);
        StateData.Read(r, hrtfVoiceRevision);
        StateData.Read(r, hrtfVoiceHandle);
        RebuildHrtfLinear();
        // The filters are derived from the programmed coefficients: an older
        // state holds them scaled differently. Each voice sets them again.
        Array.Fill(hrtfVoiceRevision, ulong.MaxValue);
        StateData.Read(r, dspDMA);
        epFrame = StateData.ReadValue<uint>(r);
        epFramePending = version >= 3 && r.ReadBoolean();
        gp.LoadState(r);
        ep.LoadState(r);
        for (int i = 0; i < 2; i++) for (int j = 0; j < 6; j++) dspControl[i,j] = r.ReadUInt32();
        LastError = string.Empty;
    }
}
