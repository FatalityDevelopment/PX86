using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class SI
    {
        public static readonly Controller[] Controllers = [new() { Connected = true }, new(), new(), new()];
        public static ulong RemainingCycles;
        public static uint TransferControl;
        public static uint TransferCommand;
        public static ulong PollCycles;
        public static ulong PollField;
        public static uint PollCount;
        // SI input words form one atomic report. Reading the high word locks
        // both visible words until the guest reads the low word. New hardware
        // polls may complete into the second buffer while the pair is locked.
        private static readonly bool[] InputLocked = new bool[4];
        private static readonly bool[] QueuedValid = new bool[4];
        private static readonly uint[] QueuedHigh = new uint[4];
        private static readonly uint[] QueuedLow = new uint[4];

        private static void PublishInput(int channel, uint high, uint low)
        {
            if (InputLocked[channel])
            {
                QueuedHigh[channel] = high;
                QueuedLow[channel] = low;
                QueuedValid[channel] = true;
                return;
            }
            int index = BASE + channel * 3;
            RAM.HW_REGS[index + 1] = high;
            RAM.HW_REGS[index + 2] = low;
            RAM.HW_REGS[STATUS] |= 0x20000000u >> (channel * 8);
        }
        public static void Reset()
        {
            Array.Clear(RAM.HW_REGS, BASE, 0x100 / 4);
            RemainingCycles = PollCycles = PollField = 0;
            TransferControl = TransferCommand = PollCount = 0;
            RAM.HW_REGS[POLL] = 492u << 16; // SI X reset interval, in video lines.
            Array.Clear(InputLocked);
            Array.Clear(QueuedValid);
            Array.Clear(QueuedHigh);
            Array.Clear(QueuedLow);
            foreach (Controller controller in Controllers)
            {
                controller.Mode = 3;
                controller.Motor = 0;
                controller.OriginPending = 1;
                controller.Origin = 0x0000808080800000;
            }
            PI.ClearInterrupt(PI.IRQ.SI);
        }

        public static void WriteControl(uint value)
        {
            uint current = RAM.HW_REGS[CONTROL];
            current = (current & 0xB0000001 & ~(value & 0x80000000)) | (value & 0x487F7F06);
            if ((RAM.HW_REGS[STATUS] & 0x20202020) != 0) current |= 0x10000000;
            else current &= ~0x10000000u;
            if ((value & 1) != 0 && RemainingCycles == 0)
            {
                current = (current & ~0x20000000u) | 1;
                TransferControl = value & 0x007F7F06;
                TransferCommand = RAM.HW_REGS[BUFFER];
                uint output = (value >> 16) & 127, input = (value >> 8) & 127;
                if (output == 0) output = 128;
                if (input == 0) input = 128;
                // Console bits occupy 5 us; controller bits occupy 4 us. Include
                // both stop bits. Absent devices expire after the reply timeout.
                RemainingCycles = ((ulong)output * 8 + 1) * 2430 +
                    (Controllers[(value >> 1) & 3].Connected ? ((ulong)input * 8 + 1) * 1944 : 31590);
            }
            RAM.HW_REGS[CONTROL] = current;
            if (((current >> 1) & current & 0x48000000) != 0) PI.SetInterrupt(PI.IRQ.SI);
            else PI.ClearInterrupt(PI.IRQ.SI);
        }


        // SICnOUTBUF has a second hardware-owned output register. Normally a
        // written command transfers immediately; VBCPYn requests vblank copy.
        public static void WriteOutput(int channel, uint value)
        {
            RAM.HW_REGS[BASE + channel * 3] = value & 0x00FFFFFF;
            RAM.HW_REGS[STATUS] |= 0x10000000u >> (channel * 8);
            if ((RAM.HW_REGS[POLL] & (0x08u >> channel)) == 0)
                CopyOutput(channel);
        }

        private static void CopyOutput(int channel)
        {
            uint command = RAM.HW_REGS[BASE + channel * 3];
            Controller controller = Controllers[channel];
            if (!controller.Connected)
                RAM.HW_REGS[STATUS] |= 0x08000000u >> (channel * 8);
            else if ((command >> 16) == 0x40)
            {
                controller.Motor = command & 3;
                if ((RAM.HW_REGS[POLL] & (0x80u >> channel)) == 0)
                    controller.Mode = (command >> 8) & 7;
            }
            RAM.HW_REGS[STATUS] &= ~(0x10000000u >> (channel * 8));
        }

        public static void WriteStatus(uint value)
        {
            RAM.HW_REGS[STATUS] &= ~(value & 0x0F0F0F0F);
            if ((value & 0x80000000) == 0) return;
            for (int channel = 0; channel < 4; channel++)
                CopyOutput(channel);
            RAM.HW_REGS[STATUS] &= ~0x80000000u;
        }

        public static uint ReadInput(int channel, int word)
        {
            uint answer = RAM.HW_REGS[BASE + channel * 3 + word];
            if (channel == 0 && SystemMetrics.Enabled)
            {
                if (word == 1)
                {
                    SystemMetrics.SiHighReads++;
                    SystemMetrics.SiLastHigh = answer;
                }
                else SystemMetrics.SiLowReads++;
            }
            if (word == 1) InputLocked[channel] = true;
            // The guest has consumed the button-bearing half of the report.
            // Polling itself must not discard events before they are observed.
            if (word == 1)
            {
                long acknowledged = unchecked((long)((ulong)(answer & 0xFFFF0000u) << 32));
                Interlocked.And(ref Controllers[channel].PendingButtons, ~acknowledged);
            }
            if (word == 1) RAM.HW_REGS[STATUS] &= ~(0x20000000u >> (channel * 8));
            if (word == 2)
            {
                InputLocked[channel] = false;
                if (QueuedValid[channel])
                {
                    QueuedValid[channel] = false;
                    PublishInput(channel, QueuedHigh[channel], QueuedLow[channel]);
                }
            }
            uint control = RAM.HW_REGS[CONTROL];
            if ((RAM.HW_REGS[STATUS] & 0x20202020) == 0) control &= ~0x10000000u;
            RAM.HW_REGS[CONTROL] = control;
            if (((control >> 1) & control & 0x48000000) != 0) PI.SetInterrupt(PI.IRQ.SI);
            else PI.ClearInterrupt(PI.IRQ.SI);
            return answer;
        }
    }
}
