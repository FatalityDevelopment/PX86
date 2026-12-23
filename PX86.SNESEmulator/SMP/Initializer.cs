using System;
using System.Runtime.InteropServices;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;

            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS_SMP, GCHandleType.Pinned);
            byte* registers = (byte*)registerPin.AddrOfPinnedObject();
            GPr = (Register*)registers;
            P = registers + 0x10;
            runState = (RuntimeState*)Marshal.AllocHGlobal(sizeof(RuntimeState));
            *runState = default;
            decodeCache = (SPC700.ICacheEntry*)(UnifiedMemory.Base + Memory.MemoryLayout.SMP_ICACHE);
            Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + Memory.MemoryLayout.BREAKPOINTS);
            InitializeExecTable();
            Reset();
        }

        public void Reset()
        {

            Array.Clear(RAM.CPU_REGISTERS_SMP);
            *runState = default;
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = Debugger.Trace.Held(1);
            BreakpointResume = null;
            GPr[PC].u16 = 0xFFC0;
            GPr[SP].u8 = 0xEF;
            *P = 0x02;
            bus.ResetAudio();
            branchTaken = false;
        }
    }
}

