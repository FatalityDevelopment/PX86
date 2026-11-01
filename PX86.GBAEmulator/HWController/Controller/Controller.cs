using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Controller
    {
        private readonly Bus bus;

        public const ushort A = 1, B = 2, Select = 4, Start = 8;
        public const ushort Right = 16, Left = 32, Up = 64, Down = 128, R = 256, L = 512;

        public readonly Keyboard keyboard;
        public ushort Keys = 0x3ff;

        public Controller(Bus memory)
        {
            bus = memory;
            keyboard = new Keyboard(this);
        }

        public void SetButtons(int port, ushort buttons)
        {
            Keys = (ushort)(~buttons & 0x3ff);
        }

        public void CheckIRQ()
        {
            int control = bus.ReadRegister16(0x132);
            int mask = control & 0x3ff;
            bool match = (control & 0x8000) != 0
                ? (~Keys & mask) == mask && mask != 0
                : (~Keys & mask) != 0;

            if ((control & 0x4000) != 0 && match)
                bus.cpuio.Request(12);
        }
    }
}
