namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SquareRoot
    {
        public ushort Control;
        public ulong Parameter;
        public uint Result;
        private int cyclesRemaining;

        public void Reset()
        {
            Control = 0;
            Parameter = Result = 0;
            cyclesRemaining = 0;
        }

        public void Start()
        {
            Control = (ushort)((Control & 1) | 0x8000);
            cyclesRemaining = 13;
        }
    }
}
