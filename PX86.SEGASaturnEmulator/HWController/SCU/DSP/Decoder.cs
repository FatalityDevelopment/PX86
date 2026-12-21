namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCUDSP
    {
        private struct XCacheEntry
        {
            public delegate* managed<SCUDSP, ref Entry, int> Exec;
        }

        private struct Entry
        {
            public uint Raw;
            public byte Kind, ALU, X, XS, Y, YS, D1, Destination, Source, Condition, Banks;
            public int Immediate;
        }

        private void Decode(byte index)
        {
            uint raw = program[index];
            Entry e = default;
            e.Raw = raw;
            delegate* managed<SCUDSP, ref Entry, int> execute = &Unknown;
            switch (raw >> 30)
            {
                case 0:
                    e.Kind = 1;
                    e.ALU = (byte)((raw >> 26) & 15);
                    e.X = (byte)((raw >> 23) & 7);
                    e.XS = (byte)((raw >> 20) & 7);
                    e.Y = (byte)((raw >> 17) & 7);
                    e.YS = (byte)((raw >> 14) & 7);
                    e.D1 = (byte)((raw >> 12) & 3);
                    e.Destination = (byte)((raw >> 8) & 15);
                    e.Source = (byte)(raw & 15);
                    e.Immediate = (sbyte)raw;
                    if ((e.X & 4) != 0 || (e.X & 3) == 3) e.Banks |= (byte)(1 << (e.XS & 3));
                    if ((e.Y & 4) != 0 || (e.Y & 3) == 3) e.Banks |= (byte)(1 << (e.YS & 3));
                    if (e.D1 != 0 && e.Destination < 4) e.Banks |= (byte)(1 << e.Destination);
                    // CT0-CT3 select the same data RAM banks used by D0 DMA.
                    if (e.D1 != 0 && e.Destination >= 12) e.Banks |= (byte)(1 << (e.Destination - 12));
                    if (e.D1 == 3 && e.Source < 8) e.Banks |= (byte)(1 << (e.Source & 3));
                    execute = &Operation;
                    break;
                case 2:
                    e.Kind = 2;
                    e.Destination = (byte)((raw >> 26) & 15);
                    bool conditional = (raw & 0x02000000) != 0;
                    e.Condition = conditional ? (byte)((raw >> 19) & 0x7F) : (byte)0;
                    e.Immediate = conditional ? (int)(raw << 13) >> 13 : (int)(raw << 7) >> 7;
                    if (e.Destination < 4) e.Banks = (byte)(1 << e.Destination);
                    execute = &Immediate;
                    break;
                case 3:
                    switch (raw >> 28)
                    {
                        case 12:
                            e.Kind = 3;
                            if ((raw & 0x2000) != 0) e.Banks = (byte)(1 << ((int)raw & 3));
                            execute = &DMA;
                            break;
                        case 13:
                            e.Condition = (byte)((raw >> 19) & 0x7F);
                            e.Immediate = (byte)raw;
                            execute = &Jump;
                            break;
                        case 14: execute = &Loop; break;
                        case 15: execute = &End; break;
                    }
                    break;
            }
            ICache[index] = e;
            XCache[index].Exec = execute;
        }
    }
}
