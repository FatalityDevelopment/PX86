namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Bsc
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Bsc state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<uint>([bcr1, wcr1, wcr2, wcr3, mcr, pctra, pctrb]);
            writer.Put<ushort>([bcr2, pcr, rtcsr, rtcor, pdtra, pdtrb, gpioic, rtcnt, rfcr]);
            writer.Write(refreshBase);
        }

        internal void ReadState(BinaryReader reader)
        {
            Span<uint> u = stackalloc uint[7];
            reader.Get(u);
            bcr1 = u[0]; wcr1 = u[1]; wcr2 = u[2]; wcr3 = u[3]; mcr = u[4]; pctra = u[5]; pctrb = u[6];
            Span<ushort> h = stackalloc ushort[9];
            reader.Get(h);
            bcr2 = h[0]; pcr = h[1]; rtcsr = h[2]; rtcor = h[3]; pdtra = h[4]; pdtrb = h[5]; gpioic = h[6]; rtcnt = h[7]; rfcr = h[8];
            refreshBase = reader.ReadUInt64();
        }
    }
}
