using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class RTC
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.Write(w, cmos);
        StateData.WriteValue(w, remainder);
        StateData.WriteValue(w, oscillator);
        StateData.WriteValue(w, index);
        StateData.WriteValue(w, statusA);
        StateData.WriteValue(w, statusB);
        StateData.WriteValue(w, statusC);
        StateData.WriteValue(w, seeded);
        StateData.WriteValue(w, Dirty);
        StateData.WriteValue(w, ClockWrites);
        StateData.WriteValue(w, year);
        StateData.WriteValue(w, month);
        StateData.WriteValue(w, day);
        StateData.WriteValue(w, weekday);
        StateData.WriteValue(w, hour);
        StateData.WriteValue(w, minute);
        StateData.WriteValue(w, second);
        StateData.WriteValue(w, NMIMasked);
    }

    internal void LoadState(BinaryReader r)
    {
        StateData.Read(r, cmos);
        remainder = StateData.ReadValue<ulong>(r);
        oscillator = StateData.ReadValue<uint>(r);
        index = StateData.ReadValue<byte>(r);
        statusA = StateData.ReadValue<byte>(r);
        statusB = StateData.ReadValue<byte>(r);
        statusC = StateData.ReadValue<byte>(r);
        seeded = StateData.ReadValue<bool>(r);
        Dirty = StateData.ReadValue<bool>(r);
        ClockWrites = StateData.ReadValue<uint>(r);
        year = StateData.ReadValue<int>(r);
        month = StateData.ReadValue<int>(r);
        day = StateData.ReadValue<int>(r);
        weekday = StateData.ReadValue<int>(r);
        hour = StateData.ReadValue<int>(r);
        minute = StateData.ReadValue<int>(r);
        second = StateData.ReadValue<int>(r);
        NMIMasked = StateData.ReadValue<bool>(r);
        Dirty = true;
    }
}
