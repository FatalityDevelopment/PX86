using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using System.Runtime.InteropServices;

using PX86;

namespace PX86.PS1Emulator.CPU
{
    public unsafe partial class CPU
    {
        //=============================================================== Debugging & Breakpoints
        public delegate void IOPLogCallback(string message);

        public IOPLogCallback logOutput = null;
        public bool EnableLogging = false;

        public bool EnableBreakpoints = false;

        public byte[] iopBreakPoints = new byte[524288];

        public MemoryWatcher[] memWatch = new MemoryWatcher[0];
        public MemoryRangeWatcher memRangeWatch;

        public RuntimeState* runState;

        //=============================================================== Runtime State
        [StructLayout(LayoutKind.Explicit, Size = 0x48)]
        public struct RuntimeState
        {
            [FieldOffset(0x00)] public bool isParked;
            [FieldOffset(0x01)] public bool isInterrupted;
            [FieldOffset(0x02)] public bool systemHault;
            [FieldOffset(0x03)] public bool PollingMode;
            [FieldOffset(0x04)] public bool wasPolling;
            [FieldOffset(0x05)] public bool BreakOnException;
            [FieldOffset(0x07)] public byte isBranching;
            [FieldOffset(0x08)] public byte OldRam;
            [FieldOffset(0x09)] public byte NewRam;

            [FieldOffset(0x0A)] public byte BranchTaken;
            [FieldOffset(0x0B)] public byte Reserved3;

            [FieldOffset(0x0C)] public int GlobalIndex;
            [FieldOffset(0x10)] public int GlobalNewIndex;
            [FieldOffset(0x14)] public int GlobalMaxIndex;

            [FieldOffset(0x18)] public int GlobalAddress;
            [FieldOffset(0x1C)] public int GlobalNewAddress;

            [FieldOffset(0x20)] public uint BaseAddress;
            [FieldOffset(0x24)] public uint NewBaseAddress;

            [FieldOffset(0x28)] public int LoadStoreAddress;

            [FieldOffset(0x2C)] public int cacheCounter;
            [FieldOffset(0x30)] public int recacheCounter;

            [FieldOffset(0x34)] public uint redirectAddress;
            [FieldOffset(0x38)] public int LoadReg;
            [FieldOffset(0x3C)] public uint LoadValue;
            [FieldOffset(0x40)] public int NextLoadReg;
            [FieldOffset(0x44)] public uint NextLoadValue;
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
        public struct Register32
        {
            [FieldOffset(0)]
            public uint u32;
            [FieldOffset(0)]
            public int s32;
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
        }

    }
}
