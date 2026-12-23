using System.Runtime.InteropServices;
using PX86.SEGASaturnEmulator.HWController;

namespace PX86.SEGASaturnEmulator.Memory
{
    public sealed unsafe class SoundTLB : IDisposable
    {
        public readonly ushort* ExecRAM;

        public SoundTLB()
        {
            ExecRAM = (ushort*)RAM.SCSP_RAM;
        }
        public SCSP scsp = null!;
        public uint LastAccessAddress;
        // The SCSP adds two wait clocks to each 68000 four-clock bus transfer.
        // The transfer itself is part of the instruction's execution time.
        internal const int WaitClocksPerAccess = 2;
        internal int WaitClocks;

        public int TLB_Read(uint address, int bits, out uint value)
        {
            WaitClocks += bits == 32 ? WaitClocksPerAccess * 2 : WaitClocksPerAccess;
            address &= 0xFFFFFF;
            value = 0;
            if (address < 0x100000 && (bits == 8 || (address & 1) == 0))
            {
                byte* ram = (byte*)ExecRAM;
                uint a = address & 0x7FFFF;
                if (Debugger.MemoryWatches.SoundActive) Debugger.MemoryWatches.Test(Debugger.MemoryWatches.Sound, a, bits >> 3, false);
                switch (bits)
                {
                    case 8: value = ram[a]; return 0;
                    case 16: value = (uint)(ram[a] << 8 | ram[a + 1]); return 0;
                    case 32: value = (uint)ram[a] << 24 | (uint)ram[a + 1] << 16 | (uint)ram[(a + 2) & 0x7FFFF] << 8 | ram[(a + 3) & 0x7FFFF]; return 0;
                }
            }
            else if (address >= 0x100000 && address < 0x101000)
            {
                int result = scsp.Read(address & 0xFFF, bits, out value);
                if (result >= 0) return result;
            }
            LastAccessAddress = address;
            return -2;
        }

        public int TLB_Write(uint address, int bits, uint value)
        {
            WaitClocks += bits == 32 ? WaitClocksPerAccess * 2 : WaitClocksPerAccess;
            address &= 0xFFFFFF;
            if (address < 0x100000 && (bits == 8 || (address & 1) == 0))
            {
                byte* ram = (byte*)ExecRAM;
                uint a = address & 0x7FFFF;
                if (Debugger.MemoryWatches.SoundActive) Debugger.MemoryWatches.Test(Debugger.MemoryWatches.Sound, a, bits >> 3, true, value);
                switch (bits)
                {
                    case 8: ram[a] = (byte)value; return 0;
                    case 16: *(ushort*)(ram + a) = (ushort)(value << 8 | (value >> 8 & 255)); return 0;
                    case 32:
                        *(ushort*)(ram + a) = (ushort)(value >> 16 << 8 | value >> 24);
                        *(ushort*)(ram + ((a + 2) & 0x7FFFF)) = (ushort)(value << 8 | (value >> 8 & 255));
                        return 0;
                }
            }
            else if (address >= 0x100000 && address < 0x101000)
            {
                int result = scsp.Write(address & 0xFFF, bits, value);
                if (result >= 0) return result;
            }
            LastAccessAddress = address;
            return -2;
        }

        public void Dispose() { }
    }
}
