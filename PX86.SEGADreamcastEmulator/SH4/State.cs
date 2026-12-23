using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Put(RAM.CPU_REGISTERS_SH4);
            writer.Write(RAM.Bytes(RAM.MAIN_RAM));
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            reader.Get(RAM.CPU_REGISTERS_SH4);
            reader.BaseStream.ReadExactly(RAM.Bytes(RAM.MAIN_RAM));
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid SH4 state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Write(Position);
            writer.Write(new ReadOnlySpan<byte>(runState, SavedStateBytes));
        }

        internal void ReadState(BinaryReader reader)
        {
            ClearICache();
            BreakpointResume = null;
            uint position = reader.ReadUInt32();
            reader.BaseStream.ReadExactly(new Span<byte>(runState, SavedStateBytes));
            Position = position;
        }
    }
}
