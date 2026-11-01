using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        public void ProcessException(int exception, ulong index, byte delaySlot)
        {
            ulong status = CPr[Status];
            bool refill = (exception & 0x100) != 0 && (status & 2) == 0;
            bool extended = (exception & 0x200) != 0;

            if ((status & 2) == 0)
            {
                CPr[EPC] = (delaySlot != 0 ? index - 1 : index) << 2;
                CPr[Cause] = (CPr[Cause] & ~0x80000000UL) | (delaySlot != 0 ? 0x80000000UL : 0);
            }

            CPr[Cause] = (CPr[Cause] & ~0x3000007cUL) | (uint)((exception & 0xff) << 2) |
                ((ulong)runState->ExceptionCoprocessor << 28);
            CPr[Status] = status | 2;
            *tlb.Mode = TLB.Kernel;

            ulong vector = refill ? (extended ? 0x80UL : 0UL) : 0x180UL;
            ulong target = ((status & 0x00400000) != 0
                ? 0xffffffffbfc00200UL : 0xffffffff80000000UL) + vector;

            runState->GlobalIndex = target >> 2;
            runState->BranchPending = 0;
            runState->SkipDelay = 0;
            runState->Redirect = 0;
            runState->Linked = 0;
            runState->ExecRAM = null;

            // Preserve the original single-cycle exception-entry accounting.
            if (++runState->CountPhase == 2)
            {
                runState->CountPhase = 0;
                CPr[Count] = unchecked((uint)(CPr[Count] + 1));
                if (CPr[Count] == CPr[Compare])
                    CPr[Cause] |= 0x8000;
            }
            CPr[Random] = CPr[Random] <= (CPr[Wired] & 31) ? 31 : CPr[Random] - 1;
        }
    }
}
