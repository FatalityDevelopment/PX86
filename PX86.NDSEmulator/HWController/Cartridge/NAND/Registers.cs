namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        private const uint NANDEnd = 0x07A00000;
        private const uint NANDWindowSize = 0x20000;
        private uint nandBase, nandWindow, nandWriteAddress;
        private int nandWriteLength, nandBusyCycles;
        private bool nandWriteEnabled, nandLocked;
        private readonly byte[] nandWriteBuffer = new byte[0x800];

        public uint NANDBase => ROMSize == 0 ? 0 : nandBase;
    }
}
