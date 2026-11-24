using ICacheEntry = PX86.Gekko.ICacheEntry;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;

            registerPin = GCHandle.Alloc(RAM.CPU_REGISTERS_GEKKO, GCHandleType.Pinned);
            uint* registers = (uint*)registerPin.AddrOfPinnedObject();

            GPr = (Register32*)registers;
            FPr = (FloatingRegister*)(registers + 32);
            SPr = registers + 160;
            SR = registers + 1184;
            CR = registers + 1200;
            MSR = registers + 1201;
            FPSCR = registers + 1202;

            statePin = GCHandle.Alloc(state, GCHandleType.Pinned);
            runState = (RuntimeState*)statePin.AddrOfPinnedObject();
            RegionCaches = [GEKKO_RAM_Cache, GEKKO_ROM_Cache, [], [], GEKKO_LOCKED_Cache];
            RegionXCaches = [GEKKO_RAM_XCache, GEKKO_ROM_XCache, [], [], GEKKO_LOCKED_XCache];

            ramInstructionPin = GCHandle.Alloc(GEKKO_RAM_Cache, GCHandleType.Pinned);
            romInstructionPin = GCHandle.Alloc(GEKKO_ROM_Cache, GCHandleType.Pinned);
            lockedInstructionPin = GCHandle.Alloc(GEKKO_LOCKED_Cache, GCHandleType.Pinned);
            ramExecutionPin = GCHandle.Alloc(GEKKO_RAM_XCache, GCHandleType.Pinned);
            romExecutionPin = GCHandle.Alloc(GEKKO_ROM_XCache, GCHandleType.Pinned);
            lockedExecutionPin = GCHandle.Alloc(GEKKO_LOCKED_XCache, GCHandleType.Pinned);
            ramInstructionPointer = (ICacheEntry*)ramInstructionPin.AddrOfPinnedObject();
            romInstructionPointer = (ICacheEntry*)romInstructionPin.AddrOfPinnedObject();
            lockedInstructionPointer = (ICacheEntry*)lockedInstructionPin.AddrOfPinnedObject();
            ramExecutionPointer = (XCacheEntry*)ramExecutionPin.AddrOfPinnedObject();
            romExecutionPointer = (XCacheEntry*)romExecutionPin.AddrOfPinnedObject();
            lockedExecutionPointer = (XCacheEntry*)lockedExecutionPin.AddrOfPinnedObject();


            InitializeExecTable();
            Reset();
        }

        public void Reset()
        {
            JITx86_Gekko.Invalidate(this);
            Array.Clear(RAM.CPU_REGISTERS_GEKKO);
            Array.Clear(state);
            Array.Clear(RAM.LOCKED_CACHE);
            tlb.InvalidateDataTranslations();
            tlb.InvalidateInstructionTranslations();
            InterruptPending = false;

            execRAM = RAM.IPL;
            ICache = GEKKO_ROM_Cache;
            XCache = GEKKO_ROM_XCache;
            runState->BaseAddress = 0xFFF00000;
            runState->GlobalIndex = 0x100 >> 2;
            *MSR = 0x00000040;
            tlb.SelectDataMap();
            JITx86_Gekko.PrepareRuntimeState(this);
            SPr[287] = 0x00083214; // PVR: Gekko processor revision.
            SPr[DEC] = uint.MaxValue;
            LastError = string.Empty;
        }
    }
}
