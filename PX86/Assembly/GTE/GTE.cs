using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public static unsafe partial class GTE
    {
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        public struct ICacheEntry
        {
            [FieldOffset(0)] public byte Index;
            [FieldOffset(1)] public byte Width;
            [FieldOffset(2)] public byte Rs;
            [FieldOffset(3)] public byte Rt;
            
            [FieldOffset(4)] public uint Raw32;
            [FieldOffset(4)] public byte Raw8;
            [FieldOffset(8)] public uint Flags;
            [FieldOffset(12)] public uint Immediate;
            [FieldOffset(16)] public byte Rd;
            [FieldOffset(17)] public byte SF;
            [FieldOffset(18)] public byte LM;
            [FieldOffset(19)] public byte Matrix;
            [FieldOffset(20)] public byte Vector;
            [FieldOffset(21)] public byte Translation;
            [FieldOffset(22)] public byte FakeOpcode;
            [FieldOffset(23)] public byte Opcode;
            [FieldOffset(24)] public uint Reserved0;
            [FieldOffset(28)] public uint Reserved1;
        }
        public struct AssemblyStruct { public string Instruction; public string Name; public string Processor; }
        public const int INVALID = -1;
        public const int InstructionCount = 30;
        private static readonly byte[] CommandTable = [
            0, 27, 0, 0, 0, 0, 23, 0, 0, 0, 0, 0, 26, 0, 0, 0,
            10, 14, 18, 21, 6, 0, 22, 0, 0, 0, 0, 19, 5, 0, 24, 0,
            25, 0, 0, 0, 0, 0, 0, 0, 29, 9, 11, 0, 0, 1, 2, 0,
            28, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 12, 13, 20,
        ];
    }
}
