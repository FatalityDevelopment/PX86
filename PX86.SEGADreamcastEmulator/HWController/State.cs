using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // Save-state helpers: fixed-size arrays are written whole, in order.
    internal static class StateIO
    {
        internal static void Put<T>(this BinaryWriter writer, T[] values) where T : unmanaged =>
            writer.Write(MemoryMarshal.AsBytes(values.AsSpan()));

        internal static void Put<T>(this BinaryWriter writer, ReadOnlySpan<T> values) where T : unmanaged =>
            writer.Write(MemoryMarshal.AsBytes(values));

        internal static void Get<T>(this BinaryReader reader, T[] values) where T : unmanaged =>
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));

        internal static void Get<T>(this BinaryReader reader, Span<T> values) where T : unmanaged =>
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values));

        internal static int Count(this BinaryReader reader, int maximum)
        {
            int value = reader.ReadInt32();
            if (value < 0 || value > maximum) throw new InvalidDataException("Invalid save-state count.");
            return value;
        }
    }

    public sealed unsafe partial class HWController
    {
        // Every module is restored: the interrupt lines follow from their state.
        internal void StateLoaded()
        {
            Error = string.Empty;
            failed = false;
            holly.UpdateIRL();
            intc.CheckInterrupt();
        }
    }
}
