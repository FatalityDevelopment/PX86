using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class DI
    {
        public static GCM? Disc;
        public static uint DriveError;
        public static uint DriveStatus;
        public static ulong RemainingCycles;
        public static uint PendingCommand;
        public static uint PendingAddress;
        public static uint PendingLength;
        public static uint PendingReadLength;
        public static ulong PendingOffset;
        public static string LastError = string.Empty;
        // Host I/O staging only, not a guest memory backing. One optical transfer
        // chunk is converted to main RAM's big-endian numeric words on completion.
        private static readonly byte[] transfer = new byte[0x8000];
        public static void Reset()
        {
            Array.Clear(RAM.HW_REGS, STATUS, 10);
            RAM.HW_REGS[COVER] = Disc == null ? 1u : 0u;
            RAM.HW_REGS[CONFIG] = 1;
            DriveStatus = Disc == null ? 3u : 0u;
            DriveError = 0;
            RemainingCycles = 0;
            PendingCommand = PendingAddress = PendingLength = 0;
            PendingReadLength = 0;
            PendingOffset = 0;
            ResetStream(false);
            LastError = string.Empty;
            PI.ClearInterrupt(PI.IRQ.DI);
        }

        // A hot swap leaves the drive as it is: only what it reads changes.
        public static bool SetDisc(string path, bool hotSwap = false)
        {
            GCM? next = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(path))
                    next = new GCM(path);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                LastError = error.Message;
                return false;
            }
            Disc?.Dispose();
            Disc = next;
            LastError = string.Empty;
            streamDataOffset = -1;
            if (hotSwap) return true;
            ResetStream(false);
            RemainingCycles = 0;
            if ((RAM.HW_REGS[CONTROL] & 1) != 0)
            {
                RAM.HW_REGS[CONTROL] &= ~1u;
                RAM.HW_REGS[STATUS] |= 4;
                DriveError = 0x062800;
            }
            DriveStatus = next == null ? 1u : 2u;
            RAM.HW_REGS[COVER] = (RAM.HW_REGS[COVER] & 2) | 4u | (next == null ? 1u : 0u);
            if (((RAM.HW_REGS[STATUS] >> 1) & RAM.HW_REGS[STATUS] & 0x2A) != 0 ||
                ((RAM.HW_REGS[COVER] >> 1) & RAM.HW_REGS[COVER] & 2) != 0)
                PI.SetInterrupt(PI.IRQ.DI);
            else
                PI.ClearInterrupt(PI.IRQ.DI);
            return true;
        }

        public static void WriteStatus(uint value)
        {
            RAM.HW_REGS[STATUS] = (RAM.HW_REGS[STATUS] & 0x54 & ~(value & 0x54)) | (value & 0x2A);
            if ((value & 1) != 0 && (RAM.HW_REGS[CONTROL] & 1) != 0)
            {
                RemainingCycles = 0;
                RAM.HW_REGS[CONTROL] &= ~1u;
                RAM.HW_REGS[STATUS] |= 0x40;
            }
            if (((RAM.HW_REGS[STATUS] >> 1) & RAM.HW_REGS[STATUS] & 0x2A) != 0 ||
                ((RAM.HW_REGS[COVER] >> 1) & RAM.HW_REGS[COVER] & 2) != 0)
                PI.SetInterrupt(PI.IRQ.DI);
            else
                PI.ClearInterrupt(PI.IRQ.DI);
        }

        public static void WriteCover(uint value)
        {
            RAM.HW_REGS[COVER] = (RAM.HW_REGS[COVER] & 5 & ~(value & 4)) | (value & 2);
            if (((RAM.HW_REGS[STATUS] >> 1) & RAM.HW_REGS[STATUS] & 0x2A) != 0 ||
                ((RAM.HW_REGS[COVER] >> 1) & RAM.HW_REGS[COVER] & 2) != 0)
                PI.SetInterrupt(PI.IRQ.DI);
            else
                PI.ClearInterrupt(PI.IRQ.DI);
        }

        public static void StartCommand(uint control)
        {
            if ((RAM.HW_REGS[CONTROL] & 1) != 0)
                return;
            RAM.HW_REGS[CONTROL] = control & 7;
            if ((control & 1) == 0)
                return;
            PendingCommand = RAM.HW_REGS[COMMAND0];
            PendingAddress = RAM.HW_REGS[DMA_ADDRESS];
            PendingLength = RAM.HW_REGS[DMA_LENGTH];
            PendingReadLength = RAM.HW_REGS[COMMAND2];
            PendingOffset = (ulong)RAM.HW_REGS[COMMAND1] << 2;
            // Delayed completion in Gekko cycles. The initial model uses a fixed
            // command latency and 3 MB/s transfer rate; seek/buffer timing remains
            // separate from command semantics and can be refined without MMIO changes.
            RemainingCycles = 4860;
            if ((PendingCommand >> 24) == 0xA8)
                RemainingCycles += (ulong)PendingLength * 162;
        }

        public static void Dispose()
        {
            Disc?.Dispose();
            Disc = null;
        }
    }
}
