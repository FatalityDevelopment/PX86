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
    }
}
