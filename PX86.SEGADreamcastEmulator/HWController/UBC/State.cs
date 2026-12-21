namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Ubc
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Ubc state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<uint>([bara, barb, bdrb, bdmrb]);
            writer.Put<byte>([bamra, bamrb, basrUbc]);
            writer.Put<ushort>([bbra, bbrb, brcr]);
            writer.Write(userBreakPending);
        }

        internal void ReadState(BinaryReader reader)
        {
            bara = reader.ReadUInt32(); barb = reader.ReadUInt32(); bdrb = reader.ReadUInt32(); bdmrb = reader.ReadUInt32();
            bamra = reader.ReadByte(); bamrb = reader.ReadByte(); basrUbc = reader.ReadByte();
            bbra = reader.ReadUInt16(); bbrb = reader.ReadUInt16(); brcr = reader.ReadUInt16();
            userBreakPending = reader.ReadBoolean();
            // Decode slots were cleared with the SH4 state: re-arm instruction and operand breaks.
            ArmUserBreaks();
        }
    }
}
