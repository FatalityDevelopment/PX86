using System.Text;
using PX86;

namespace PX86.NESEmulator.CPU
{
    public unsafe sealed partial class CPU
    {
        // The 6502 keeps no frames: the stack page from SP up, read as return addresses
        // (JSR pushes the address of its last byte, so a return lands one past it).
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            trace.Append($"Addr={PC:X4} SP={SP:X2}\n");
            frames?.Add((0, PC, (uint)(0x100 | SP), 0));
            for (int sp = SP + 1; sp + 1 <= 0xFF; sp += 2)
            {
                byte* wram = bus.ram.WRAM;
                uint returnAddress = (uint)(wram[0x100 | sp] | wram[0x100 | (sp + 1)] << 8) + 1;
                trace.Append($"[{0x100 | sp:X4}] -> {returnAddress:X4}\n");
                frames?.Add((0, returnAddress, (uint)(0x100 | sp), 2));
            }
            return trace.ToString();
        }
    }
}
