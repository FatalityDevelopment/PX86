using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        public static SH4 instance = null!;

        public SH4()
        {
            instance = this;
        }

        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS_SH4, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            runState->GlobalMaxIndex = -1;
            InitializeExecTable();
            InitICache();
            JITx86.InitializeSH4(this);
        }

        // Power-on reset: architectural register state from the SH7750 manual.
        public void Reset()
        {
            new Span<Register>(GPr, RegisterCount).Clear();
            *runState = default;
            GPr[SR].u32 = 0x700000F0u;
            GPr[FPSCR].u32 = 0x00040001u;
            GPr[VBR].u32 = 0;
            FaultContext = string.Empty;
            // The breakpoint cache keeps only what the debugger sets again after this reset.
            BreakpointResume = null;
            if (BreakpointCount != 0)
            {
                new Span<BreakpointEntry>(SH4_BIOS_Breakpoints, MemoryLayout.SH4_ICACHE_ENTRIES).Clear();
                BreakpointCount = 0;
                Traced = false;
            }
            TraceStop = 1;
            ClearICache();
            Position = 0xA0000000u;
        }
    }
}
