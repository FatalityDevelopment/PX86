using System;
using System.Runtime.InteropServices;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;

            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS_SCPU, GCHandleType.Pinned);
            byte* registers = (byte*)registerPin.AddrOfPinnedObject();

            GPr = (Register*)registers;
            P = registers + 0x30;
            PBR = registers + 0x31;
            DBR = registers + 0x32;
            runState = (RuntimeState*)Marshal.AllocHGlobal(sizeof(RuntimeState));
            *runState = default;

            decodeCache = (W65C816.ICacheEntry*)(UnifiedMemory.Base + Memory.MemoryLayout.SCPU_ICACHE);
            Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + Memory.MemoryLayout.BREAKPOINTS);
            InitializeExecTable();
            // Reset is performed after the host loads a cartridge.
        }

        public int Reset()
        {
            if (!registerPin.IsAllocated)
                return HardwareUnavailable;

            if (bus.cartridge.ROMSize == 0)
                return HardwareUnavailable;

            // WRAM instructions self-validate their raw bytes; no cache clear is needed.
            Array.Clear(RAM.CPU_REGISTERS_SCPU);
            *runState = default;
            // The launch clear emptied the breakpoint cache; the debugger sets its records again.
            BreakpointCount = Debugger.Trace.Held(0);
            BreakpointResume = null;
            runState->Emulation = true;
            *P = FLAG_I | FLAG_M | FLAG_X;
            GPr[S].u16 = 0x01FF;
            GPr[PC].u16 = 0;

            int result = bus.Read_SCPU(this, 0x00FFFC, TMP, 16);
            if (result != 0)
                return result;

            GPr[PC].u16 = GPr[TMP].u16;
            runState->Count = 0;
            runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
            return 0;
        }

    }
}
