using PX86.SEGADreamcastEmulator.ARM7.Recompiler;
using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        private byte* aicaRAM;
        internal uint* WaveWords => (uint*)aicaRAM;
        private ushort* execRAM;

        public static ARM7 instance = null!;

        public ARM7()
        {
            instance = this;
        }

        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS_ARM7, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            CPSR = &GPr[CPSR_SLOT].u32;
            aicaRAM = (byte*)RAM.AICA_RAM;
            execRAM = (ushort*)aicaRAM;
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            InitializeExecTable();
            JITx86_ARM7.InitializeARM7(this);
        }

        // Reset: SVC mode, IRQ/FIQ masked, PC = 0.
        public void Reset()
        {
            new Span<Register>(GPr, RAM.CPU_REGISTERS_ARM7.Length).Clear();
            *runState = default;
            *CPSR = MODE_SVC | I | F;
            SPSR = &GPr[SPSR_SVC].u32;
            FaultContext = string.Empty;
            // The breakpoint cache keeps only what the debugger sets again after this reset.
            BreakpointResume = null;
            if (BreakpointCount != 0)
            {
                new Span<BreakpointEntry>(Breakpoints, MemoryLayout.ARM7_ICACHE_ENTRIES).Clear();
                BreakpointCount = 0;
                Traced = false;
            }
            ClearICache();
        }
    }
}
