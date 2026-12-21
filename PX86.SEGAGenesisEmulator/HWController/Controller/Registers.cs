namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class Controller
    {
        public const ushort Up = 1, Down = 2, Left = 4, Right = 8;
        public const ushort B = 16, C = 32, A = 64, Start = 128;
        public const ushort Z = 256, Y = 512, X = 1024, Mode = 2048;
        private readonly int[] buttons = new int[2];
        private readonly bool[] sixButton = new bool[2];
        private readonly byte[] data = new byte[3];
        private readonly byte[] control = new byte[3];
        private readonly byte[] phase = new byte[2];
        private readonly int[] timeout = new int[2];
        private readonly byte[] transmit = new byte[3];
        private readonly byte[] serialControl = new byte[3];
    }
}
