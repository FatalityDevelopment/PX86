using System.Runtime.InteropServices;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.M68000
{
    public unsafe partial class M68000
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(RAM.M68000_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            SR = (ushort*)(GPr + 19);
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            InitializeExecTable();

        }

        public int Reset()
        {
            Array.Clear(RAM.M68000_REGISTERS);
            *runState = default;
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = Debugger.Trace.Held(0);
            BreakpointResume = null;
            SliceCycles = 0;
            SliceOverrun = 0;

            *SR = S | I;
            Stopped = false;
            LastError = string.Empty;

            int result = tlb.TLB_Read(0, 32, out uint stack);
            if (result < 0)
                return result;
            result = tlb.TLB_Read(4, 32, out uint address);
            if (result < 0)
                return result;
            GPr[A7].u32 = stack;
            GPr[SSP].u32 = stack;
            Position = address;
            return 0;
        }
    }
}
