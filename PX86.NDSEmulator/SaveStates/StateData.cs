using System.IO;
using System.Runtime.InteropServices;

namespace PX86.NDSEmulator.SaveStates
{
    internal static unsafe class StateData
    {
        internal static void Write<T>(BinaryWriter writer, T[] data) where T : unmanaged
            => writer.Write(MemoryMarshal.AsBytes(data.AsSpan()));
        internal static void Write(BinaryWriter writer, byte* data, int bytes) => writer.Write(new ReadOnlySpan<byte>(data, bytes));
        internal static void Read(BinaryReader reader, byte* data, int bytes) => reader.BaseStream.ReadExactly(new Span<byte>(data, bytes));
        internal static void Read<T>(BinaryReader reader, T[] data) where T : unmanaged
            => reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
    }
}
