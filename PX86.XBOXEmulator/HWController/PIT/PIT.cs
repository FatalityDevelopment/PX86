namespace PX86.XBOXEmulator.HWController
{
    // MCPX 8254-compatible timer, clocked by the 13.5 MHz reference / 12.
    public sealed partial class PIT
    {
        private struct Counter
        {
            public uint Reload, Count, Phase;
            public ushort Latch;
            public byte Access, Mode, LowByte, StatusLatch, LatchAccess;
            public bool WriteHigh, ReadHigh, Latched, StatusLatched, NullCount, Gate, Output, Running, BCD;
        }
        private readonly Counter[] counters = new Counter[3];
        private readonly PIC pic;
        private ulong remainder;
        private byte port61;
        public PIT(PIC controller) { pic = controller; }
        internal string ReadDebugState()
        {
            string[] state = new string[3];
            for (int i = 0; i < 3; i++)
            {
                ref Counter c = ref counters[i];
                state[i] = $"PIT{i} mode={c.Mode} reload={c.Reload} count={c.Count} gate={c.Gate} out={c.Output} running={c.Running} null={c.NullCount}";
            }
            return string.Join("\n", state);
        }
        public void Reset()
        {
            Array.Clear(counters);
            for (int i = 0; i < 3; i++)
            {
                counters[i].Access = 3;
                counters[i].NullCount = true;
                counters[i].Gate = i != 2;
            }
            remainder = 0;
            port61 = 0;
        }
        public void Advance(int cycles)
        {
            ulong scaled = remainder + (ulong)(uint)cycles * 3375000UL;
            uint ticks = (uint)(scaled / 2200000000UL);
            remainder = scaled % 2200000000UL;
            // At the fixed 5106-clock slice this is normally 7 or 8 PIT ticks.
            for (int i = 0; i < 3; i++)
            {
                ref Counter c = ref counters[i];
                if (c.NullCount || !c.Running) continue;
                for (uint n = 0; n < ticks; n++)
                {
                    bool old = c.Output;
                    switch (c.Mode)
                    {
                        case 0:
                        case 1:
                            if (c.Count == 0) c.Count = c.BCD ? 10000u : 65536u;
                            if (--c.Count == 0) c.Output = true;
                            break;
                        case 2:
                            if (c.Count <= 1) c.Count = c.Reload;
                            else c.Count--;
                            c.Output = c.Count != 1;
                            break;
                        case 3:
                            if (++c.Phase >= c.Reload) c.Phase = 0;
                            uint high = (c.Reload + 1) >> 1;
                            c.Output = c.Phase < high;
                            uint part = c.Output ? c.Phase : c.Phase - high;
                            c.Count = c.Reload - (c.Output ? 0u : c.Reload & 1u) - part * 2;
                            if (c.Output && (c.Reload & 1) != 0 && part != 0) c.Count++;
                            break;
                        case 4:
                        case 5:
                            if (c.Count != 0)
                            {
                                if (--c.Count == 0) c.Output = false;
                            }
                            else
                            {
                                c.Output = true;
                                c.Running = false;
                            }
                            break;
                    }
                    if (i == 0 && old != c.Output) pic.SetIRQ(0, c.Output);
                    if (!c.Running) break;
                }
            }
        }
        public int Read(ushort port, int width, out uint value)
        {
            value = 0;
            switch (port)
            {
                case 0x61 when width == 8:
                    value = (uint)(port61 | (counters[1].Output ? 0x10 : 0) | (counters[2].Output ? 0x20 : 0));
                    return 0;
                case >= 0x40 and <= 0x42 when width == 8:
                {
                    ref Counter c = ref counters[port - 0x40];
                    if (c.StatusLatched)
                    {
                        value = c.StatusLatch; c.StatusLatched = false; return 0;
                    }
                    uint count = c.Latched ? c.Latch : c.Count;
                    if (c.BCD && !c.Latched)
                    {
                        count %= 10000;
                        count = (count / 1000 << 12) | (count / 100 % 10 << 8) | (count / 10 % 10 << 4) | (count % 10);
                    }
                    switch (c.Latched ? c.LatchAccess : c.Access)
                    {
                        case 1: value = count & 255; c.Latched = false; break;
                        case 2: value = (count >> 8) & 255; c.Latched = false; break;
                        case 3:
                            if (c.ReadHigh) { value = (count >> 8) & 255; c.Latched = false; }
                            else value = count & 255;
                            c.ReadHigh = !c.ReadHigh; break;
                    }
                    return 0;
                }
                default: return -2;
            }
        }
        public int Write(ushort port, int width, uint value)
        {
            switch (port)
            {
                case 0x61 when width == 8:
                {
                    ref Counter c = ref counters[2];
                    bool gate = (value & 1) != 0;
                    port61 = (byte)(value & 15);
                    switch (c.Mode)
                    {
                        case 0: case 4: c.Running = gate && !c.NullCount; break;
                        case 1: case 5:
                            if (gate && !c.Gate && !c.NullCount)
                            {
                                c.Count = c.Reload; c.Running = true; c.Output = c.Mode == 5;
                            }
                            break;
                        case 2: case 3:
                            if (!gate) { c.Output = true; c.Running = false; }
                            else if (!c.Gate && !c.NullCount)
                            { c.Count = c.Reload; c.Phase = 0; c.Output = true; c.Running = true; }
                            break;
                    }
                    c.Gate = gate;
                    return 0;
                }
                case 0x43 when width == 8:
                {
                    int index = (int)(value >> 6) & 3;
                    if (index == 3)
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            if ((value & (2u << i)) == 0) continue;
                            ref Counter c = ref counters[i];
                            if ((value & 0x20) == 0 && !c.Latched)
                            { c.Latch = (ushort)(c.BCD ? ((c.Count % 10000 / 1000 << 12) | (c.Count / 100 % 10 << 8) | (c.Count / 10 % 10 << 4) | (c.Count % 10)) : c.Count); c.LatchAccess = c.Access; c.Latched = true; c.ReadHigh = false; }
                            if ((value & 0x10) == 0 && !c.StatusLatched)
                            {
                                c.StatusLatch = (byte)((c.Output ? 0x80 : 0) | (c.NullCount ? 0x40 : 0) | (c.Access << 4) | (c.Mode << 1) | (c.BCD ? 1 : 0));
                                c.StatusLatched = true;
                            }
                        }
                        return 0;
                    }
                    ref Counter counter = ref counters[index];
                    byte access = (byte)((value >> 4) & 3);
                    if (access == 0)
                    {
                        if (!counter.Latched) { counter.Latch = (ushort)(counter.BCD ? ((counter.Count % 10000 / 1000 << 12) | (counter.Count / 100 % 10 << 8) | (counter.Count / 10 % 10 << 4) | (counter.Count % 10)) : counter.Count); counter.LatchAccess = counter.Access; counter.Latched = true; counter.ReadHigh = false; }
                        return 0;
                    }
                    counter.BCD = (value & 1) != 0;
                    counter.Access = access;
                    counter.Mode = (byte)((value >> 1) & 7);
                    if (counter.Mode >= 6) counter.Mode -= 4;
                    counter.ReadHigh = counter.WriteHigh = counter.Latched = counter.StatusLatched = false;
                    counter.NullCount = true; counter.Running = false;
                    counter.Output = counter.Mode != 0;
                    return 0;
                }
                case >= 0x40 and <= 0x42 when width == 8:
                {
                    ref Counter c = ref counters[port - 0x40];
                    uint reload;
                    switch (c.Access)
                    {
                        case 1: reload = value & 255; break;
                        case 2: reload = (value & 255) << 8; break;
                        case 3:
                            if (!c.WriteHigh) { c.LowByte = (byte)value; c.WriteHigh = true; return 0; }
                            reload = (uint)c.LowByte | ((value & 255) << 8); c.WriteHigh = false; break;
                        default: return -2;
                    }
                    if (c.BCD)
                    {
                        reload = ((reload >> 12) & 15) * 1000 + ((reload >> 8) & 15) * 100 + ((reload >> 4) & 15) * 10 + (reload & 15);
                        reload %= 10000;
                    }
                    c.Reload = reload == 0 ? (c.BCD ? 10000u : 65536u) : reload;
                    c.Count = c.Reload; c.Phase = 0; c.NullCount = false;
                    c.Output = c.Mode != 0;
                    c.Running = c.Gate && c.Mode != 1 && c.Mode != 5;
                    return 0;
                }
                default: return -2;
            }
        }
    }
}
