using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        [StructLayout(LayoutKind.Explicit, Size = 0x38)]
        public struct RuntimeState
        {
            [FieldOffset(0x00)] public ulong Cycle;      // ARM clocks executed
            [FieldOffset(0x08)] public long Count;       // retired opcodes
            [FieldOffset(0x10)] public int GlobalIndex;  // word index into wave memory
            [FieldOffset(0x14)] public uint Opcode;
            [FieldOffset(0x18)] public byte Branched;    // R15 written by the current opcode
            [FieldOffset(0x19)] public byte FIQLine;
            [FieldOffset(0x1A)] public byte IRQLine;
            [FieldOffset(0x1C)] public uint FaultPC;
            [FieldOffset(0x20)] public ulong Reserved;
            // Not saved (SavedStateBytes ends here): derived from the registers.
            [FieldOffset(0x28)] public uint* Spsr;       // saved PSR of the current mode (null in User/System)
        }

        internal const int SavedStateBytes = 0x28;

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
