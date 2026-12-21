namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class SH4Timers
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid SH4Timers state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<TimerChannel>(timers);
            for (int ch = 0; ch < 3; ch++) writer.Write(hw.events.DueAt(HardwareEvent.Timer0 + ch));
            writer.Write(tocr); writer.Write(tstr); writer.Write(tcpr2);
        }

        internal void ReadState(BinaryReader reader)
        {
            reader.Get<TimerChannel>(timers);
            for (int ch = 0; ch < 3; ch++) hw.events.Schedule(HardwareEvent.Timer0 + ch, reader.ReadUInt64());
            tocr = reader.ReadByte(); tstr = reader.ReadByte(); tcpr2 = reader.ReadUInt32();
        }
    }
}
