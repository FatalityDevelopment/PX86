namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class MI
    {
        public const uint SP = 1, SI = 2, AI = 4, VI = 8, PI = 16, DP = 32;
        public uint Mode;
        private uint pending;
        private uint mask;
        private ulong* cpuCause;
        private ulong* cpuDeadline;

        public uint Pending
        {
            get => pending;
            set
            {
                pending = value & 0x3fu;
                SynchronizeInterrupt();
            }
        }

        public uint Mask
        {
            get => mask;
            set
            {
                mask = value & 0x3fu;
                SynchronizeInterrupt();
            }
        }

        public void Link(CPU cpu)
        {
            cpuCause = cpu.CPr + CPU.Cause;
            cpuDeadline = &cpu.runState->Deadline;
            SynchronizeInterrupt();
        }

        public void SynchronizeCPUInterrupt() => SynchronizeInterrupt();

        public void Unlink()
        {
            cpuCause = null;
            cpuDeadline = null;
        }

        // MI drives the VR4300's external interrupt line as hardware registers
        // change, including writes made by the CPU inside a native JIT slice.
        private void SynchronizeInterrupt()
        {
            if (cpuCause == null)
                return;

            bool asserted = (pending & mask) != 0;
            *cpuCause = (*cpuCause & ~0x400UL) | (asserted ? 0x400UL : 0UL);
            if (asserted)
                *cpuDeadline = 0;
        }

        public void Reset()
        {
            Mode = Pending = Mask = 0;
        }

        public uint Read(uint address)
        {
            return (address & 0xffff) switch
            {
                0 => Mode,
                4 => 0x02020102,
                8 => Pending,
                12 => Mask,
                _ => 0
            };
        }

        public void Write(uint address, uint value)
        {
            if ((address & 0xffff) == 0)
            {
                Mode = (Mode & ~0x7fu) | (value & 0x7f);
                if ((value & 0x0080) != 0) Mode &= ~0x80u;
                if ((value & 0x0100) != 0) Mode |= 0x80;
                if ((value & 0x0200) != 0) Mode &= ~0x100u;
                if ((value & 0x0400) != 0) Mode |= 0x100;
                if ((value & 0x0800) != 0) Pending &= ~DP;
                if ((value & 0x1000) != 0) Mode &= ~0x200u;
                if ((value & 0x2000) != 0) Mode |= 0x200;
            }
            else if ((address & 0xffff) == 12)
            {
                for (int bit = 0; bit < 6; bit++)
                {
                    if ((value & (1u << (bit * 2))) != 0) Mask &= ~(1u << bit);
                    if ((value & (2u << (bit * 2))) != 0) Mask |= 1u << bit;
                }
            }
        }
    }
}
