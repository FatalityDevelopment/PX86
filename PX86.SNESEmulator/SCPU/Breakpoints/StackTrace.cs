using System.Text;
using PX86;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        // The 65816 keeps no frames: the bank-0 stack (WRAM) from S up, read as 16-bit returns
        // in the program bank (JSL frames read as one more byte, the bank, are not told apart).
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint s = GPr[S].u16;
            trace.Append($"Addr={Position:X6} S={s:X4}\n");
            frames?.Add((0, Position, s, 0));
            for (int depth = 0; depth < 16 && s + 2 < 0x2000; depth++, s += 2)
            {
                uint returnAddress = ((uint)*PBR << 16) | (uint)(RAM.WRAM[s + 1] | RAM.WRAM[s + 2] << 8) + 1;
                trace.Append($"[{s + 1:X4}] -> {returnAddress:X6}\n");
                frames?.Add((0, returnAddress, s + 1, 2));
            }
            return trace.ToString();
        }
    }
}
