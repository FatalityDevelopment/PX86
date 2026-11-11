using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PI
    {
        private readonly Bus bus;
        // Pinned: compiled VR4300 loads read these words directly (HardwareRegisterWord).
        public readonly uint[] Registers = GC.AllocateArray<uint>(13, pinned: true);
        private uint remaining;
        private bool toCartridge;
        private long dmaCycles;
        public bool Busy => (Registers[4] & 1u) != 0;

        // The PI bus is clocked by the RCP (2/3 of the VR4300 clock).
        // ROM and save-memory accesses use the timing registers of their domain.
        private long DmaDuration(uint cart, uint length)
        {
            int domain = cart >= 0x05000000u && cart < 0x06000000u ||
                cart >= 0x08000000u && cart < 0x10000000u ? 9 : 5;
            uint latency = Registers[domain];
            uint pulse = Registers[domain + 1];
            int pageShift = (int)Registers[domain + 2] + 2;
            uint release = Registers[domain + 3];
            ulong bytes = ((ulong)length + 1) & ~1ul;
            ulong firstPage = cart >> pageShift;
            ulong lastPage = ((ulong)cart + bytes - 1) >> pageShift;
            ulong pages = lastPage - firstPage + 1;
            ulong pageSize = 1ul << pageShift;
            ulong pageMask = pageSize - 1;
            ulong buffers = 0;
            ulong partialBytes = 0;
            if (pages == 1)
            {
                if (bytes == 128)
                    buffers = 1;
                else
                    partialBytes = bytes;
            }
            else
            {
                ulong firstBytes = pageSize - (cart & pageMask);
                ulong lastBytes = ((cart + bytes - 1) & pageMask) + 1;
                if (firstBytes == pageSize) buffers++;
                else partialBytes += firstBytes;
                if (lastBytes == pageSize) buffers++;
                else partialBytes += lastBytes;
                buffers += (pages - 2) * pageSize / 128;
            }

            // Address selection is charged per cartridge page. RDRAM buffer
            // turnaround is separate: 28 clocks per full buffer, not per page.
            ulong rcpCycles = (15ul + latency) * pages +
                (pulse + release + 2ul) * (bytes / 2) +
                buffers * 28 + partialBytes;
            return (long)((rcpCycles * 3 + 1) / 2);
        }

        // PI DMA data moves as part of the initiating bus operation, but the PI
        // busy flag and completion interrupt remain pending until bus time elapses.
        public void RunX(long cycles)
        {
            if (!Busy || cycles <= 0)
                return;
            dmaCycles -= cycles;
            if (dmaCycles > 0)
                return;
            dmaCycles = 0;
            Registers[4] = (Registers[4] & ~1u) | 8u;
            bus.mi.Pending |= MI.PI;
        }
        public string ErrorMessage = string.Empty;

        public PI(Bus memory)
        {
            bus = memory;
        }

        public void Reset()
        {
            Array.Clear(Registers);
            remaining = 0;
            dmaCycles = 0;
            ErrorMessage = string.Empty;
        }

        public uint Read(uint address)
        {
            uint index = (address & 0xffff) >> 2;
            return index < Registers.Length ? Registers[index] : 0;
        }

        public void Write(uint address, uint value)
        {
            uint index = (address & 0xffff) >> 2;
            if (index >= Registers.Length)
                return;
            if (index == 4)
            {
                if ((value & 1) != 0)
                {
                    remaining = 0;
                    dmaCycles = 0;
                    Registers[4] &= ~5u;
                }
                if ((value & 2) != 0)
                {
                    Registers[4] &= ~8u;
                    bus.mi.Pending &= ~MI.PI;
                }
                return;
            }
            if ((Registers[4] & 1) != 0)
            {
                Registers[4] |= 4;
                return;
            }

            Registers[index] = value & (index switch
            {
                0 => 0x00fffffe,
                1 => 0xfffffffe,
                2 or 3 => 0x00ffffff,
                7 or 11 => 0xf,
                8 or 12 => 3,
                _ => 0xffu
            });
            if (index == 2 || index == 3)
            {
                remaining = (value & 0xffffff) + 1;
                toCartridge = index == 2;
                bus.cartridge.FlashDmaStart = Registers[1];
                dmaCycles = DmaDuration(Registers[1], remaining);
                Registers[4] |= 1u;
                Transfer();
            }
        }
    }
}
