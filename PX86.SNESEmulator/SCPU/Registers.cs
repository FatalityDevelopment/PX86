using System.Runtime.InteropServices;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        // 4 bytes per register, including the scratch registers used by the bus.
        public const int A = 0;
        public const int X = 1;
        public const int Y = 2;
        public const int S = 3;
        public const int D = 4;
        public const int PC = 5;
        public const int TMP = 6;
        public const int DATA = 7;
        public const int DMA = 8;
        // Instruction fetches (opcode, operands, the interrupt's opcode read): memory watches skip them.
        public const int FETCH = 9;

        public const byte FLAG_C = 0x01;
        public const byte FLAG_Z = 0x02;
        public const byte FLAG_I = 0x04;
        public const byte FLAG_D = 0x08;
        public const byte FLAG_X = 0x10;
        public const byte FLAG_M = 0x20;
        public const byte FLAG_V = 0x40;
        public const byte FLAG_N = 0x80;

        private GCHandle registerPin;
        public Register* GPr;
        public byte* P;
        public byte* PBR;
        public byte* DBR;
        public RuntimeState* runState;

        public uint Position
        {
            get => ((uint)*PBR << 16) | GPr[PC].u16;
            set
            {
                *PBR = (byte)(value >> 16);
                GPr[PC].u16 = (ushort)value;
            }
        }
    }
}
