namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Maple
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Maple state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<uint>([mdstar, mdtsel, mden, mdst, msys, mshtcl, mdapro, mmsel, mtxdad, mrxdad, mrxdbd]);
            writer.Write(dmaDue);
            lock (vmuLock)
                for (int port = 0; port < 4; port++)
                {
                    writer.Write(VmuPresent[port]);
                    if (VmuPresent[port]) writer.Write(Vmu[port]);
                }
        }

        internal void ReadState(BinaryReader reader)
        {
            Span<uint> v = stackalloc uint[11];
            reader.Get(v);
            mdstar = v[0]; mdtsel = v[1]; mden = v[2]; mdst = v[3]; msys = v[4]; mshtcl = v[5];
            mdapro = v[6]; mmsel = v[7]; mtxdad = v[8]; mrxdad = v[9]; mrxdbd = v[10];
            dmaDue = reader.ReadUInt64();
            lock (vmuLock)
                for (int port = 0; port < 4; port++)
                {
                    // The restored card contents replace the attached card's.
                    if (!reader.ReadBoolean()) continue;
                    reader.BaseStream.ReadExactly(Vmu[port]);
                    VmuDirty[port] = true;
                }
        }
    }
}
