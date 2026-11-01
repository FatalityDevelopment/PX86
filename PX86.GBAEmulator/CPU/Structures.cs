using System.Runtime.InteropServices;
namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct Register
        {
            [FieldOffset(0)] public uint u32;
            [FieldOffset(0)] public int s32;
            [FieldOffset(0)] public ushort u16;
            [FieldOffset(0)] public short s16;
            [FieldOffset(0)] public byte u8;
            [FieldOffset(0)] public sbyte s8;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            public long Count;
            public uint Address;
            public uint GlobalIndex;
            public uint Opcode;
            public bool Halted;
            public bool Stopped;
            public bool Sequential;
        }
    }
}
