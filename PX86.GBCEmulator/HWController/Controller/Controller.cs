using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Controller
    {
        public const ushort Right = 1, Left = 2, Up = 4, Down = 8, A = 16, B = 32, Select = 64, Start = 128;
        private readonly Bus bus;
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
            buttons = 0;
            previous = 15;
            WakeRequested = false;
        }

        public byte Read()
        {
            int keys = Volatile.Read(ref buttons);
            int result = 15;
            if ((bus.Registers[0] & 0x10) == 0) result &= ~(keys & 15);
            if ((bus.Registers[0] & 0x20) == 0) result &= ~((keys >> 4) & 15);
            return (byte)(0xC0 | bus.Registers[0] | result);
        }

        public void SetButtons(int port, ushort value)
        {
            int old = Interlocked.Exchange(ref buttons, value);
            if ((value & ~old) != 0) WakeRequested = true;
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
