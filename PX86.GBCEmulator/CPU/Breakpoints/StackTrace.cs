using System.Text;
using PX86;

namespace PX86.GBCEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        // The SM83 keeps no frames: the words from SP up, read as return addresses.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            StringBuilder trace = new();
            trace.Append($"Addr={runState->Address:X4} SP={SP:X4}\n");
            frames?.Add((0, runState->Address, SP, 0));
            for (int depth = 0, sp = SP; depth < 16 && sp + 1 <= 0xFFFE; depth++, sp += 2)
            {
                uint returnAddress = (uint)(bus.Read((ushort)sp, true) | bus.Read((ushort)(sp + 1), true) << 8);
                trace.Append($"[{sp:X4}] -> {returnAddress:X4}\n");
                frames?.Add((0, returnAddress, (uint)sp, 2));
            }
            return trace.ToString();
        }
    }
}
