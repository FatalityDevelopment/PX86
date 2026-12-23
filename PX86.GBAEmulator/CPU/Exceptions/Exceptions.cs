using PX86;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        //=================================================================== Exceptions
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        public string regDump()
        {
            string ret = $"PC={runState->Address:X8} CPSR={*CPSR:X8}\r\n";
            for (int i = 0; i < 16; i++)
                ret += $"R{i,-2}={GPr[i].u32:X8}" + ((i & 3) == 3 ? "\r\n" : "  ");
            return ret;
        }
    }
}
