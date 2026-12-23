using System.Threading;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class Controller
    {
        public readonly Keyboard keyboard;

        // Host pads in the two controller ports (Controllers input mode); the keyboard drives port 1 otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.SEGAGenesis.Console, PX86.Menus.ConsoleSettings.SEGAGenesis.Pad);
        // Pad bits for each layout control, in SEGAGenesis.Pad order.
        private static readonly uint[] PadBits = [A, B, C, X, Y, Z, Mode, Start, Up, Down, Left, Right];

        public Controller()
        {
            keyboard = new Keyboard(this);
        }

        public void SetButtons(int player, ushort value)
        {
            if ((uint)player < 2)
                Volatile.Write(ref buttons[player], value);
        }

        public void SetPadType(int player, bool six)
        {
            if ((uint)player < 2)
            {
                sixButton[player] = six;
                phase[player] = 0;
                timeout[player] = 0;
            }
        }

        public void Reset()
        {
            Array.Fill(data, (byte)0x7F);
            Array.Clear(control);
            Array.Clear(phase);
            Array.Clear(timeout);
            Array.Fill(transmit, (byte)0xFF);
            Array.Clear(serialControl);
            Array.Clear(InjectedMask);
            Array.Clear(InjectedPressed);
        }

        public void Advance(int masterCycles)
        {
            for (int port = 0; port < 2; port++)
            {
                if (timeout[port] == 0)
                    continue;
                timeout[port] -= masterCycles;
                if (timeout[port] <= 0)
                {
                    timeout[port] = 0;
                    phase[port] = 0;
                }
            }
        }

        // Buttons a debugger holds (CDP Input), as pad bits: InjectedMask overrides them with
        // InjectedPressed.
        internal readonly int[] InjectedMask = new int[2], InjectedPressed = new int[2];

        // The buttons a port holds (host pad or keyboard), before any debugger override.
        internal int Pressed(int port) => Pads.Active ? (int)Pads.Buttons(port, PadBits) : Volatile.Read(ref buttons[port]);

        public byte Read(int offset)
        {
            if (offset >= 1 && offset <= 3)
            {
                int port = offset - 1;
                int input = 0x7F;
                if (port < 2)
                {
                    Pads.Poll();
                    int pressed = Pressed(port);
                    pressed = (pressed & ~InjectedMask[port]) | (InjectedPressed[port] & InjectedMask[port]);
                    bool th = ((data[port] | ~control[port]) & 0x40) != 0;
                    if (th)
                    {
                        input = ~pressed & 0x3F;
                        if (sixButton[port] && phase[port] == 3)
                            input = (input & 0x30) | ((~pressed >> 8) & 0x0F);
                        input |= 0x40;
                    }
                    else
                    {
                        input = (~pressed & 3) | ((~pressed >> 2) & 0x30);
                        if (sixButton[port] && phase[port] == 2)
                            input &= 0x30;
                        else if (sixButton[port] && phase[port] == 3)
                            input |= 0x0F;
                    }
                }
                return (byte)((data[port] & control[port]) | (input & ~control[port]) | (data[port] & 0x80));
            }
            if (offset >= 4 && offset <= 6)
                return control[offset - 4];
            if (offset >= 7 && offset <= 15)
            {
                int port = (offset - 7) / 3;
                switch ((offset - 7) % 3)
                {
                    case 0: return transmit[port];
                    case 1: return 0xFF;
                    case 2: return serialControl[port];
                }
            }
            return 0xFF;
        }

        public int Write(int offset, byte value, int masterClock)
        {
            if (offset >= 1 && offset <= 6)
            {
                int port = (offset - 1) % 3;
                bool previous = ((data[port] | ~control[port]) & 0x40) != 0;
                if (offset <= 3)
                    data[port] = value;
                else
                    control[port] = value;
                bool current = ((data[port] | ~control[port]) & 0x40) != 0;
                if (port < 2 && sixButton[port] && !previous && current)
                {
                    phase[port] = (byte)((phase[port] + 1) & 3);
                    timeout[port] = masterClock * 3 / 2000;
                }
                return 0;
            }
            if (offset >= 7 && offset <= 15)
            {
                int port = (offset - 7) / 3;
                switch ((offset - 7) % 3)
                {
                    case 0:
                        transmit[port] = value;
                        break;
                    case 2:
                        if ((value & 0x30) != 0)
                            return -2;
                        serialControl[port] = (byte)(value & 0xF8);
                        break;
                }
            }
            return 0;
        }
    }
}
