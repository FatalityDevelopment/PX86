using PX86;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        public string regDump()
        {
            string ret = $"PC={(ulong)runState->GlobalIndex << 2:X16}\r\n";
            for (int i = 0; i < 32; i++)
                ret += $"{VR4300.GetRegStr(i),-4} {GPr[i].u64:X16}" + ((i & 1) == 1 ? "\r\n" : "    ");
            return ret + $"HI   {HIlo[0].u64:X16}    LO   {HIlo[1].u64:X16}\r\n";
        }
    }
}
