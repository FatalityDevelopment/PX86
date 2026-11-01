using System.Runtime.InteropServices;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct Register
        {
            [FieldOffset(0)] public byte u8;
            [FieldOffset(1)] public byte u8H;
            [FieldOffset(0)] public ushort u16;
            [FieldOffset(0)] public uint u32;
            [FieldOffset(0)] public sbyte s8;
            [FieldOffset(0)] public short s16;
        }
    }
}
