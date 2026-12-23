using System.Text;
using PX86;
using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        // ARM code keeps no frame chain: LR, then the work-RAM words from SP up that hold
        // addresses of executable memory (candidate saved return addresses).
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            uint sp = GPr[SP].u32;
            trace.Append($"Addr={runState->Address:X8} SP={sp:X8} LR={GPr[LR].u32:X8}\n");
            frames?.Add((0, runState->Address, sp, 0));
            frames?.Add((0, GPr[LR].u32 & ~1u, sp, 0));
            for (int depth = 0; depth < 64; depth++, sp += 4)
            {
                byte* memory = (sp >> 24) == 2 ? RAM.EWRAM + (sp & 0x3FFFC) : (sp >> 24) == 3 ? RAM.IWRAM + (sp & 0x7FFC) : null;
                if (memory == null) break;
                uint word = *(uint*)memory;
                if (BreakpointAt(word & ~1u) == null) continue;
                trace.Append($"[{sp:X8}] -> {word & ~1u:X8}\n");
                frames?.Add((0, word & ~1u, sp, 4));
            }
            return trace.ToString();
        }
    }
}
