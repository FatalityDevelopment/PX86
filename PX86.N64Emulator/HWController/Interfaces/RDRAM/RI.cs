namespace PX86.N64Emulator.HWController
{
    // RDRAM Interface controller. The RDRAM chip register window is distinct.
    public sealed partial class RI
    {
        private readonly uint[] registers = new uint[8];

        public void Reset()
        {
            Array.Clear(registers);
        }

        public uint Read(uint address)
        {
            uint index = (address & 0xffff) >> 2;
            return index < registers.Length ? registers[index] : 0;
        }

        public void Write(uint address, uint value)
        {
            uint index = (address & 0xffff) >> 2;
            if (index < registers.Length)
                registers[index] = value;
        }
    }
}
