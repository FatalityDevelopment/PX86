using System.IO;
using System.Runtime.InteropServices;

namespace PX86.NDSEmulator.SaveStates
{
    internal static class StateData
    {
        internal static void Write<T>(BinaryWriter writer, T[] data) where T : unmanaged
            => writer.Write(MemoryMarshal.AsBytes(data.AsSpan()));
        internal static void Read<T>(BinaryReader reader, T[] data) where T : unmanaged
            => reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
    }
}
