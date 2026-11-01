using PX86.PS2Emulator.Memory;
using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP   
{
    public unsafe partial class IOP
    {
        public HWController.HWController hw;
        public static IOP instance;

        //=============================================================== Registers
        public Register32* GPr;
        public Register32* HIloSA;
        public uint* CPr;

        private GCHandle __iopHandle;


        public int[] rc = new int[11];
        public long PerformanceCounter;

        public TLB tlb = new TLB(1);

        //=============================================================== IOP Positioning

        private readonly byte[] _jitIsParked = new byte[1];
        private readonly byte[] _jitIsInterrupted = new byte[1];
        private readonly byte[] _jitSystemHault = new byte[1];
        private GCHandle _gprPin, _hiloPin, _cprPin, _branchPin, _parkPin, _interruptPin, _systemHaultPin, _memMapTablePin, _iCacheRamPtr, _iCacheRomPtr;
        public Register32* GPrPtr;
        public Register32* HIloSAPtr;
        public uint* CPrPtr;
        public TLB.MapEntry* tlbMapTablePtr;
        public ICacheEntry* ICacheRAMPtr;
        public ICacheEntry* ICacheROM0Ptr;
        public ICacheEntry* ICachePtr;

        public bool isReadOrWrite;
        public uint[] newRAM;
        public uint[] execRAM;
        public uint* execMem;

        public int irqAcc = 0;
        public const int irqCycles = 32;
        public enum GprRegs : int
        {
            zero = 0,   // Constant 0

            at = 1,     // Assembler Temporary

            v0 = 2,     // Function Return Value 0
            v1 = 3,     // Function Return Value 1

            a0 = 4,     // Argument 0
            a1 = 5,     // Argument 1
            a2 = 6,     // Argument 2
            a3 = 7,     // Argument 3

            t0 = 8,     // Temporary 0
            t1 = 9,
            t2 = 10,
            t3 = 11,
            t4 = 12,
            t5 = 13,
            t6 = 14,
            t7 = 15,

            s0 = 16,    // Saved 0
            s1 = 17,
            s2 = 18,
            s3 = 19,
            s4 = 20,
            s5 = 21,
            s6 = 22,
            s7 = 23,

            t8 = 24,
            t9 = 25,

            k0 = 26,    // Kernel Temporary 0
            k1 = 27,    // Kernel Temporary 1

            gp = 28,    // Global Pointer
            sp = 29,    // Stack Pointer
            fp = 30,    // Frame Pointer (s8)
            ra = 31     // Return Address
        }
        public int Position
        {
            get
            {
                return (int)((runState->GlobalIndex * 4) | runState->BaseAddress);
            }
            set
            {
                uint gi = 0;
                tlb.TranslateAddress((uint)value, ref runState->BaseAddress, ref gi, ref execRAM, ref execMem);

                if (execRAM == RAM.IOP)
                {
                    ICache = IOP_RAM_Cache;
                    XCache = IOP_RAM_XCache;
                    if (ICacheRAMPtr != null)
                        ICachePtr = ICacheRAMPtr;
                }
                else if (execRAM == RAM.ROM0)
                {
                    ICache = IOP_ROM0_Cache;
                    XCache = IOP_ROM0_XCache;
                    if (ICacheROM0Ptr != null)
                        ICachePtr = ICacheROM0Ptr;
                }

                runState->GlobalAddress = (int)(gi | runState->BaseAddress);
                runState->GlobalIndex = (int)(gi / 4);

                newRAM = execRAM;
                runState->GlobalNewIndex = runState->GlobalIndex;
                runState->GlobalNewAddress = runState->GlobalAddress;
            }
        }

        public void FlushRegisters()
        {
            int I;

            for (I = 0; I <= 31; I++)
            {
                GPr[I].u32 = 0;
                if (I < 3)
                {
                    HIloSA[I].u32 = 0;
                }

                CPr[I] = 0;
            }

            CPr[12] = 0x10900000; //0x00400000; // Status
            CPr[15] = 0x0000001F; // prID
            runState->isInterrupted = false;
            runState->systemHault = false;
        }

    }
}
