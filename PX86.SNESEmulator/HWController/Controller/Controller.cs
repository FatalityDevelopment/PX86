using System;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class Controller
    {
        public const ushort B = 0x0001;
        public const ushort Y = 0x0002;
        public const ushort Select = 0x0004;
        public const ushort Start = 0x0008;
        public const ushort Up = 0x0010;
        public const ushort Down = 0x0020;
        public const ushort Left = 0x0040;
        public const ushort Right = 0x0080;
        public const ushort A = 0x0100;
        public const ushort X = 0x0200;
        public const ushort L = 0x0400;
        public const ushort R = 0x0800;

        public readonly Keyboard keyboard;
        public readonly ushort[] Buttons = new ushort[2];
        public readonly ushort[] AutoResult = new ushort[4];
        private readonly ushort[] latched = new ushort[2];
        private readonly int[] position = new int[2];
        private bool strobe;

        public Controller()
        {
            keyboard = new Keyboard(this);
        }

        // Host pads in the two controller ports (Controllers input mode); the keyboard drives port 1 otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.SuperNintendo.Console, PX86.Menus.ConsoleSettings.SuperNintendo.Pad);
        // Pad bits for each layout control, in SuperNintendo.Pad order.
        private static readonly uint[] PadBits = [A, B, X, Y, L, R, Select, Start, Up, Down, Left, Right];
        // Buttons a debugger holds (CDP Input), as pad bits: InjectedMask overrides the host's with
        // InjectedPressed.
        internal readonly int[] InjectedMask = new int[2], InjectedPressed = new int[2];

        internal void Inject(int port, int mask, int pressed)
        {
            Volatile.Write(ref InjectedPressed[port], pressed);
            Volatile.Write(ref InjectedMask[port], mask);
        }

        // What a port holds, the debugger's part included.
        internal ushort Live(int port)
        {
            int held = Pads.Active ? (int)Pads.Buttons(port, PadBits) : Buttons[port], mask = Volatile.Read(ref InjectedMask[port]);
            return (ushort)((held & ~mask) | (Volatile.Read(ref InjectedPressed[port]) & mask));
        }
        public void Reset()
        {
            Array.Clear(Buttons);
            Array.Clear(InjectedMask);
            Array.Clear(InjectedPressed);
            Array.Clear(AutoResult);
            Array.Clear(latched);
            Array.Clear(position);
            strobe = false;
            keyboard.InputLost();
        }

        public int SetButtons(int port, ushort buttons)
        {
            if ((uint)port >= 2)
                return -2;

            Buttons[port] = buttons;
            return 0;
        }

        public int SetButton(int port, ushort button, bool pressed)
        {
            if ((uint)port >= 2)
                return -2;

            if (pressed)
                Buttons[port] |= button;
            else
                Buttons[port] &= (ushort)~button;

            return 0;
        }

        public void Write4016(byte value)
        {
            bool nextStrobe = (value & 1) != 0;

            if (strobe && !nextStrobe)
                Latch();

            strobe = nextStrobe;

            if (strobe)
                Latch();
        }

        public byte Read4016()
        {
            return ReadPort(0);
        }

        public byte Read4017()
        {
            return (byte)(ReadPort(1) | 0x1C);
        }

        public void AutoRead()
        {
            BeginAutoRead();
            Write4016(0);
            for (int bit = 0; bit < 16; bit++)
                ClockAutoRead();
        }

        internal void BeginAutoRead()
        {
            Array.Clear(AutoResult);
            Write4016(1);
        }

        internal void ClockAutoRead()
        {
            AutoResult[0] = (ushort)((AutoResult[0] << 1) | ReadPort(0));
            AutoResult[1] = (ushort)((AutoResult[1] << 1) | ReadPort(1));
        }

        private void Latch()
        {
            Pads.Poll();
            latched[0] = Live(0);
            latched[1] = Live(1);
            position[0] = 0;
            position[1] = 0;
        }

        private byte ReadPort(int port)
        {
            if (strobe)
                return (byte)(Live(port) & 1);

            int bit = position[port];
            if (bit < 16)
            {
                position[port] = bit + 1;
                return (byte)((latched[port] >> bit) & 1);
            }

            return 1;
        }
    }
}
