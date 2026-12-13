namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Division
    {
        public void Advance(int cycles)
        {
            if (cyclesRemaining == 0) return;
            cyclesRemaining -= cycles;
            if (cyclesRemaining > 0) return;
            cyclesRemaining = 0;
            int mode = Control & 3;
            long n = mode == 0 ? (int)Numerator : (long)Numerator;
            long d = mode == 2 ? (long)Denominator : (int)Denominator;
            long q, r;
            if (d == 0)
            {
                q = n < 0 ? 1 : -1;
                r = n;
                if (mode == 0) q ^= unchecked((long)0xFFFFFFFF00000000UL);
            }
            else if (n == long.MinValue && d == -1)
            {
                q = long.MinValue;
                r = 0;
            }
            else
            {
                q = n / d;
                r = n % d;
            }
            Quotient = unchecked((ulong)q);
            Remainder = unchecked((ulong)r);
            Control &= 0x7FFF;
        }
    }
}
