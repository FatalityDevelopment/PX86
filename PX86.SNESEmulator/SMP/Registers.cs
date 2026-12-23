using System.Runtime.InteropServices;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        public const int A = 0;
        public const int X = 1;
        public const int Y = 2;
        public const int SP = 3;
        public const int PC = 4;
        public const int TMP = 5;
        public const int DATA = 6;
        // Instruction fetches: memory watches skip them.
        public const int FETCH = 7;

        public const byte FLAG_C = 0x01;
        public const byte FLAG_Z = 0x02;
        public const byte FLAG_I = 0x04;
        public const byte FLAG_H = 0x08;
        public const byte FLAG_B = 0x10;
        public const byte FLAG_P = 0x20;
        public const byte FLAG_V = 0x40;
        public const byte FLAG_N = 0x80;

        private GCHandle registerPin;
        public Register* GPr;
        public byte* P;
        public RuntimeState* runState;
    }
}
