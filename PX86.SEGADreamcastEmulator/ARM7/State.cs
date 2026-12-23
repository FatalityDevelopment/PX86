using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Put(RAM.CPU_REGISTERS_ARM7);
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            reader.Get(RAM.CPU_REGISTERS_ARM7);
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid ARM7 state.");
        }

        internal void WriteState(BinaryWriter writer) =>
            writer.Write(new ReadOnlySpan<byte>(runState, SavedStateBytes));

        internal void ReadState(BinaryReader reader)
        {
            ClearICache();
            BreakpointResume = null;
            reader.BaseStream.ReadExactly(new Span<byte>(runState, SavedStateBytes));
            // Registers are already restored: same mode, so only the SPSR selection is rebuilt.
            SetStatus(*CPSR);
        }
    }
}
