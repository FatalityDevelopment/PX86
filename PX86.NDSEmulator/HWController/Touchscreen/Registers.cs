namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Touchscreen
    {
        private ushort result;
        private int position;
        public bool IsLite;
        // One atomic sample: bit 24 is contact, bits 0..11 and 12..23 are ADC X/Y.
        private volatile int contact;
        public bool PenDown => PenIRQEnabled && (CurrentSample & 0x01000000) != 0;
        private int hostX, hostY, injectedX, injectedY;
        private volatile int injectedContact;
        private volatile bool injected;
        private int adcX1, adcY1, adcX2 = 4080, adcY2 = 3056;
        private int screenX1 = 1, screenY1 = 1, screenX2 = 255, screenY2 = 191;
        public ushort Microphone = 0x800;
        public bool PenIRQEnabled = true;

        public void Deselect()
        {
            position = 0;
            result = 0;
        }
    }
}
