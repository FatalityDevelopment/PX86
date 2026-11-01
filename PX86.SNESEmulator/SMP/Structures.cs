using System.Runtime.InteropServices;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        [StructLayout(LayoutKind.Explicit, Size = 2)]
        public struct Register
        {
            [FieldOffset(0)] public byte u8;
            [FieldOffset(1)] public byte u8H;
            [FieldOffset(0)] public ushort u16;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            public long Count;
            public uint GlobalIndex;
            public byte Opcode;
            public bool Stopped;
            public bool Waiting;
        }
    }
}
