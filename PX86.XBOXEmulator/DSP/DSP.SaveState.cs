using PX86.XBOXEmulator.SaveStates;
namespace PX86.XBOXEmulator.DSP;
public sealed unsafe partial class DSP
{
    internal void SaveState(BinaryWriter w)
    {
        if (NativeMode && NativeDMARequested) throw new IOException("DSP DMA not retired.");
        StateData.WriteValue(w, runState);
        StateData.Write(w, R); StateData.Write(w, x); StateData.Write(w, y); StateData.Write(w, p);
        StateData.Write(w, stackPC); StateData.Write(w, stackSR);
    }
    internal void LoadState(BinaryReader r)
    {
        ResetNative(); Array.Clear(cache);
        runState = StateData.ReadValue<RuntimeState>(r);
        StateData.Read(r, R); StateData.Read(r, x); StateData.Read(r, y); StateData.Read(r, p);
        StateData.Read(r, stackPC); StateData.Read(r, stackSR);
        LastError = string.Empty;
    }
}
