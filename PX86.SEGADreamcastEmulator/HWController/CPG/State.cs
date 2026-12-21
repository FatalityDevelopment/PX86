namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Cpg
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Cpg state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Write(frqcr);
            writer.Put<byte>([stbcr, stbcr2, wtcnt, wtcsr]);
            writer.Write(watchdogBase); writer.Write(wdtDue);
        }

        internal void ReadState(BinaryReader reader)
        {
            frqcr = reader.ReadUInt16();
            stbcr = reader.ReadByte(); stbcr2 = reader.ReadByte(); wtcnt = reader.ReadByte(); wtcsr = reader.ReadByte();
            watchdogBase = reader.ReadUInt64(); wdtDue = reader.ReadUInt64();
        }
    }
}
