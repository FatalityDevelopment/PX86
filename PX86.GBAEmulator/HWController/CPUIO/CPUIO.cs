namespace PX86.GBAEmulator.HWController
{
    public sealed partial class CPUIO
    {
        public ushort IE, IF, WAITCNT;
        public bool IME;
        public ushort Pending => (ushort)(IE & IF);
        public bool IRQ => IME && Pending != 0;
        public void Request(int bit)
        {
            IF |= (ushort)(1 << bit);
        }

        public void Reset()
        {
            IE = 0;
            IF = 0;
            WAITCNT = 0;
            IME = false;
        }
    }
}
