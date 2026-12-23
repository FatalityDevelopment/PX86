using PX86;

namespace PX86.SNESEmulator.GSU
{
    public unsafe partial class GSUProcessor
    {
        // The GSU has no stack: its PC and the link register (R11) the LINK opcode sets.
        public string StackTrace() => $"Addr={Position:X6} R11={GPr[11].u16:X4}\n";

        public string regDump()
        {
            string ret = $"PBR={programBank:X2} SFR={status:X4}\r\n";
            for (int i = 0; i < 16; i++)
                ret += $"R{i,-2}={GPr[i].u16:X4}" + ((i & 3) == 3 ? "\r\n" : "  ");
            return ret;
        }
    }
}
