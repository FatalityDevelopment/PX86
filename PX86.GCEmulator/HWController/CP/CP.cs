using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        public static ulong IssuedFifoBursts;
        public static ulong ConsumedFifoBursts;
        public static uint GatherCount
        {
            get => RAM.GX_FIFO_GATHER_COUNT[0];
            set => RAM.GX_FIFO_GATHER_COUNT[0] = value;
        }
        public static uint ReadPosition = 32;
        public static uint ListAddress;
        public static uint ListRemaining;
        // Derived vertex-array address state; not part of guest-visible CP registers.
        public static ulong VertexArrayRevision;
        public static ulong XFRevision;
        public static string LastError = string.Empty;
        public static void Reset()
        {
            Array.Clear(RAM.HW_REGS, 0, 0x68 / 4);
            Array.Clear(RAM.GX_WRITE_GATHER);
            Array.Clear(RAM.GX_READ_FIFO);
            Array.Clear(RAM.GX_CP_REGS);
            Array.Clear(RAM.GX_XF_REGS);
            Array.Clear(RAM.GX_VERTEX_FIFO);
            Array.Clear(RAM.GX_VERTEX_RECORDS);
            Array.Clear(vertexFormats);
            VertexArrayRevision++;
            XFRevision++;
            VertexCount = 0;
            GatherCount = 0;
            IssuedFifoBursts = ConsumedFifoBursts = 0;
            ReadPosition = 32;
            ListAddress = ListRemaining = 0;
            Packet = default;
            RAM.HW_REGS[STATUS_CONTROL] = 0x000C0000;
            LastError = string.Empty;
            PI.ClearInterrupt(PI.IRQ.CP);
        }

        public static ushort ReadStatus()
        {
            uint control = RAM.HW_REGS[STATUS_CONTROL] & 0x3F;
            uint distance = RAM.HW_REGS[FIFO_DISTANCE];
            uint status = 0;
            if (distance > RAM.HW_REGS[HIGH_WATERMARK]) status |= 1;
            if (distance < RAM.HW_REGS[LOW_WATERMARK]) status |= 2;
            if ((control & 2) != 0 && RAM.HW_REGS[FIFO_READ] == RAM.HW_REGS[FIFO_BREAKPOINT]) status |= 16;
            if (distance == 0 || (control & 1) == 0 || (status & 16) != 0) status |= 4;
            if ((status & 4) != 0 && ReadPosition == 32 && ListRemaining == 0) status |= 8;
            RAM.HW_REGS[STATUS_CONTROL] = (status << 16) | control;
            bool requestInterrupt = (control & 1) != 0 &&
                (((status & 3) & (control >> 2)) != 0 ||
                 ((status & 16) != 0 && (control & 32) != 0));
            // FIFO write-gather can reach this status path once per 32 bytes.
            // A repeated interrupt level is not a new interrupt event. Only
            // touch the PI interrupt latch if the requested level differs
            // from the current latch; PI status clear can independently
            // change that latch, so compare its actual bit, not old CP status.
            bool latched = (RAM.HW_REGS[PI.INTSR] & (1u << (int)PI.IRQ.CP)) != 0;
            if (requestInterrupt != latched)
            {
                if (requestInterrupt) PI.SetInterrupt(PI.IRQ.CP);
                else PI.ClearInterrupt(PI.IRQ.CP);
            }
            return (ushort)status;
        }
    }
}
