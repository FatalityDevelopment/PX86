using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using System.Runtime.InteropServices;

namespace PX86
{
    public static partial class R5900
    {
        [StructLayout(LayoutKind.Explicit, Size = 80)]
        public unsafe struct ICacheEntry
        {
            [FieldOffset(0)] public int iIndex;
            [FieldOffset(4)] public uint iAddress;

            [FieldOffset(8)] public int* blockOwners;
            [FieldOffset(16)] public int ownerCount;

            [FieldOffset(20)] public bool cacheValid;
            [FieldOffset(21)] public bool canJIT;
            [FieldOffset(22)] public bool isBlockHead;
            [FieldOffset(23)] public bool isBlockJit;

            [FieldOffset(24)] public uint u32;
            [FieldOffset(24)] public uint Raw32;
            [FieldOffset(24)] public byte Raw8;
            [FieldOffset(28)] public short Index;

            [FieldOffset(30)] public bool isPolling;
            [FieldOffset(32)] public int pollStart;
            [FieldOffset(36)] public int pollEnd;

            // Aliases are identical raw instruction bits across EE and VU macro decoders.
            [FieldOffset(40)] public byte Rs;
            [FieldOffset(41)] public byte Rt;
            [FieldOffset(42)] public byte Rd;
            [FieldOffset(43)] public byte Sa;

            [FieldOffset(42)] public byte Fs; // same bits as Rd
            [FieldOffset(41)] public byte Ft; // same bits as Rt
            [FieldOffset(43)] public byte Fd; // same bits as Sa

            [FieldOffset(44)] public short Imm;
            [FieldOffset(44)] public ushort uImm; // same low 16 bits, interpreted unsigned

            [FieldOffset(46)] public short MacroIndex;

            [FieldOffset(48)] public int bTarget;
            [FieldOffset(52)] public int iTarget;
            [FieldOffset(56)] public int ReturnAddress;

            [FieldOffset(60)] public byte MacroDest;   // xyzw mask
            [FieldOffset(61)] public byte MacroFsf;    // fs component selector
            [FieldOffset(62)] public byte MacroFtf;    // ft component selector

            [FieldOffset(63)] public byte MacroId;     // VI dest
            [FieldOffset(64)] public byte MacroIs;     // VI source
            [FieldOffset(65)] public byte MacroIt;     // VI target/source

            [FieldOffset(43)] public byte MacroImm5; // same bits as Sa and Fd
            [FieldOffset(66)] public ushort MacroImm15;

            [FieldOffset(44)] public short MacroOffset16; // same low 16 bits as Imm and uImm

            // On the first entry of each 1024-entry (4 KB) page only: set once any entry of
            // the page has been cacheValid. Never cleared but by clearing the whole cache, so
            // a page with it clear holds no valid entry (the EE stores' code test skips it).
            [FieldOffset(68)] public byte pageMayHoldCode;
            [FieldOffset(69)] public byte breakPointOpType;
            [FieldOffset(70)] public byte breakPointFlags;
            [FieldOffset(71)] public byte breakPointResume;

            [FieldOffset(72)] public IntPtr x86DelegatePtr;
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
