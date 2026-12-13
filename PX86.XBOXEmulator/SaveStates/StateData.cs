using System.Runtime.InteropServices;
namespace PX86.XBOXEmulator.SaveStates;

// State stream contains guest data only. Array storage is retained on load.
internal static class StateData
{
    internal static void WriteValue<T>(BinaryWriter writer, T value) where T : unmanaged =>
        writer.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)));
    internal static T ReadValue<T>(BinaryReader reader) where T : unmanaged
    {
        T value = default;
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1)));
        return value;
    }
    internal static void Write<T>(BinaryWriter writer, T[] values) where T : unmanaged => WriteSpan(writer, values.AsSpan());
    internal static void Read<T>(BinaryReader reader, T[] values) where T : unmanaged => ReadSpan(reader, values.AsSpan());
    internal static void WriteSpan<T>(BinaryWriter writer, Span<T> values) where T : unmanaged => writer.Write(MemoryMarshal.AsBytes(values));
    internal static void ReadSpan<T>(BinaryReader reader, Span<T> values) where T : unmanaged => reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values));
}
