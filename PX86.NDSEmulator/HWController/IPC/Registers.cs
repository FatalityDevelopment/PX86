namespace PX86.NDSEmulator.HWController
{
    public sealed partial class IPC
    {
        private readonly CPUIO[] cpuio;
        private readonly ushort[] sync = new ushort[2];
        private readonly ushort[] control = new ushort[2];
        private readonly uint[][] fifo = [new uint[16], new uint[16]];
        private readonly int[] head = new int[2], count = new int[2];
        private readonly uint[] lastRead = new uint[2];

        public IPC(CPUIO arm9, CPUIO arm7)
        {
            cpuio = [arm9, arm7];
        }

        public void Reset()
        {
            Array.Clear(sync);
            Array.Clear(control);
            Array.Clear(head);
            Array.Clear(count);
            Array.Clear(lastRead);
        }
    }
}
