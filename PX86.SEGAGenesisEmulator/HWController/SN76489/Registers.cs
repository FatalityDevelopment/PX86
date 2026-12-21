namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class SN76489
    {
        private readonly ushort[] tonePeriod = new ushort[3];
        private readonly byte[] volume = new byte[4];
        private readonly int[] counter = new int[4];
        private readonly bool[] output = new bool[4];
        private byte noise;
        private byte latch;
        private ushort shiftRegister;
        private int clockRemainder;
        private static readonly int[] Amplitude =
        [
            2048, 1627, 1292, 1027, 816, 648, 515, 409,
            325, 258, 205, 163, 129, 103, 82, 0
        ];
    }
}
