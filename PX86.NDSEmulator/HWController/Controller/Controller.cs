using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Controller
    {
        public const ushort A = 1, B = 2, Select = 4, Start = 8, Right = 16, Left = 32, Up = 64, Down = 128, R = 256, L = 512, X = 1024, Y = 2048;
        internal volatile int buttons;
        private bool irq9, irq7;
        public readonly Keyboard keyboard;

        public Controller()
        {
            keyboard = new Keyboard(this);
        }

        // Host pad in the controller port (Controllers input mode); the keyboard drives it otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.NintendoDS.Console, PX86.Menus.ConsoleSettings.NintendoDS.Pad);
        // Key bits for each layout control, in NintendoDS.Pad order.
        private static readonly uint[] PadBits = [A, B, X, Y, L, R, Select, Start, Up, Down, Left, Right];

        public void SetButtons(int player, ushort value)
        {
            if (!Pads.Active) buttons = value;
        }

        // Read the host pad once per frame.
        public void SyncPads()
        {
            if (!Pads.Active) return;
            Pads.Poll();
            buttons = (int)Pads.Buttons(0, PadBits);
        }

        public void Reset()
        {
            keyboard.LoadBindings();
            irq9 = irq7 = false;
        }

        // Buttons a debugger holds (CDP Input), as KEYINPUT bits: InjectedMask overrides them with
        // InjectedPressed.
        internal volatile int InjectedMask, InjectedPressed;

        public void Advance(CPUIO arm9, CPUIO arm7)
        {
            int pressed = (buttons & ~InjectedMask) | (InjectedPressed & InjectedMask);
            byte* r9 = RAM.ARM9_HW_REGS, r7 = RAM.ARM7_HW_REGS;
            *(ushort*)(r9 + 0x130) = *(ushort*)(r7 + 0x130) = (ushort)(~pressed & 0x3FF);
            r7[0x136] = (byte)((r7[0x136] & ~3) | ((~pressed >> 10) & 3));
            ushort keycnt9 = *(ushort*)(r9 + 0x132), keycnt7 = *(ushort*)(r7 + 0x132);
            int mask9 = keycnt9 & 0x3FF, mask7 = keycnt7 & 0x3FF;
            bool next9 = (keycnt9 & 0x4000) != 0 && ((keycnt9 & 0x8000) != 0 ? (pressed & mask9) == mask9 : (pressed & mask9) != 0);
            bool next7 = (keycnt7 & 0x4000) != 0 && ((keycnt7 & 0x8000) != 0 ? (pressed & mask7) == mask7 : (pressed & mask7) != 0);
            if (next9 && !irq9) arm9.Request(12);
            if (next7 && !irq7) arm7.Request(12);
            irq9 = next9;
            irq7 = next7;
        }
    }
}
