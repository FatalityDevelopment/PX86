using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;

            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            HIlo = GPr + 34;
            CPr = (ulong*)(HIlo + 2);
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            InitializeExecTable();
            JITx86_VR4300.InitializeVR4300(this);
            Reset();
            bus.mi.Link(this);
        }

        public void Reset()
        {
            if (runState == null)
                return;

            Array.Clear(RAM.CPU_REGISTERS);
            Array.Clear(FPU_REGISTERS);
            runState->FCR31 = 0;
            Array.Clear(tlb.Entries);
            InvalidateInstructionCache();
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = 0;
            BreakpointResume = null;
            breakpointRequests.Clear();
            *runState = default;
            runState->RefreshedStatus = NoRefreshedStatus;
            runState->GlobalIndex = 0xffffffffbfc00000UL >> 2;
            
            CPr[1] = 31;
            CPr[Status] = 0x00400004;
            CPr[15] = 0x00000b00;
            CPr[Config] = 0x7006e463;
            *tlb.Mode = TLB.Kernel;
            tlb.Invalidate();
            LastError = string.Empty;
            bus.mi.SynchronizeCPUInterrupt();
        }
    }
}
