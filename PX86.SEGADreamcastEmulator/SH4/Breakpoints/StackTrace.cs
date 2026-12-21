using System.Text;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        private bool ReadCode(uint address, out uint opcode)
        {
            opcode = 0;
            if (!ExecutionSlot(address, out int region, out int index)) return false;
            opcode = region switch
            {
                TLB.REGION_BIOS => tlb.physical[0x00000].mem16[index], TLB.REGION_FLASH => tlb.physical[0x00200].mem16[index],
                TLB.REGION_MAIN_RAM => tlb.physical[0x0C000].mem16[index], _ => tlb.physical[0x00800].mem16[index]
            };
            return true;
        }

        // Callers of the running code. Each routine's prologue (the pushes and stack adjustments
        // before PC) gives its frame, and where in it PR was saved.
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            if (runState == null || GPr == null)
                return string.Empty;

            StringBuilder trace = new();
            HashSet<(uint PC, uint SP)> visited = [];
            uint pc = Position, sp = GPr[R15].u32, returnAddress = GPr[PR].u32;
            int remainingInstructions = 65536;

            for (int depth = 0; depth < 1024 && visited.Add((pc, sp)); depth++)
            {
                // Back to the routine's start: after the previous routine's RTS or JMP and its slot.
                uint entry = pc & ~1u;
                while (remainingInstructions-- > 0 && ReadCode(entry - 4, out uint previous) &&
                    previous != 0x000B && (previous & 0xF0FF) != 0x402B)
                    entry -= 2;

                // Forward over the prologue. Only opcodes before PC have run.
                uint size = 0;
                int saved = -1;
                for (uint at = entry; at < pc && at < entry + 128 && ReadCode(at, out uint opcode); at += 2)
                {
                    if (opcode == 0x4F22) { size += 4; saved = (int)size; }                          // STS.L PR,@-R15
                    else if ((opcode & 0xFF0F) is 0x2F06 or 0xFF0B) size += 4;                       // MOV.L / FMOV.S @-R15
                    else if ((opcode & 0xFF80) == 0x7F80) size += (uint)-(sbyte)opcode;              // ADD #-imm,R15
                    else if ((opcode & 0xFF00) is 0x8900 or 0x8B00 || (opcode & 0xF0FF) == 0x400B || (opcode & 0xF000) == 0xB000)
                        break;
                }
                frames?.Add((entry, pc, sp, size));
                trace.AppendLine($"#{depth:D2} PC={pc:X8} Function={entry:X8} SP={sp:X8} Size={size:X}");

                uint caller = returnAddress;
                if (saved >= 0)
                {
                    uint slot = (sp + size - (uint)saved) & 0x1FFFFFFFu;
                    if (slot - 0x0C000000u >= 0x04000000u) break;
                    caller = RAM.MAIN_RAM[(slot & (RAM.SIZE_MAIN_RAM - 1)) >> 2];
                }
                else if (depth != 0)
                    break;
                if (!ReadCode(caller, out _)) break;
                sp += size;
                pc = caller;
            }
            return trace.ToString();
        }
    }
}
