namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Rtc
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Rtc state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<byte>([r64cnt, rseccnt, rmincnt, rhrcnt, rwkcnt, rdaycnt, rmoncnt,
                rsecar, rminar, rhrar, rwkar, rdayar, rmonar, rcr1, rcr2]);
            writer.Write(ryrcnt);
            writer.Write(rtcBase); writer.Write(rtcSubTicks); writer.Write(rtcDue);
        }

        internal void ReadState(BinaryReader reader)
        {
            Span<byte> b = stackalloc byte[15];
            reader.Get(b);
            r64cnt = b[0]; rseccnt = b[1]; rmincnt = b[2]; rhrcnt = b[3]; rwkcnt = b[4]; rdaycnt = b[5]; rmoncnt = b[6];
            rsecar = b[7]; rminar = b[8]; rhrar = b[9]; rwkar = b[10]; rdayar = b[11]; rmonar = b[12]; rcr1 = b[13]; rcr2 = b[14];
            ryrcnt = reader.ReadUInt16();
            rtcBase = reader.ReadUInt64(); rtcSubTicks = reader.ReadUInt32(); rtcDue = reader.ReadUInt64();
        }
    }
}
