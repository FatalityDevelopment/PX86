using PX86;

namespace PX86.NESEmulator.CPU
{
    public unsafe sealed partial class CPU
    {
        //=================================================================== Exceptions
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        public string regDump() =>
            $"PC={PC:X4} A={A:X2} X={X:X2} Y={Y:X2} SP={SP:X2} P={P:X2} " +
            $"[{((P & Negative) != 0 ? 'N' : '-')}{((P & Overflow) != 0 ? 'V' : '-')}-{((P & Break) != 0 ? 'B' : '-')}" +
            $"{((P & Decimal) != 0 ? 'D' : '-')}{((P & Interrupt) != 0 ? 'I' : '-')}{((P & Zero) != 0 ? 'Z' : '-')}{((P & Carry) != 0 ? 'C' : '-')}]\r\n";
    }
}
