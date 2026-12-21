namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCUDSP
    {
        private static int Unknown(SCUDSP d, ref Entry e) => -1;

        private static int Operation(SCUDSP d, ref Entry e)
        {
            uint a = (uint)d.A, p = (uint)d.P, value = a;
            bool carry = false, overflow = false;
            long wide;
            if (e.ALU != 0)
            {
                switch (e.ALU)
                {
                    case 1: value = a & p; break;
                    case 2: value = a | p; break;
                    case 3: value = a ^ p; break;
                    case 4:
                        value = a + p;
                        carry = (ulong)a + p > uint.MaxValue;
                        overflow = ((~(a ^ p) & (a ^ value)) & 0x80000000) != 0;
                        break;
                    case 5:
                        value = a - p;
                        carry = a < p;
                        overflow = (((a ^ p) & (a ^ value)) & 0x80000000) != 0;
                        break;
                    case 6:
                        wide = d.A + d.P;
                        d.ALU = (wide << 16) >> 16;
                        carry = ((ulong)d.A & 0xFFFFFFFFFFFFUL) + ((ulong)d.P & 0xFFFFFFFFFFFFUL) > 0xFFFFFFFFFFFFUL;
                        overflow = wide != d.ALU;
                        break;
                    case 8: carry = (a & 1) != 0; value = (uint)((int)a >> 1); break;
                    case 9: carry = (a & 1) != 0; value = (a >> 1) | (a << 31); break;
                    case 10: carry = (a >> 31) != 0; value = a << 1; break;
                    case 11: carry = (a >> 31) != 0; value = (a << 1) | (a >> 31); break;
                    case 15: carry = (a & 0x01000000) != 0; value = (a << 8) | (a >> 24); break;
                    default: return -1;
                }
                if (e.ALU != 6) d.ALU = (d.A & ~0xFFFFFFFFL) | value;
                d.flags &= ~(S | Z | C);
                if (e.ALU == 6 ? d.ALU < 0 : (int)value < 0) d.flags |= S;
                if (e.ALU == 6 ? d.ALU == 0 : value == 0) d.flags |= Z;
                if (carry) d.flags |= C;
                if (overflow) d.flags |= V;
            }
            else d.ALU = d.A;

            // All parallel reads see the same CT values; increments are committed after the reads.
            int increments = 0;
            uint x = 0, y = 0, bus = 0;
            if ((e.X & 4) != 0 || (e.X & 3) == 3)
            {
                int bank = e.XS & 3;
                x = d.data[(bank << 6) | d.CT[bank]];
                if ((e.XS & 4) != 0) increments |= 1 << bank;
            }
            if ((e.Y & 4) != 0 || (e.Y & 3) == 3)
            {
                int bank = e.YS & 3;
                y = d.data[(bank << 6) | d.CT[bank]];
                if ((e.YS & 4) != 0) increments |= 1 << bank;
            }
            if (e.D1 == 1) bus = (uint)e.Immediate;
            else if (e.D1 == 3)
            {
                if (e.Source < 8)
                {
                    int bank = e.Source & 3;
                    bus = d.data[(bank << 6) | d.CT[bank]];
                    if ((e.Source & 4) != 0) increments |= 1 << bank;
                }
                else if (e.Source == 9) bus = (uint)d.ALU;
                else if (e.Source == 10) bus = (uint)(d.ALU >> 16);
                else return -1;
            }
            else if (e.D1 != 0) return -1;
            if ((e.X & 4) != 0) d.RX = (int)x;
            if ((e.X & 3) == 2) d.P = d.MUL;
            else if ((e.X & 3) == 3) d.P = (int)x;
            if ((e.Y & 4) != 0) d.RY = (int)y;
            switch (e.Y & 3)
            {
                case 1: d.A = 0; break;
                case 2: d.A = d.ALU; break;
                case 3: d.A = (int)y; break;
            }
            // D1 memory writes use the original bank address as well.
            if (e.D1 != 0 && e.Destination < 4)
            {
                int bank = e.Destination;
                d.data[(bank << 6) | d.CT[bank]] = bus;
                increments |= 1 << bank;
            }
            for (int bank = 0; bank < 4; bank++)
                if ((increments & (1 << bank)) != 0) d.CT[bank] = (byte)((d.CT[bank] + 1) & 63);
            if (e.D1 == 0 || e.Destination < 4) return 0;
            return d.Store(e.Destination, bus, false);
        }

        private int Store(int destination, uint value, bool immediate)
        {
            switch (destination)
            {
                case 0: case 1: case 2: case 3:
                    data[(destination << 6) | CT[destination]] = value;
                    CT[destination] = (byte)((CT[destination] + 1) & 63);
                    return 0;
                case 4: RX = (int)value; return 0;
                case 5: P = (int)value; return 0;
                case 6: RA0 = value & 0x1FFFFFF; return 0;
                case 7: WA0 = value & 0x1FFFFFF; return 0;
                case 10: LOP = (ushort)(value & 0xFFF); return 0;
                case 11: if (!immediate) { TOP = (byte)value; return 0; } break;
                case 12:
                    if (immediate) { TOP = PC; branch = (byte)value; return 0; }
                    goto case 13;
                case 13: case 14: case 15:
                    if (!immediate) { CT[destination - 12] = (byte)(value & 63); return 0; }
                    break;
            }
            return -1;
        }

        private int Condition(int condition)
        {
            if (condition == 0) return 1;
            if ((condition & 0x40) == 0) return -1;
            uint mask = (condition & 0x1F) switch
            {
                1 => Z, 2 => S, 3 => Z | S, 4 => C, 8 => T0, _ => 0u
            };
            if (mask == 0) return -1;
            return ((flags & mask) != 0) == ((condition & 0x20) != 0) ? 1 : 0;
        }

        private static int Immediate(SCUDSP d, ref Entry e)
        {
            int test = d.Condition(e.Condition);
            if (test <= 0) return test;
            return d.Store(e.Destination, (uint)e.Immediate, true);
        }

        private static int Jump(SCUDSP d, ref Entry e)
        {
            int test = d.Condition(e.Condition);
            if (test <= 0) return test;
            d.branch = e.Immediate;
            return 0;
        }

        private static int Loop(SCUDSP d, ref Entry e)
        {
            if ((e.Raw & 0x08000000) != 0) d.repeat = d.PC;
            else if (d.LOP != 0)
            {
                d.LOP--;
                d.branch = d.TOP;
            }
            return 0;
        }

        private static int End(SCUDSP d, ref Entry e)
        {
            d.flags &= ~EX;
            if ((e.Raw & 0x08000000) != 0)
            {
                d.flags |= E;
                d.scu.RaiseInterrupt(5);
            }
            return 0;
        }
    }
}
