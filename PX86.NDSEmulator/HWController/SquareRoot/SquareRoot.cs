namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SquareRoot
    {
        public void Advance(int cycles)
        {
            if (cyclesRemaining == 0) return;
            cyclesRemaining -= cycles;
            if (cyclesRemaining > 0) return;
            cyclesRemaining = 0;
            ulong n = (Control & 1) != 0 ? Parameter : (uint)Parameter;
            ulong result = 0, bit = 1UL << 62;
            while (bit > n) bit >>= 2;
            while (bit != 0)
            {
                if (n >= result + bit)
                {
                    n -= result + bit;
                    result = (result >> 1) + bit;
                }
                else result >>= 1;
                bit >>= 2;
            }
            Result = (uint)result;
            Control &= 0x7FFF;
        }
    }
}
