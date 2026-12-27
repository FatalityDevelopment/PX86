using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class PI
    {
        public static void Reset()
        {
            RAM.HW_REGS[INTSR] = 0x00010000; // Reset switch released (active low).
            RAM.HW_REGS[INTMR] = 0;
            RAM.HW_REGS[FIFO_BASE] = 0;
            RAM.HW_REGS[FIFO_END] = 0;
            RAM.HW_REGS[FIFO_WRITE] = 0;
            RAM.HW_REGS[RESET_CODE] = 0; // Cold reset.
            RAM.HW_REGS[REVISION] = FLIPPER_REV_C;
            HWController.Gekko.InterruptPending = false;
        }

        public static void SetInterrupt(IRQ source)
        {
            RAM.HW_REGS[INTSR] |= 1u << (int)source;
            HWController.Gekko.InterruptPending = (RAM.HW_REGS[INTSR] & RAM.HW_REGS[INTMR]) != 0;
        }

        public static void ClearInterrupt(IRQ source)
        {
            RAM.HW_REGS[INTSR] &= ~(1u << (int)source);
            HWController.Gekko.InterruptPending = (RAM.HW_REGS[INTSR] & RAM.HW_REGS[INTMR]) != 0;
        }

        public static void WriteStatus(uint value)
        {
            RAM.HW_REGS[INTSR] &= ~value;
            HWController.Gekko.InterruptPending = (RAM.HW_REGS[INTSR] & RAM.HW_REGS[INTMR]) != 0;
        }

        public static void WriteMask(uint value)
        {
            RAM.HW_REGS[INTMR] = value;
            HWController.Gekko.InterruptPending = (RAM.HW_REGS[INTSR] & value) != 0;
        }

        public static void WriteReset(uint value)
        {
            RAM.HW_REGS[RESET_CODE] = value;
            if ((value & 4) == 0)
            {
                // The active-low DVD reset line resets the drive processor.
                // The inserted disc and DI bus registers retain their state.
                DI.DriveError = 0;
                DI.ResetStream(false);
                DI.DriveStatus = DI.Disc == null ? 1u : 5u; // Cover open / disc ID not read.
            }
        }
    }
}
