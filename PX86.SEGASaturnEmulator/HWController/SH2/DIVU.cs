namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class SH2OnChip
    {
        private uint DVSR, DVDNTH, DVDNTL, DVCR, VCRDIV;

        private int ReadDIVU(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits == 16)
            {
                switch (address)
                {
                    case 0xFFFFFF08u:
                    case 0xFFFFFF0Cu:
                        return 0;
                    case 0xFFFFFF0Au:
                        value = DVCR;
                        return 0;
                    case 0xFFFFFF0Eu:
                        value = VCRDIV;
                        return 0;
                }
                return -2;
            }
            if (bits != 32)
                return -2;

            switch (address)
            {
                case 0xFFFFFF00u: value = DVSR; return 0;
                case 0xFFFFFF04u:
                case 0xFFFFFF14u:
                case 0xFFFFFF1Cu: value = DVDNTL; return 0;
                case 0xFFFFFF08u: value = DVCR; return 0;
                case 0xFFFFFF0Cu: value = VCRDIV; return 0;
                case 0xFFFFFF10u:
                case 0xFFFFFF18u: value = DVDNTH; return 0;
            }
            return -2;
        }

        private int WriteDIVU(uint address, int bits, uint value)
        {
            if (bits == 16)
            {
                switch (address)
                {
                    case 0xFFFFFF08u:
                    case 0xFFFFFF0Cu:
                        return 0;
                    case 0xFFFFFF0Au:
                        DVCR = value & 3;
                        return 0;
                    case 0xFFFFFF0Eu:
                        VCRDIV = value & 0x7F;
                        return 0;
                }
                return -2;
            }
            if (bits != 32)
                return -2;

            switch (address)
            {
                case 0xFFFFFF00u:
                    DVSR = value;
                    return 0;
                case 0xFFFFFF08u:
                    DVCR = value & 3;
                    return 0;
                case 0xFFFFFF0Cu:
                    VCRDIV = value & 0x7F;
                    return 0;
                case 0xFFFFFF10u:
                    DVDNTH = value;
                    return 0;
                case 0xFFFFFF04u:
                    DVDNTH = (uint)((int)value >> 31);
                    DVDNTL = value;
                    break;
                case 0xFFFFFF14u:
                    DVDNTL = value;
                    break;
                default:
                    return -2;
            }

            // Register accesses on real hardware wait for the division to finish.
            // Complete the arithmetic here under the existing fixed-slice timing
            // model, without changing the processor's execution accounting.
            long dividend = ((long)(int)DVDNTH << 32) | DVDNTL;
            int divisor = (int)DVSR;
            if (divisor != 0 && !(dividend == long.MinValue && divisor == -1))
            {
                long quotient = dividend / divisor;
                if (quotient >= int.MinValue && quotient <= int.MaxValue)
                {
                    DVDNTL = unchecked((uint)quotient);
                    DVDNTH = unchecked((uint)(dividend % divisor));
                    return 0;
                }
            }

            // OVF remains set until software writes it clear. The interrupted
            // operation exposes an intermediate divider state, not a normal
            // quotient/remainder. Approximate that state with three signed
            // non-restoring steps (the manual does not specify its exact bits).
            DVCR |= 1;
            bool negative = (dividend < 0) != (divisor < 0);
            uint remainder = DVDNTH;
            uint quotientBits = DVDNTL;
            uint m = DVSR >> 31;
            uint q = remainder >> 31;
            for (int i = 0; i < 3; i++)
            {
                uint oldQ = q;
                q = remainder >> 31;
                uint shifted = (remainder << 1) | (quotientBits >> 31);
                bool subtract = oldQ == m;
                uint next = subtract ? unchecked(shifted - DVSR) : unchecked(shifted + DVSR);
                uint carry = (subtract ? next > shifted : next < shifted) ? 1u : 0u;
                q ^= carry ^ m;
                remainder = next;
                quotientBits = (quotientBits << 1) | (q == m ? 1u : 0u);
            }
            DVDNTH = remainder;
            DVDNTL = (DVCR & 2) != 0 ? quotientBits : negative ? 0x80000000u : 0x7FFFFFFFu;
            return 0;
        }
    }
}
