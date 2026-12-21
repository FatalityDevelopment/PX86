namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Dmac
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Dmac state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put(sar); writer.Put(dar); writer.Put(dmatcr); writer.Put(chcr);
            writer.Write(dmaor);
        }

        internal void ReadState(BinaryReader reader)
        {
            reader.Get(sar); reader.Get(dar); reader.Get(dmatcr); reader.Get(chcr);
            dmaor = reader.ReadUInt32();
        }
    }
}
