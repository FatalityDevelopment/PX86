using System.Runtime.InteropServices;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            public long Count;
            public uint Address;
            public uint Opcode;
            public int ClocksRemaining;
        }

        [StructLayout(LayoutKind.Explicit, Size = 2)]
        public struct Register
        {
            [FieldOffset(0)] public ushort u16;
            [FieldOffset(0)] public short s16;
            [FieldOffset(0)] public byte u8;
            [FieldOffset(0)] public sbyte s8;
            [FieldOffset(1)] public byte u8H;
            [FieldOffset(1)] public sbyte s8H;
        }
    }
}
