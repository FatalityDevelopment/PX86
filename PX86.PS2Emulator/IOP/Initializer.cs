using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP.Recompiler;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using static PX86.PS2Emulator.EE.EE;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP
{
    public partial class IOP
    {
        public IOP()
        {
            instance = this;
        }

        public unsafe void Init()
        {
            string[] s, s2;
            int i;


            // Pin the unified IOP register backing
            __iopHandle = GCHandle.Alloc(RAM.CPU_REGISTERS_IOP, GCHandleType.Pinned);

            uint* basePtr = (uint*)__iopHandle.AddrOfPinnedObject();
            uint* p = basePtr;

            // Layout:
            // GPr[33]   -> 33 * 1 uint
            // HIloSA[3] -> 3  * 1 uint
            // CPr[32]   -> 32 * 1 uint

            GPr = (Register32*)p; p += 33;
            HIloSA = (Register32*)p; p += 3;
            CPr = p; p += 32;

            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));

            InitializeExecTable();

            tlb.SetExceptions(EXC_TLB_Modification, EXC_TLB_Load, EXC_TLB_Store, EXC_AddrError_LoadFetch, EXC_AddrError_Store, EXC_BusError_Instruction, EXC_BusError_Data);

            runState->GlobalAddress = unchecked((int)0xBFC00000);
            runState->GlobalIndex = 0;
            runState->isBranching = 0;
            runState->GlobalMaxIndex = RAM.IOP.Length - 1;
            runState->PollingMode = false;
            runState->isInterrupted = false;
            runState->wasPolling = false;
            runState->isParked = false;
            runState->OldRam = 0;
            runState->NewRam = 0;


            execRAM = RAM.IOP;
            newRAM = RAM.IOP;

            InitICache();
            InitJITx86Pointers();

            JITx86_R3000A.InitializeIOP(this);

            FlushRegisters();
        }
        public unsafe void Reset()
        {
            CloseIomanFiles();
            Position = unchecked((int)0xBFC00000);

            // Reset runs with the CPU stopped. Retain the cache storage and its pins.
            Array.Clear(IOP_ROM0_Cache);
            Array.Clear(IOP_ROM0_XCache);
            Array.Clear(IOP_RAM_Cache);
            Array.Clear(IOP_RAM_XCache);
            InitICache();

            FlushRegisters();

            runState->GlobalAddress = unchecked((int)0xBFC00000);
            runState->GlobalIndex = 0;
            runState->isBranching = 0;
            runState->GlobalMaxIndex = RAM.IOP.Length - 1;
            runState->PollingMode = false;
            runState->isInterrupted = false;
            runState->wasPolling = false;
            runState->isParked = false;
            runState->OldRam = 0;
            runState->NewRam = 0;

            execRAM = RAM.IOP;
            newRAM = RAM.IOP;
        }

        public unsafe void InitJITx86Pointers()
        {

            if (!_parkPin.IsAllocated)
                _parkPin = GCHandle.Alloc(_jitIsParked, GCHandleType.Pinned);
            if (!_interruptPin.IsAllocated)
                _interruptPin = GCHandle.Alloc(_jitIsInterrupted, GCHandleType.Pinned);
            if (!_systemHaultPin.IsAllocated)
                _systemHaultPin = GCHandle.Alloc(_jitSystemHault, GCHandleType.Pinned);
            if (!_memMapTablePin.IsAllocated)
                _memMapTablePin = GCHandle.Alloc(tlb.table, GCHandleType.Pinned);
            if (!_iCacheRamPtr.IsAllocated)
                _iCacheRamPtr = GCHandle.Alloc(IOP_RAM_Cache, GCHandleType.Pinned);
            if (!_iCacheRomPtr.IsAllocated)
                _iCacheRomPtr = GCHandle.Alloc(IOP_ROM0_Cache, GCHandleType.Pinned);

            uint* basePtr = (uint*)__iopHandle.AddrOfPinnedObject();
            uint* p = basePtr;

            GPrPtr = (Register32*)p; p += 33;
            HIloSAPtr = (Register32*)p; p += 3;
            CPrPtr = p; p += 32;


            tlbMapTablePtr = (TLB.MapEntry*)_memMapTablePin.AddrOfPinnedObject();
            ICacheRAMPtr = (ICacheEntry*)_iCacheRamPtr.AddrOfPinnedObject();
            ICacheROM0Ptr = (ICacheEntry*)_iCacheRomPtr.AddrOfPinnedObject();

            ICachePtr = ICacheROM0Ptr;
        }

        public void LinkHWController(HWController.HWController HW)
        {
            hw = HW;
        }
    }
}
