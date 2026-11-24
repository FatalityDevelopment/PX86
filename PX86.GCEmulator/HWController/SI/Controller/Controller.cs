namespace PX86.GCEmulator.HWController
{
    public sealed class Controller
    {
        // Atomic host-input snapshot: buttons, stick X/Y, C-stick X/Y, L/R.
        // Each field occupies its wire byte; buttons are active high. This is
        // host input, not guest RAM, and is sampled only by the controller bus.
        public long State = 0x0000808080800000;
        // Host button transitions remain available until SI samples the pad.
        // This prevents short keypresses disappearing between slow guest polls.
        public long PendingButtons;
        public bool Connected;
        public uint Mode = 3;
        public uint Motor;
        public uint OriginPending = 1;
        public ulong Origin = 0x0000808080800000;
        public readonly Keyboard keyboard;

        public Controller()
        {
            keyboard = new Keyboard(this);
        }

        public void Read(out uint high, out uint low)
        {
            // SI hardware polling is not the guest consuming a report. Keep
            // short host presses latched until the guest actually reads INBUFH
            // (or finishes a direct SI controller transaction).
            ulong pressed = unchecked((ulong)Volatile.Read(ref PendingButtons));
            ulong input = unchecked((ulong)Volatile.Read(ref State)) | pressed;
            high = ((uint)(input >> 32) & 0x1F7FFFFF) | 0x00800000 | (OriginPending << 29);
            uint cx = (uint)(input >> 24) & 255, cy = (uint)(input >> 16) & 255;
            uint left = (uint)(input >> 8) & 255, right = (uint)input & 255;
            uint a = (input & (1UL << 56)) != 0 ? 255u : 0;
            uint b = (input & (1UL << 57)) != 0 ? 255u : 0;
            switch (Mode)
            {
                case 1:
                    low = ((cx >> 4) << 28) | ((cy >> 4) << 24) | (left << 16) | (right << 8) | (a & 0xF0) | (b >> 4);
                    break;
                case 2:
                    low = ((cx >> 4) << 28) | ((cy >> 4) << 24) | ((left >> 4) << 20) | ((right >> 4) << 16) | (a << 8) | b;
                    break;
                case 3:
                    low = (uint)input;
                    break;
                case 4:
                    low = (cx << 24) | (cy << 16) | (a << 8) | b;
                    break;
                default:
                    low = (cx << 24) | (cy << 16) | ((left >> 4) << 12) | ((right >> 4) << 8) | (a & 0xF0) | (b >> 4);
                    break;
            }
        }
    }
}
