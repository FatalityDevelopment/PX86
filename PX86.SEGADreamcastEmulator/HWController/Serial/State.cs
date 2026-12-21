namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Serial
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Serial state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<byte>([scsmr1, scbrr1, scscr1, sctdr1, scssr1, scscmr1, scsptr1, scbrr2]);
            writer.Put<ushort>([scsmr2, scscr2, scfsr2, scfcr2, scsptr2, sclsr2]);
        }

        internal void ReadState(BinaryReader reader)
        {
            Span<byte> b = stackalloc byte[8];
            reader.Get(b);
            scsmr1 = b[0]; scbrr1 = b[1]; scscr1 = b[2]; sctdr1 = b[3]; scssr1 = b[4]; scscmr1 = b[5]; scsptr1 = b[6]; scbrr2 = b[7];
            Span<ushort> h = stackalloc ushort[6];
            reader.Get(h);
            scsmr2 = h[0]; scscr2 = h[1]; scfsr2 = h[2]; scfcr2 = h[3]; scsptr2 = h[4]; sclsr2 = h[5];
        }
    }
}
