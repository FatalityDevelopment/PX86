using System.Runtime.InteropServices;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        public const int CR = 18, SR = 19;
        public ushort* R;
        private GCHandle registerPin, statePin;
        private readonly RuntimeState[] state = new RuntimeState[1];
        public RuntimeState* runState;
    }
}
