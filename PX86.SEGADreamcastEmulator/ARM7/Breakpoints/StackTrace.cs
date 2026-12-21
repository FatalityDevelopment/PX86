using System.Text;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        // Callers of the running code: the link register, then the stack's words that follow a BL.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            if (runState == null || GPr == null)
                return string.Empty;

            StringBuilder trace = new();
            uint sp = GPr[SP].u32;
            int depth = 0;
            void Frame(uint pc, uint at)
            {
                frames?.Add((0, pc, at, 0));
                trace.AppendLine($"#{depth++:D2} PC={pc:X8} SP={at:X8}");
            }
            bool Returns(uint address) => address >= 4 && address < RAM.SIZE_AICA_RAM && (address & 3) == 0 &&
                (RAM.AICA_RAM[(address - 4) >> 2] & 0x0F000000u) == 0x0B000000u;

            Frame(Position, sp);
            if (Returns(GPr[LR].u32)) Frame(GPr[LR].u32, sp);
            for (uint at = sp & ~3u; at < sp + 1024 && at <= RAM.SIZE_AICA_RAM - 4; at += 4)
            {
                uint word = RAM.AICA_RAM[at >> 2];
                if (word != GPr[LR].u32 && Returns(word)) Frame(word, at);
            }
            return trace.ToString();
        }
    }
}
