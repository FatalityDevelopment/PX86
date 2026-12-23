using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Controller
    {
        public const ushort Right = 1, Left = 2, Up = 4, Down = 8, A = 16, B = 32, Select = 64, Start = 128;
        private readonly Bus bus;
        // The host's: keyboard or pad.
        internal int buttons;
        private byte previous = 15;
        public readonly Keyboard keyboard;
        public bool WakeRequested;
        public string SettingsGroup => "GameBoy Color";

        public Controller(Bus memory)
        {
            bus = memory;
            keyboard = new Keyboard(this);
        }

        public void Reset()
        {
            buttons = InjectedMask = InjectedPressed = 0;
            previous = 15;
            WakeRequested = false;
        }

        public byte Read()
        {
            int keys = Live;
            int result = 15;
            if ((bus.Registers[0] & 0x10) == 0) result &= ~(keys & 15);
            if ((bus.Registers[0] & 0x20) == 0) result &= ~((keys >> 4) & 15);
            return (byte)(0xC0 | bus.Registers[0] | result);
        }

        // Host pad in the controller port (Controllers input mode); the keyboard drives it otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.GameBoyColor.Console, PX86.Menus.ConsoleSettings.GameBoyColor.Pad);
        // Button bits for each layout control, in GameBoyColor.Pad order.
        private static readonly uint[] PadBits = [A, B, Select, Start, Up, Down, Left, Right];

        public void SetButtons(int port, ushort value)
        {
            if (!Pads.Active) ApplyButtons(value);
        }

        // Buttons a debugger holds (CDP Input), as pad bits: InjectedMask overrides the host's with
        // InjectedPressed.
        internal int InjectedMask, InjectedPressed;
        // What the port holds, the debugger's part included.
        internal int Live => (Volatile.Read(ref buttons) & ~Volatile.Read(ref InjectedMask)) | (Volatile.Read(ref InjectedPressed) & Volatile.Read(ref InjectedMask));

        internal void Inject(int mask, int pressed)
        {
            int old = Live;
            Volatile.Write(ref InjectedPressed, pressed);
            Volatile.Write(ref InjectedMask, mask);
            if ((Live & ~old) != 0) WakeRequested = true;
        }

        private void ApplyButtons(int value)
        {
            int old = Live;
            Volatile.Write(ref buttons, value);
            if ((Live & ~old) != 0) WakeRequested = true;
        }

        // Read the host pad once per frame, before the frame's joypad edge check.
        public void SyncPads()
        {
            if (!Pads.Active) return;
            Pads.Poll();
            ApplyButtons((int)Pads.Buttons(0, PadBits));
        }

        public void CheckEdge()
        {
            byte current = (byte)(Read() & 15);
            if ((previous & ~current) != 0)
                bus.InterruptFlags |= 16;
            previous = current;
        }
    }
}
