namespace PX86.SEGADreamcastEmulator.HWController
{
    // G2 expansion slot (0x00600000). No modem module is fitted: the boot ROM reads
    // the module ID (0x00600004 = 0x10 when present) and skips the modem otherwise.
    public sealed class Modem
    {
        private readonly HWController hw;

        public Modem(HWController hw) => this.hw = hw;

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            return 0;
        }

        public int Write(uint address, int bits, uint value) => 0;
    }
}
