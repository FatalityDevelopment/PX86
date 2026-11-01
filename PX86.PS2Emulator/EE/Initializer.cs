using PX86;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.Memory;

using PX86.PS2Emulator.VU.VU0;
using PX86.PS2Emulator.VU.VU1;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace PX86.PS2Emulator.EE
{
    public partial class EE
    {
        public unsafe void Init()
        {
            string[] s, s2;
            int i;

            instance = this;

            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            InitRegisters();

            //------------------------------------------------------- Flush All Registers
            FlushRegisters();

            //InitializeExecTable();
            tlb.SetExceptions(EXC_TLB_Modification, EXC_TLB_Load_InstFetch, EXC_TLB_Store, EXC_AddressError_LoadFetch, EXC_AddressError_Store, EXC_BusError_Instruction, EXC_BusError_Data);

            runState->GlobalAddress = unchecked((int)0xBFC00000);
            runState->GlobalIndex = 0;
            runState->isBranching = 0;
            runState->GlobalMaxIndex = RAM.EE.Length - 1;
            runState->PollingMode = false;
            runState->pendingInterrupt = false;
            runState->isInterrupted = false;
            runState->wasPolling = false;
            runState->OldRam = 0;
            runState->NewRam = 0;


            execRAM = RAM.EE;

            InitCache();

            InitJITx86Pointers();
            JITx86.InitializeEE(this);
        }
        public unsafe void Reset()
        {
            Position = unchecked((int)0xBFC00000);

            // Reset runs with the CPU stopped. Retain the cache storage and its pins.
            Array.Clear(EE_ROM0_Cache);
            Array.Clear(EE_ROM0_XCache);

            Array.Clear(EE_RAM_Cache);
            Array.Clear(EE_RAM_XCache);

            Array.Clear(EE_EXPANSION_Cache);
            Array.Clear(EE_EXPANSION_XCache);
            // Return the old owner lists and compiled blocks to their existing pools.
            JITx86.ReleaseResetState();

            InitCache();

            FlushRegisters();

            runState->GlobalAddress = unchecked((int)0xBFC00000);
            runState->GlobalIndex = 0;
            runState->isBranching = 0;
            runState->GlobalMaxIndex = RAM.EE.Length - 1;
            runState->PollingMode = false;
            runState->pendingInterrupt = false;
            runState->isInterrupted = false;
            runState->wasPolling = false;
            runState->OldRam = 0;
            runState->NewRam = 0;

            execRAM = RAM.EE;

        }
        public unsafe void InitRegisters()
        {
            // Permanently pin the backing array
            _eeHandle = GCHandle.Alloc(RAM.CPU_REGISTERS_EE, GCHandleType.Pinned);

            uint* basePtr = (uint*)_eeHandle.AddrOfPinnedObject();
            uint* p = basePtr;

            // Layout:
            // GPr[33]  -> 33 * 4 uints
            // HIloSA[3] -> 3 * 4 uints
            // HIloSA1[3] -> 3 * 4 uints
            // CPr[32] -> 32 uints
            // FPr[32] -> 32 uints
            // FCr[32] -> 32 uints
            // FAcc[1] -> 1 uint

            GPr = (Register128*)p; p += 33 * 4;
            HIloSA = (Register128*)p; p += 3 * 4;
            HIloSA1 = (Register128*)p; p += 3 * 4;
            CPr = p; p += 32;
            FPr = (RegisterFloat*)p; p += 32;
            FCr = (RegisterFloat*)p; p += 32;
            FAcc = (RegisterFloat*)p; p += 1;
        }
        public unsafe void InitJITx86Pointers()
        {
            if (_backingPin.IsAllocated)
                return;

            // Pin the unified backing store
            _backingPin = GCHandle.Alloc(RAM.CPU_REGISTERS_EE, GCHandleType.Pinned);

            uint* basePtr = (uint*)_backingPin.AddrOfPinnedObject();
            uint* p = basePtr;

            // Register128 = 16 bytes = 4 uints
            GPrPtr = (Register128*)p; p += 33 * 4;
            HIloSAPtr = (Register128*)p; p += 3 * 4;
            HIloSA1Ptr = (Register128*)p; p += 3 * 4;

            CPrPtr = p; p += 32;

            FPrPtr = (RegisterFloat*)p; p += 32;
            FCrPtr = (RegisterFloat*)p; p += 32;
            FAccPtr = (RegisterFloat*)p; p += 1;

            // Everything below stays EXACTLY as your JIT expects
            _memMapPtr = GCHandle.Alloc(tlb.table, GCHandleType.Pinned);
            _iCacheRamPtr = GCHandle.Alloc(EE_RAM_Cache, GCHandleType.Pinned);
            _iCacheRomPtr = GCHandle.Alloc(EE_ROM0_Cache, GCHandleType.Pinned);
            _iCacheExpansionPtr = GCHandle.Alloc(EE_EXPANSION_Cache, GCHandleType.Pinned);

            tlbMapTablePtr = (TLB.MapEntry*)_memMapPtr.AddrOfPinnedObject();
            ICacheRAMPtr = (R5900.ICacheEntry*)_iCacheRamPtr.AddrOfPinnedObject();
            ICacheROM0Ptr = (R5900.ICacheEntry*)_iCacheRomPtr.AddrOfPinnedObject();
            ICacheExpansionPtr = (R5900.ICacheEntry*)_iCacheExpansionPtr.AddrOfPinnedObject();

            ICachePtr = ICacheROM0Ptr;

            x86CtxPtr = (JITx86.EEJitContext*)NativeMemory.AlignedAlloc(
                (nuint)sizeof(JITx86.EEJitContext), 16);

            *x86CtxPtr = default;

            x86CtxPtr->GPrPtr = GPrPtr;
            x86CtxPtr->HIloSAPtr = HIloSAPtr;
            x86CtxPtr->HIloSA1Ptr = HIloSA1Ptr;
            x86CtxPtr->CPrPtr = CPrPtr;
            x86CtxPtr->FPrPtr = FPrPtr;
            x86CtxPtr->FCrPtr = FCrPtr;
            x86CtxPtr->FAccPtr = FAccPtr;
        }
        public unsafe void LinkVectorUnit0(ref VU0 vu0)
        {
            VectorUnit0 = vu0;
            JITx86.InitializeEE(this);

            //_v0Ptr = GCHandle.Alloc(VectorUnit0.v0registers, GCHandleType.Pinned);
            _v0Ptr = GCHandle.Alloc(RAM.CPU_REGISTERS_VU0, GCHandleType.Pinned);
            vu0RegistersPtr = (VU.VU0.VectorUnit_Registers*)_v0Ptr.AddrOfPinnedObject();

            x86CtxPtr->Vu0RegistersPtr = vu0RegistersPtr;
        }
        public void LinkVectorUnit1(ref VU1 vu1)
        {
            VectorUnit1 = vu1;
        }
    }
}
