using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Controller
    {
        private readonly Bus bus;

        public const ushort A = 1, B = 2, Select = 4, Start = 8;
        public const ushort Right = 16, Left = 32, Up = 64, Down = 128, R = 256, L = 512;

        public readonly Keyboard keyboard;
        // The host's: keyboard or pad (active low, as KEYINPUT).
        public ushort Keys = 0x3ff;
        // Buttons a debugger holds (CDP Input), as pad bits: InjectedMask overrides the host's with
        // InjectedPressed.
        internal int InjectedMask, InjectedPressed;
        // What the port holds (active high), the debugger's part included.
        internal int Live => (~Keys & 0x3ff & ~Volatile.Read(ref InjectedMask)) | (Volatile.Read(ref InjectedPressed) & Volatile.Read(ref InjectedMask));

        internal void Inject(int mask, int pressed)
        {
            Volatile.Write(ref InjectedPressed, pressed);
            Volatile.Write(ref InjectedMask, mask);
        }

        public Controller(Bus memory)
        {
            bus = memory;
            keyboard = new Keyboard(this);
        }

        // Host pad in the controller port (Controllers input mode); the keyboard drives it otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.GameBoyAdvance.Console, PX86.Menus.ConsoleSettings.GameBoyAdvance.Pad);
        // KEYINPUT bits for each layout control, in GameBoyAdvance.Pad order.
        private static readonly uint[] PadBits = [A, B, L, R, Select, Start, Up, Down, Left, Right];

        public void SetButtons(int port, ushort buttons)
        {
            if (!Pads.Active) Keys = (ushort)(~buttons & 0x3ff);
        }

        // Read the host pad once per frame, before the frame's keypad interrupt check.
        public void SyncPads()
        {
            if (!Pads.Active) return;
            Pads.Poll();
            Keys = (ushort)(~Pads.Buttons(0, PadBits) & 0x3ff);
        }

        public void CheckIRQ()
        {
            int control = bus.ReadRegister16(0x132);
            int mask = control & 0x3ff;
            int held = Live & mask;
            bool match = (control & 0x8000) != 0 ? held == mask && mask != 0 : held != 0;

            if ((control & 0x4000) != 0 && match)
                bus.cpuio.Request(12);
        }
    }
}
