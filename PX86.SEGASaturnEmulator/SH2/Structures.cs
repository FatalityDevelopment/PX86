using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RuntimeState
        {
            public long Count;
            public uint BaseAddress;
            public int GlobalIndex;
            public int GlobalMaxIndex;
            public uint Opcode;
            public uint DelayTarget;
            public byte isBranching;
            public readonly bool InDelaySlot => isBranching == 1;
            public bool Sleeping;
        }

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
    }
}
