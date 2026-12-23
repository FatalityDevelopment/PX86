using System.Runtime.InteropServices;
using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;

            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            CPSR = (uint*)(GPr + 20);
            banked = CPSR + 1;
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            decodeCache = (ARM7TDMI.ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.ICACHE);
            Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.BREAKPOINTS);
            InitializeExecTable();
        }

        public int Reset(bool useBIOS)
        {
            if (runState == null || (useBIOS && !bus.BIOSLoaded))
                return HardwareUnavailable;

            Array.Clear(RAM.CPU_REGISTERS);
            *runState = default;

            DecodeMisses = 0;
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = Debugger.Trace.Held(0);
            BreakpointResume = null;
            UseBIOS = useBIOS;
            LastError = string.Empty;
            noBios.Reset();

            if (useBIOS)
            {
                SetStatus(0xd3);
                return 0;
            }

            // Post-BIOS cartridge state. Preserve separate IRQ and SVC stacks.
            SetStatus(0x13);
            GPr[SP].u32 = 0x03007fe0;
            SetStatus(0x12);
            GPr[SP].u32 = 0x03007fa0;
            SetStatus(0x1f);
            GPr[SP].u32 = 0x03007f00;
            runState->Address = 0x08000000;
            runState->GlobalIndex = NoCache;
            bus.ppu.ResetRegisters();
            bus.Registers[0x300] = 1;
            bus.BIOSLatch = NoBios.LatchBoot;
            return 0;
        }
    }
}
