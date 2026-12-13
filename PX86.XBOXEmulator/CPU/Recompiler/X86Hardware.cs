using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private static nint CompileNative(bool tail, bool split = false, bool step = false)
        {
            int result = Compile(state->PC, tail, out nint entry, split, step);
            state->Status = result;
            return result < 0 ? 0 : entry;
        }

        [UnmanagedCallersOnly]
        private static nint Recompile()
        {
            RefreshCompileContext();
            if (state->CompileMode == 1) return CompileNative(true, split: true);
            if (state->CompileMode == 2) return CompileNative(true, step: true);
            uint pc = state->PC;
            // The chain also enters this cold path on a missing instruction
            // translation. Refill that translation before deciding whether
            // code is absent. A TLB miss is not a native compilation miss.
            if (unchecked(pc - cpu.CSBase) <= cpu.CSLimit &&
                cpu.memory.TranslateLinear(pc, false, out _) >= 0)
            {
                uint physical = cpu.memory.PhysicalCodeAddress(pc);
                if (physical < RAM.SIZE_RAM || physical >= RAM.FLASH_BASE && cpu.FirmwareMode && cpu.HasROM)
                {
                    Assembly.ICacheEntry* head = PhysicalICache(physical);
                    if (head != null && head->virtualPC == pc && head->x86DelegatePtr != 0)
                    {
                        SelectCache(pc, physical);
                        state->Status = 0;
                        TranslationRelinks++;
                        return head->x86DelegatePtr;
                    }
                    if (ReuseCFGSection(pc, physical, out nint section))
                    {
                        state->Status = 0;
                        return section;
                    }
                }
            }
            return CompileNative(false);
        }

    }
}
