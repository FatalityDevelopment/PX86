using PX86;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using System.Runtime.InteropServices;


using PX86.PS2Emulator.VU.VU0;
using PX86.PS2Emulator.VU.VU1;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        //=============================================================== Debugging & Breakpoints
        public delegate void EELogCallback(string message);

        public EELogCallback logOutput = null;
        public bool EnableLogging = false;

        public bool EnableBreakpoints = false;

        public byte[] eeBreakPoints = new byte[8388609];

        public MemoryWatcher[] memWatch = new MemoryWatcher[0];
        public MemoryRangeWatcher memRangeWatch;

        public RuntimeState* runState;

        //=============================================================== 
        public MIPSOperation[] asmOp;

        public VU0 VectorUnit0;
        public VU1 VectorUnit1;

        //=============================================================== Memory Structures
        public Word32Bit MemData32;
        public MIPSAsmStructure asmStruct;

        //=============================================================== Structures

        [StructLayout(LayoutKind.Explicit, Size = 0x58)]
        public struct RuntimeState
        {
            [FieldOffset(0x00)] public bool pendingInterrupt;
            [FieldOffset(0x01)] public bool isInterrupted;
            [FieldOffset(0x02)] public bool PollingMode;
            [FieldOffset(0x03)] public bool wasPolling;
            [FieldOffset(0x04)] public bool BreakOnException;
            [FieldOffset(0x05)] public bool IsReadOrWrite;
            [FieldOffset(0x06)] public byte isBranching;
            [FieldOffset(0x07)] public byte OldRam;
            [FieldOffset(0x08)] public byte NewRam;
            [FieldOffset(0x09)] public bool FastBootELF;
            [FieldOffset(0x0A)] public byte Reserved2;
            [FieldOffset(0x0B)] public byte Reserved3;

            [FieldOffset(0x0C)] public int GlobalIndex;
            [FieldOffset(0x10)] public int GlobalNewIndex;
            [FieldOffset(0x14)] public int GlobalMaxIndex;
            [FieldOffset(0x18)] public int GlobalAddress;
            [FieldOffset(0x1C)] public int GlobalNewAddress;
            [FieldOffset(0x20)] public uint BaseAddress;
            [FieldOffset(0x24)] public uint NewBaseAddress;

            [FieldOffset(0x28)] public int nextPCindex;
            [FieldOffset(0x2C)] public int cyclesRan;

            [FieldOffset(0x30)] public int LoadStoreAddress;

            [FieldOffset(0x34)] public int cacheCounter;
            [FieldOffset(0x38)] public int recacheCounter;
            [FieldOffset(0x3C)] public IntPtr ICachePtr;
            // Mirror of the retired-instruction count (advanced wherever cyclesRan is), but
            // only ever zeroed when VU0 has been brought level with the EE (VU0.SyncCycles
            // callers, VCALLMS launch, end of the main-loop slice). So at any instant it is
            // exactly how far a running VU0 microprogram is behind the EE.
            [FieldOffset(0x48)] public uint InterruptExecCount;
            // last brought level. Nothing observes or touches VU1 (VIF commands, VU1 memory
            // writes, VPU_STAT/BC2 reads, CMSAR1, GIF admission, the main loop) without first
            // running VU1 for this many cycles and zeroing it.
            // The slice budget the host handed this invocation -- NOT what the chain
            // retired. The hardware steps in the chain's tail are fed this, because the
            // managed pass they replaced was always handed the full eeCycles: in polling
            // mode the loop deliberately credits the skipped cycles back, so the retired
            // count would run the timers slow.
            [FieldOffset(0x50)] public int SliceCycleBudget;
        }
        public struct MIPSOperation
        {
            public string Instruction;
            public string Processor;
            public string Syntax;

            public int ArgCount;
            public string[] ArgOrder;
        }
        public struct MemoryWatcher
        {
            public uint Address;

            public bool isRead;
            public bool isWrite;

            public bool stopExec;
            public bool logIt;
        }
        public struct MemoryRangeWatcher
        {
            // Mode:
            //  0 = Monitor access from execution range
            //  1 = Monitor access from memory range
            //  2 = Both
            public int triggerMode;

            public uint execStart;
            public uint execEnd;

            public uint memStart;
            public uint memEnd;

            public bool isRead;
            public bool isWrite;

            public bool stopExec;
            public bool logIt;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct Word32Bit
        {
            //--------------------------------------------------- Words
            [FieldOffset(0)]
            public uint u32;
            [FieldOffset(0)]
            public int s32;

            //--------------------------------------------------- Bytes
            [FieldOffset(0)]
            public byte u8_1;
            [FieldOffset(1)]
            public byte u8_2;
            [FieldOffset(2)]
            public byte u8_3;
            [FieldOffset(3)]
            public byte u8_4;
            [FieldOffset(0)]
            public sbyte s8_1;
            [FieldOffset(1)]
            public sbyte s8_2;
            [FieldOffset(2)]
            public sbyte s8_3;
            [FieldOffset(3)]
            public sbyte s8_4;

            //--------------------------------------------------- Halves
            [FieldOffset(0)]
            public ushort u16_1;
            [FieldOffset(2)]
            public ushort u16_2;
            [FieldOffset(0)]
            public short s16_1;
            [FieldOffset(2)]
            public short s16_2;
        }


        [StructLayout(LayoutKind.Explicit, Size = 4)]
        public struct MIPSAsmStructure
        {
            [FieldOffset(0)]
            public byte b1;
            [FieldOffset(1)]
            public byte b2;
            [FieldOffset(2)]
            public byte b3;
            [FieldOffset(3)]
            public byte b4;

            [FieldOffset(0)]
            public short sImmediate;
            [FieldOffset(0)]
            public ushort uImmediate;

            [FieldOffset(0)]
            public int i32;
            [FieldOffset(0)]
            public uint u32;

            public uint target() { return (u32 & 0x1FFFFFF); }
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct RegisterFloat
        {
            [FieldOffset(0)]
            public uint u32;
            [FieldOffset(0)]
            public int s32;
            [FieldOffset(0)]
            public float f32;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct Register128
        {
            //------------------------------------------------- 32 bit section
            [FieldOffset(0)]
            public ulong u64_1;
            [FieldOffset(0)]
            public long s64_1;
            [FieldOffset(0)]
            public uint u32_1;
            [FieldOffset(0)]
            public int s32_1;
            [FieldOffset(0)]
            public ushort u16_1;
            [FieldOffset(0)]
            public short s16_1;
            [FieldOffset(0)]
            public byte u8_1;
            [FieldOffset(0)]
            public sbyte s8_1;

            [FieldOffset(0)]
            public byte Byte1_1;
            [FieldOffset(1)]
            public byte Byte1_2;
            [FieldOffset(2)]
            public byte Byte1_3;
            [FieldOffset(3)]
            public byte Byte1_4;
            [FieldOffset(0)]
            public ushort Half1_1;
            [FieldOffset(2)]
            public ushort Half1_2;

            [FieldOffset(0)]
            public sbyte sByte1_1;
            [FieldOffset(1)]
            public sbyte sByte1_2;
            [FieldOffset(2)]
            public sbyte sByte1_3;
            [FieldOffset(3)]
            public sbyte sByte1_4;
            [FieldOffset(0)]
            public short sHalf1_1;
            [FieldOffset(2)]
            public short sHalf1_2;

            //------------------------------------------------- 64 bit section
            [FieldOffset(4)]
            public ulong u64_2;
            [FieldOffset(4)]
            public long s64_2;
            [FieldOffset(4)]
            public uint u32_2;
            [FieldOffset(4)]
            public int s32_2;

            [FieldOffset(4)]
            public byte Byte2_1;
            [FieldOffset(5)]
            public byte Byte2_2;
            [FieldOffset(6)]
            public byte Byte2_3;
            [FieldOffset(7)]
            public byte Byte2_4;

            [FieldOffset(4)]
            public ushort Half2_1;
            [FieldOffset(6)]
            public ushort Half2_2;

            [FieldOffset(4)]
            public sbyte sByte2_1;
            [FieldOffset(5)]
            public sbyte sByte2_2;
            [FieldOffset(6)]
            public sbyte sByte2_3;
            [FieldOffset(7)]
            public sbyte sByte2_4;

            [FieldOffset(4)]
            public short sHalf2_1;
            [FieldOffset(6)]
            public short sHalf2_2;

            //------------------------------------------------- Lower 128 bit section
            [FieldOffset(8)]
            public ulong u64_3;
            [FieldOffset(8)]
            public long s64_3;
            [FieldOffset(8)]
            public uint u32_3;
            [FieldOffset(8)]
            public int s32_3;

            [FieldOffset(8)]
            public byte Byte3_1;
            [FieldOffset(9)]
            public byte Byte3_2;
            [FieldOffset(10)]
            public byte Byte3_3;
            [FieldOffset(11)]
            public byte Byte3_4;

            [FieldOffset(8)]
            public ushort Half3_1;
            [FieldOffset(10)]
            public ushort Half3_2;

            [FieldOffset(8)]
            public sbyte sByte3_1;
            [FieldOffset(9)]
            public sbyte sByte3_2;
            [FieldOffset(10)]
            public sbyte sByte3_3;
            [FieldOffset(11)]
            public sbyte sByte3_4;

            [FieldOffset(8)]
            public short sHalf3_1;
            [FieldOffset(10)]
            public short sHalf3_2;

            //------------------------------------------------- Upper 128 bit section
            [FieldOffset(8)]
            public ulong u64_4;
            [FieldOffset(8)]
            public long s64_4;
            [FieldOffset(12)]
            public uint u32_4;
            [FieldOffset(12)]
            public int s32_4;

            [FieldOffset(12)]
            public byte Byte4_1;
            [FieldOffset(13)]
            public byte Byte4_2;
            [FieldOffset(14)]
            public byte Byte4_3;
            [FieldOffset(15)]
            public byte Byte4_4;

            [FieldOffset(12)]
            public ushort Half4_1;
            [FieldOffset(14)]
            public ushort Half4_2;

            [FieldOffset(12)]
            public sbyte sByte4_1;
            [FieldOffset(13)]
            public sbyte sByte4_2;
            [FieldOffset(14)]
            public sbyte sByte4_3;
            [FieldOffset(15)]
            public sbyte sByte4_4;

            [FieldOffset(12)]
            public short sHalf4_1;
            [FieldOffset(14)]
            public short sHalf4_2;
        }
    }
}
