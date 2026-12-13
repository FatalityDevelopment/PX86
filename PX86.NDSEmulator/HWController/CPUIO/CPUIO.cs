namespace PX86.NDSEmulator.HWController
{
    public sealed partial class CPUIO
    {
        public uint IE, IF;
        public bool IME;
        public uint Pending => IE & IF;
        public bool IRQ => IME && Pending != 0;

        public void Request(int bit)
        {
            IF |= 1u << bit;
        }

        public void Reset()
        {
            IE = IF = 0;
            IME = false;
        }
    }
}
