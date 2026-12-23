using ICacheEntry = PX86.DSP16.ICacheEntry;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS_DSP, GCHandleType.Pinned);
            R = (ushort*)registerPin.AddrOfPinnedObject();
            statePin = GCHandle.Alloc(state, GCHandleType.Pinned);
            runState = (RuntimeState*)statePin.AddrOfPinnedObject();
            ramInstructionPin = GCHandle.Alloc(DSP_RAM_Cache, GCHandleType.Pinned);
            romInstructionPin = GCHandle.Alloc(DSP_ROM_Cache, GCHandleType.Pinned);
            ramExecutionPin = GCHandle.Alloc(DSP_RAM_XCache, GCHandleType.Pinned);
            romExecutionPin = GCHandle.Alloc(DSP_ROM_XCache, GCHandleType.Pinned);
            ramInstructions = (ICacheEntry*)ramInstructionPin.AddrOfPinnedObject();
            romInstructions = (ICacheEntry*)romInstructionPin.AddrOfPinnedObject();
            ramExecutors = (XCacheEntry*)ramExecutionPin.AddrOfPinnedObject();
            romExecutors = (XCacheEntry*)romExecutionPin.AddrOfPinnedObject();
            RegionCaches = [DSP_RAM_Cache, DSP_ROM_Cache];
            RegionXCaches = [DSP_RAM_XCache, DSP_ROM_XCache];
            InitializeExecTable();
            Reset();
        }

        public void Reset()
        {
            Array.Clear(RAM.CPU_REGISTERS_DSP);
            Array.Clear(RAM.DSP_STACKS);
            Array.Clear(RAM.DSP_STACK_DEPTH);
            Array.Clear(state);
            ResetBreakpoints();
            ResetNativeCache();
            R[8] = R[9] = R[10] = R[11] = 0xFFFF;
            R[SR] = 0x0A00;
            SetExecutionAddress(0x8000);
            LastError = string.Empty;
        }
    }
}
