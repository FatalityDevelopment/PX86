using PX86;

namespace PX86.GBCEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        //=================================================================== Exceptions
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        public string regDump() =>
            $"PC={runState->Address:X4} SP={SP:X4} A={GPr[A]:X2} F={GPr[F]:X2} B={GPr[B]:X2} C={GPr[C]:X2} " +
            $"D={GPr[D]:X2} E={GPr[E]:X2} H={GPr[H]:X2} L={GPr[L]:X2} IME={(IME ? 1 : 0)}\r\n";
    }
}
