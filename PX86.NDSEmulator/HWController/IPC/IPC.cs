namespace PX86.NDSEmulator.HWController
{
    public sealed partial class IPC
    {
        public ushort ReadSync(int cpu)
        {
            return (ushort)(sync[cpu] | ((sync[cpu ^ 1] >> 8) & 15));
        }

        public void WriteSync(int cpu, uint value, uint mask)
        {
            sync[cpu] = (ushort)((sync[cpu] & ~mask) | (value & mask & 0x4F00));
            if ((value & mask & 0x2000) != 0 && (sync[cpu ^ 1] & 0x4000) != 0)
                cpuio[cpu ^ 1].Request(16);
        }

        public ushort ReadControl(int cpu)
        {
            int remote = cpu ^ 1;
            return (ushort)(control[cpu] | (count[cpu] == 0 ? 1 : 0) |
                (count[cpu] == 16 ? 2 : 0) | (count[remote] == 0 ? 0x100 : 0) |
                (count[remote] == 16 ? 0x200 : 0));
        }

        public void WriteControl(int cpu, uint value, uint mask)
        {
            ushort old = control[cpu];
            bool wasEmpty = count[cpu] == 0;
            uint writable = mask & 0x8404;
            control[cpu] = (ushort)((old & ~writable) | (value & writable));
            if ((value & mask & 0x4000) != 0) control[cpu] &= 0xBFFF;
            if ((value & mask & 8) != 0)
            {
                count[cpu] = head[cpu] = 0;
                lastRead[cpu ^ 1] = 0;
            }
            if (count[cpu] == 0 && (control[cpu] & 4) != 0 && ((old & 4) == 0 || !wasEmpty))
                cpuio[cpu].Request(17);
            if (count[cpu ^ 1] != 0 && (control[cpu] & 0x400) != 0 && (old & 0x400) == 0)
                cpuio[cpu].Request(18);
        }

        public void Send(int cpu, uint value)
        {
            if ((control[cpu] & 0x8000) == 0) return;
            if (count[cpu] == 16)
            {
                control[cpu] |= 0x4000;
                return;
            }
            fifo[cpu][(head[cpu] + count[cpu]) & 15] = value;
            if (count[cpu]++ == 0 && (control[cpu ^ 1] & 0x400) != 0)
                cpuio[cpu ^ 1].Request(18);
        }

        public uint Receive(int cpu)
        {
            int remote = cpu ^ 1;
            bool enabled = (control[cpu] & 0x8000) != 0;
            if (count[remote] == 0)
            {
                if (enabled) control[cpu] |= 0x4000;
                return lastRead[cpu];
            }
            uint value = fifo[remote][head[remote]];
            if (enabled)
            {
                lastRead[cpu] = value;
                head[remote] = (head[remote] + 1) & 15;
                if (--count[remote] == 0 && (control[remote] & 4) != 0)
                    cpuio[remote].Request(17);
            }
            return value;
        }
    }
}
