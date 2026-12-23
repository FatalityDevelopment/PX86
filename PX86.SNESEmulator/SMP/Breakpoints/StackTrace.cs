using System.Text;
using PX86;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        // The SPC700 keeps no frames: the stack page ($01xx) from SP up, read as return addresses.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint sp = GPr[SP].u8;
            trace.Append($"Addr={GPr[PC].u16:X4} SP={sp:X2}\n");
            frames?.Add((0, GPr[PC].u16, 0x100 | sp, 0));
            for (int depth = 0; depth < 16 && sp + 2 <= 0xFF; depth++, sp += 2)
            {
                uint returnAddress = (uint)(RAM.ARAM[0x100 | (sp + 1)] | RAM.ARAM[0x100 | (sp + 2)] << 8);
                trace.Append($"[{0x100 | (sp + 1):X4}] -> {returnAddress:X4}\n");
                frames?.Add((0, returnAddress, 0x100 | (sp + 1), 2));
            }
            return trace.ToString();
        }
    }
}
