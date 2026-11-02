using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using System.Runtime.InteropServices;

namespace PX86
{
    public static partial class R3000A
    {
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        public unsafe struct ICacheEntry
        {
            [FieldOffset(0)] public int iIndex;
            [FieldOffset(4)] public bool cacheValid;
            [FieldOffset(5)] public bool canJIT;
            [FieldOffset(6)] public bool isBlockHead;
            [FieldOffset(7)] public bool isBlockJit;
            [FieldOffset(8)] public bool isPolling;
            [FieldOffset(9)] public byte breakPointOpType;
            [FieldOffset(10)] public byte breakPointFlags;
            [FieldOffset(11)] public byte breakPointResume;
            [FieldOffset(12)] public int pollStart;

            [FieldOffset(16)] public int* blockOwners;
            [FieldOffset(24)] public int ownerCount;
            [FieldOffset(28)] public int pollEnd;
            [FieldOffset(32)] public uint u32;
            [FieldOffset(32)] public uint Raw32;
            [FieldOffset(32)] public byte Raw8;
            [FieldOffset(36)] public short Index;
            [FieldOffset(38)] public byte Rs;
            [FieldOffset(39)] public byte Rt;
            [FieldOffset(40)] public byte Rd;
            [FieldOffset(41)] public byte Sa;
            [FieldOffset(42)] public byte Fs;
            [FieldOffset(43)] public byte Ft;
            [FieldOffset(44)] public byte Fd;
            [FieldOffset(46)] public short Imm;
            [FieldOffset(46)] public ushort uImm;
            [FieldOffset(48)] public int bTarget;
            [FieldOffset(52)] public int iTarget;
            [FieldOffset(56)] public IntPtr x86DelegatePtr;
        }
        public struct AssemblyStruct
        {
            public string Instruction;
            public string Name;
            public string Syntax;
            public string Syntax2;
            public string Processor;

            public string BinValue;
            public string BinMask;

            public uint u32Value;
            public uint u32Mask;
            public int s32Value;
            public int s32Mask;

            public string[] Fields;
            public int[] FieldSize;

            public string[] RegDefault;

            public int RegisterCount;
            public uint[] RegShiftAmount;
            public uint[] RegMask;

            public string[] RegOrder;
        }

        public struct OPTable
        {
            public int opType;
            public int count;

            public int index;

            public OPTable[] subsL6;
            public OPTable[] subsRS;
            public OPTable[] subsRT;
            public OPTable[] subsSA;
        }
        public static readonly AssemblyStruct[] Instructions = MasterInstructionsTemplate;
    }
}
