using System;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;

            registerPin = System.Runtime.InteropServices.GCHandle.Alloc(Memory.RAM.CPU_REGISTERS_GSU, System.Runtime.InteropServices.GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            runState = (RuntimeState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            decodeCache = (PX86.GSU.ICacheEntry*)(UnifiedMemory.Base + Memory.MemoryLayout.GSU_ICACHE);
            Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + Memory.MemoryLayout.BREAKPOINTS);
            InitializeExecTable();
            Reset();
        }

        public void Reset()
        {
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = Debugger.Trace.Held(2);
            PipelineAddress = Started;
            BreakpointResume = null;
            Array.Clear(Memory.RAM.CPU_REGISTERS_GSU);

            runState->GlobalIndex = 0;
            Array.Clear(cache);
            Array.Clear(cacheValid);
            Array.Clear(pixel0);
            Array.Clear(pixel1);
            pixel0Offset = -1;
            pixel1Offset = -1;
            pixel0Mask = 0;
            pixel1Mask = 0;
            status = 0;
            cacheBase = 0;
            lastRAMAddress = 0;
            programBank = 0;
            romBank = 0;
            ramBank = 0;
            screenBase = 0;
            screenMode = 0;
            color = 0;
            plotOptions = 0;
            config = 0;
            clockSelect = 0;
            backupRAM = 0;
            pipeline = 1;
            romBuffer = 0;
            romDelay = 0;
            ramDelay = 0;
            pendingRAMAddress = 0;
            pendingRAMData = 0;
            credit = 0;
            synchronizedCount = 0;
            pcWritten = false;
            ResetPrefixes();
        }

    }
}
