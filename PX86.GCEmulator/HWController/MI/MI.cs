using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class MI
    {
        public static void Reset()
        {
            Array.Clear(RAM.HW_REGS, BASE, SavedStateSize / 4);
            RAM.HW_REGS[PROTECTION] = 0x00FF0000; // All four regions permit reads and writes.
            PI.ClearInterrupt(PI.IRQ.MI);
        }

        public static void WriteInterrupt(uint value, uint mask)
        {
            // The high half contains enables; the low half acknowledges causes.
            uint current = RAM.HW_REGS[INTERRUPT];
            current = (current & ~(mask & 0x001F0000)) | (value & mask & 0x001F0000);
            current &= ~(value & mask & 0x1F);
            RAM.HW_REGS[INTERRUPT] = current;
            if (((current >> 16) & current & 0x1F) != 0)
                PI.SetInterrupt(PI.IRQ.MI);
            else
                PI.ClearInterrupt(PI.IRQ.MI);
        }
    }
}
