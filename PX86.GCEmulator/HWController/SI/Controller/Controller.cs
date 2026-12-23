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

        // Host pads in the four controller ports (Controllers input mode); the keyboard drives port 1 otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.GameCube.Console, PX86.Menus.ConsoleSettings.GameCube.Pad);
        // Button bits for each layout control, in GameCube.Pad order; the sticks and triggers are analog.
        private static readonly uint[] PadBits = [0x0100, 0x0200, 0x0400, 0x0800, 0x0010, 0x1000, 0x0008, 0x0004, 0x0001, 0x0002];
        private const int StickUp = 10, StickDown = 11, StickLeft = 12, StickRight = 13;
        private const int CUp = 14, CDown = 15, CLeft = 16, CRight = 17, TriggerL = 18, TriggerR = 19;

        // Plugs each port as the input mode says and publishes the polled pads, in the
        // same snapshot form the keyboard writes. Called where SI samples its ports.
        internal static void SyncPads(Controller[] controllers)
        {
            bool active = Pads.Active;
            for (int port = 0; port < controllers.Length; port++)
                controllers[port].Connected = active ? Pads.Connected(port) : port == 0;
            if (!active) return;
            Pads.Poll();
            for (int port = 0; port < controllers.Length; port++)
                if (controllers[port].Connected) controllers[port].PublishPad(port);
        }

        private void PublishPad(int port)
        {
            ushort buttons = (ushort)Pads.Buttons(port, PadBits);
            // The digital L/R switches close at the end of the analog travel.
            if (Pads.Value(port, TriggerL) >= 0.95f) buttons |= 0x40;
            if (Pads.Value(port, TriggerR) >= 0.95f) buttons |= 0x20;
            ulong snapshot = ((ulong)buttons << 48) |
                ((ulong)Pads.AxisByte(port, StickLeft, StickRight) << 40) | ((ulong)Pads.AxisByte(port, StickDown, StickUp) << 32) |
                ((ulong)Pads.AxisByte(port, CLeft, CRight) << 24) | ((ulong)Pads.AxisByte(port, CDown, CUp) << 16) |
                ((ulong)Pads.LevelByte(port, TriggerL) << 8) | Pads.LevelByte(port, TriggerR);
            ulong previous = unchecked((ulong)Volatile.Read(ref State));
            ulong newlyPressed = (snapshot & ~previous) & 0xFFFF000000000000UL;
            if (newlyPressed != 0)
                Interlocked.Or(ref PendingButtons, unchecked((long)newlyPressed));
            Volatile.Write(ref State, unchecked((long)snapshot));
        }

        // Controls a debugger holds (CDP Input), in this report's own bits: InjectedMask
        // overrides them with InjectedValue.
        internal long InjectedMask, InjectedValue;

        public void Read(out uint high, out uint low)
        {
            // SI hardware polling is not the guest consuming a report. Keep
            // short host presses latched until the guest actually reads INBUFH
            // (or finishes a direct SI controller transaction).
            ulong pressed = unchecked((ulong)Volatile.Read(ref PendingButtons));
            ulong input = unchecked((ulong)Volatile.Read(ref State)) | pressed;
            ulong injected = unchecked((ulong)Volatile.Read(ref InjectedMask));
            if (injected != 0) input = (input & ~injected) | (unchecked((ulong)Volatile.Read(ref InjectedValue)) & injected);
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
