namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Division
    {
        public ushort Control;
        public ulong Numerator, Denominator, Quotient, Remainder;
        private int cyclesRemaining;

        public void Reset()
        {
            Control = 0;
            Numerator = Denominator = Quotient = Remainder = 0;
            cyclesRemaining = 0;
        }

        public void Start()
        {
            Control = (ushort)((Control & 3) | 0x8000 | (Denominator == 0 ? 0x4000 : 0));
            cyclesRemaining = (Control & 3) == 0 ? 18 : 34;
        }
    }
}
