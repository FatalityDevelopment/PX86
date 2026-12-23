using System.Runtime.InteropServices;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(RAM.Z80_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            IFF1 = (byte*)(GPr + 13);
            IFF2 = IFF1 + 1;
            IM = IFF2 + 1;
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            InitializeExecTable();

        }

        public void Reset()
        {
            Array.Clear(RAM.Z80_REGISTERS);
            *runState = default;
            BreakpointCount = Debugger.Trace.Held(1);
            BreakpointResume = null;
            SliceCycles = 0;
            instructionClocks = 0;

            InterruptDelay = 0;
            Halted = false;
            LastError = string.Empty;
        }
    }
}
