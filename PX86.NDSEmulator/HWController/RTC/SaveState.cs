using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class RTC
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(clockCycles);
            w.Write(tick);
            w.Write(bit);
            w.Write(length);
            w.Write(register);
            w.Write(weekdayOffset);
            w.Write(previousIRQ);
            w.Write(reading);
            w.Write(valid);
            w.Write(port);
            w.Write(command);
            w.Write(output);
            w.Write(status1);
            w.Write(status2);
            w.Write(adjustment);
            w.Write(free);
            StateData.Write(w, transfer);
            StateData.Write(w, alarm1);
            StateData.Write(w, alarm2);
            w.Write(offset.Ticks);
        }
        internal void ReadState(BinaryReader r)
        {
            clockCycles = r.ReadInt32();
            tick = r.ReadInt32();
            bit = r.ReadInt32();
            length = r.ReadInt32();
            register = r.ReadInt32();
            weekdayOffset = r.ReadInt32();
            previousIRQ = r.ReadBoolean();
            reading = r.ReadBoolean();
            valid = r.ReadBoolean();
            port = r.ReadUInt16();
            command = r.ReadByte();
            output = r.ReadByte();
            status1 = r.ReadByte();
            status2 = r.ReadByte();
            adjustment = r.ReadByte();
            free = r.ReadByte();
            StateData.Read(r, transfer);
            StateData.Read(r, alarm1);
            StateData.Read(r, alarm2);
            offset = TimeSpan.FromTicks(r.ReadInt64());
        }
    }
}
