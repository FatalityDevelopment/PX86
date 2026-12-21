using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed unsafe partial class AC97
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.Write(w, codec);
        StateData.WriteValue(w, control);
        StateData.WriteValue(w, sticky);
        StateData.WriteValue(w, digitalControl);
        StateData.WriteValue(w, phase);
        StateData.WriteValue(w, linkReady);
        SaveChannel(w, pcm);
        SaveChannel(w, spdif);
    }

    internal void LoadState(BinaryReader r)
    {
        // Host output only: the monitor refills from the APU's next writes.
        ResetMonitor(); ResetLevel(); ringStart = ringEnd = 0;
        StateData.Read(r, codec);
        control = StateData.ReadValue<uint>(r);
        sticky = StateData.ReadValue<uint>(r);
        digitalControl = StateData.ReadValue<uint>(r);
        phase = StateData.ReadValue<ulong>(r);
        linkReady = StateData.ReadValue<bool>(r);
        LoadChannel(r, pcm);
        LoadChannel(r, spdif);
        LastError = string.Empty;
    }
    private static void SaveChannel(BinaryWriter w, Channel c)
    {
        w.Write(c.BDL);
        w.Write(c.Address);
        w.Write(c.Count);
        w.Write(c.Status);
        w.Write(c.CIV);
        w.Write(c.LVI);
        w.Write(c.PIV);
        w.Write(c.Control);
        w.Write(c.First);
        w.Write(c.Loaded);
        w.Write(c.End);
        w.Write(c.IOC);
        w.Write(c.CountSeeded);
        w.Write(c.Repeat);
    }
    private static void LoadChannel(BinaryReader r, Channel c)
    {
        c.BDL = r.ReadUInt32();
        c.Address = r.ReadUInt32();
        c.Count = r.ReadUInt16();
        c.Status = r.ReadUInt16();
        c.CIV = r.ReadByte();
        c.LVI = r.ReadByte();
        c.PIV = r.ReadByte();
        c.Control = r.ReadByte();
        c.First = r.ReadByte();
        c.Loaded = r.ReadBoolean();
        c.End = r.ReadBoolean();
        c.IOC = r.ReadBoolean();
        c.CountSeeded = r.ReadBoolean();
        c.Repeat = r.ReadBoolean();
    }
}
