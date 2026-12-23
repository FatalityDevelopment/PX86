namespace PX86.N64Emulator.HWController
{
    // Joybus standard controller buttons and signed analog-stick axes.
    public sealed class Controller
    {
        public const ushort A = 0x8000, B = 0x4000, Z = 0x2000, Start = 0x1000;
        public const ushort Up = 0x0800, Down = 0x0400, Left = 0x0200, Right = 0x0100;
        public const ushort L = 0x0020, R = 0x0010;
        public const ushort CUp = 0x0008, CDown = 0x0004, CLeft = 0x0002, CRight = 0x0001;

        // Buttons in the low 16 bits, analog X and Y in the high bytes (written by the input thread).
        public volatile int State;
        public readonly Keyboard keyboard;

        public Controller()
        {
            keyboard = new Keyboard(this);
        }

        public void SetState(ushort buttons, sbyte analogX, sbyte analogY)
        {
            State = buttons | ((byte)analogX << 16) | ((byte)analogY << 24);
        }
        public void Reset() => State = 0;

        // Host pads in the four controller ports (Controllers input mode); the keyboard drives port 1 otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.Nintendo64.Console, PX86.Menus.ConsoleSettings.Nintendo64.Pad);
        // Button bits for each layout control, in Nintendo64.Pad order (the stick directions have none).
        private static readonly uint[] PadBits = [A, B, Z, Start, L, R, CUp, CDown, CLeft, CRight, Up, Down, Left, Right];
        private const int StickUp = 14, StickDown = 15, StickLeft = 16, StickRight = 17;

        public bool PortConnected(int port) => Pads.Active ? Pads.Connected(port) : port == 0;

        // Controls a debugger holds on port 1 (CDP Input), in the State layout: the mask in the high
        // half, their values in the low. LastState is what the port reported last, for it to read.
        private long injected;
        internal volatile int LastState;
        internal void Inject(int mask, int value) => Interlocked.Exchange(ref injected, (long)mask << 32 | (uint)value);

        public int PortState(int port)
        {
            int state = HostState(port);
            if (port != 0) return state;
            long held = Interlocked.Read(ref injected);
            int mask = (int)(held >> 32);
            return LastState = state & ~mask | (int)held & mask;
        }

        // A port's state in the State layout. The stick reaches 80 units, as the keyboard's does.
        private int HostState(int port)
        {
            if (!Pads.Active) return port == 0 ? State : 0;
            Pads.Poll();
            int x = (int)MathF.Round(Pads.Axis(port, StickLeft, StickRight) * 80f);
            int y = (int)MathF.Round(Pads.Axis(port, StickDown, StickUp) * 80f);
            return (int)Pads.Buttons(port, PadBits) | ((byte)(sbyte)x << 16) | ((byte)(sbyte)y << 24);
        }
    }
}
