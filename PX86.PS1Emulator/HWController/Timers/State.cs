using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.HWController
{
    public sealed partial class Timers
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(MemoryMarshal.AsBytes(divider.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(irqIssued.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(blank.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(syncReleased.AsSpan()));
        }

        internal void LoadState(BinaryReader reader)
        {
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(divider.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(irqIssued.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(blank.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(syncReleased.AsSpan()));
        }
    }
}
