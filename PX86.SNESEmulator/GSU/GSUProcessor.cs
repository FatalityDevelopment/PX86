using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor : System.IDisposable
    {
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        public readonly Bus bus;

        public GSUProcessor(Bus memory)
        {
            bus = memory;
            Init();
        }

        public void Dispose()
        {
            if (runState != null) System.Runtime.InteropServices.NativeMemory.Free(runState);
            decodeCache = null;
            runState = null;
            if (registerPin.IsAllocated)
                registerPin.Free();
            GPr = null;
        }
    }
}
