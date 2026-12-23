namespace PX86.NESEmulator.HWController
{
    public sealed partial class Controller
    {
        public const byte A = 1, B = 2, Select = 4, Start = 8, Up = 16, Down = 32, Left = 64, Right = 128;
        internal readonly byte[] buttons = new byte[2];
        private readonly byte[] shift = new byte[2];
        private bool strobe;
        // Zapper signals use D3 (active-low light) and D4 (trigger) on both ports.
        // Mouse updates arrive on the window thread; PPU light timing runs on the NES thread.
        private volatile int zapperX = -1, zapperY = -1;
        private int lightDots, triggerDots;
        private volatile bool zapperEnabled;
        public bool ZapperEnabled { get => zapperEnabled; set => zapperEnabled = value; }
        public int ZapperX => zapperX;
        public int ZapperY => zapperY;

        public void AimZapper(int x, int y)
        {
            zapperX = x;
            zapperY = y;
        }

        public void PullZapperTrigger()
        {
            if (ZapperEnabled)
                System.Threading.Volatile.Write(ref triggerDots, 341 * 262 * 6);
        }

        public void ReleaseZapper()
        {
            zapperX = zapperY = -1;
            System.Threading.Volatile.Write(ref triggerDots, 0);
            lightDots = 0;
        }

        public void TickZapper()
        {
            if (lightDots > 0) lightDots--;
            if (triggerDots > 0) triggerDots--;
        }

        public void SenseZapperLight() { lightDots = 341 * 20; }

        public readonly Keyboard keyboard;
        public Controller() { keyboard = new Keyboard(this); }

        // Host pads in the two controller ports (Controllers input mode); the keyboard drives them otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.Nintendo.Console, PX86.Menus.ConsoleSettings.Nintendo.Pad);
        // Pad bits for each layout control, in Nintendo.Pad order.
        private static readonly uint[] PadBits = [A, B, Select, Start, Up, Down, Left, Right];
        // Buttons a debugger holds (CDP Input), as pad bits: InjectedMask overrides the host's with
        // InjectedPressed.
        internal readonly int[] InjectedMask = new int[2], InjectedPressed = new int[2];

        internal void Inject(int port, int mask, int pressed)
        {
            Volatile.Write(ref InjectedPressed[port], pressed);
            Volatile.Write(ref InjectedMask[port], mask);
        }

        // What a port holds, the debugger's part included.
        internal byte Live(int port)
        {
            int held = Pads.Active ? (int)Pads.Buttons(port, PadBits) : buttons[port], mask = Volatile.Read(ref InjectedMask[port]);
            return (byte)((held & ~mask) | (Volatile.Read(ref InjectedPressed[port]) & mask));
        }

        public void SetButtons(int port, byte value) => buttons[port] = value;
        public void Reset() { Array.Clear(buttons); Array.Clear(InjectedMask); Array.Clear(InjectedPressed); Array.Clear(shift); strobe = false; ReleaseZapper(); }
        public void Write(byte value)
        {
            bool next = (value & 1) != 0;
            if (next || strobe) { Pads.Poll(); shift[0] = Live(0); shift[1] = Live(1); }
            strobe = next;
        }
        public byte Read(int port)
        {
            if (strobe) { Pads.Poll(); shift[port] = Live(port); }
            byte result = (byte)(shift[port] & 1);
            if (!strobe) shift[port] = (byte)((shift[port] >> 1) | 0x80);
            result |= 0x40;
            if (ZapperEnabled)
            {
                // Light detection is active low, and persists after the CRT beam passes.
                if (lightDots == 0) result |= 0x08;
                if (System.Threading.Volatile.Read(ref triggerDots) > 0) result |= 0x10;
            }
            return result;
        }
    }
}
