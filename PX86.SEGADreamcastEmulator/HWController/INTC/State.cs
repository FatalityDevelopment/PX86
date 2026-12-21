namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Intc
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Intc state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<ushort>([icr, ipra, iprb, iprc]);
            writer.Write(irl);
        }

        internal void ReadState(BinaryReader reader)
        {
            icr = reader.ReadUInt16(); ipra = reader.ReadUInt16(); iprb = reader.ReadUInt16(); iprc = reader.ReadUInt16();
            irl = reader.ReadInt32();
        }
    }
}
