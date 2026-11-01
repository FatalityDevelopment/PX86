using PX86;
using PX86.PS2Emulator.Memory;

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        public static EE instance;

        //=============================================================== Registers

        // Pointer views onto RAM.CPU_REGISTERS_EE
        public Register128* GPr;      // 33
        public Register128* HIloSA;   // 3
        public Register128* HIloSA1;  // 3
        public uint* CPr;      // 32
        public RegisterFloat* FPr;    // 32
        public RegisterFloat* FCr;    // 32
        public RegisterFloat* FAcc;   // 1
        private GCHandle _backingPin;

        private GCHandle _eeHandle;


        public int[] rc = new int[3];
        public long PerformanceCounter;
        public int overflow1;
        public int overflow2;

        public TLB tlb = new TLB(0);

        private GCHandle _gprPin, _hiloPin, _hilo1Pin, _cprPin, _fprPin, _fcrPin, _faccPin, _branchPin, _v0Ptr, _memMapPtr, _iCacheRamPtr, _iCacheRomPtr, _iCacheExpansionPtr;

        public Register128* GPrPtr;
        public Register128* HIloSAPtr;
        public Register128* HIloSA1Ptr;
        public uint* CPrPtr;
        public RegisterFloat* FPrPtr;
        public RegisterFloat* FCrPtr;
        public RegisterFloat* FAccPtr;
        public TLB.MapEntry* tlbMapTablePtr;
        public R5900.ICacheEntry* ICacheRAMPtr;
        public R5900.ICacheEntry* ICacheROM0Ptr;
        public R5900.ICacheEntry* ICacheExpansionPtr;
        public R5900.ICacheEntry* ICachePtr;

        //=============================================================== EE Positioning

        public bool isReadOrWrite;

        public uint[] newRAM;
        public uint[] execRAM;
        public uint* execMem;

        public int irqAcc = 0;
        public const int irqCheckCycle = 32;

        public long macroCounter = 0;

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
        public ref RegisterFloat rFAcc
        {
            get => ref Unsafe.AsRef<RegisterFloat>(FAccPtr);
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

                if (execRAM == RAM.EE)
                {
                    ICache = EE_RAM_Cache;
                    XCache = EE_RAM_XCache;
                    ICachePtr = ICacheRAMPtr;
                    runState->ICachePtr = (IntPtr)ICacheRAMPtr;
                    runState->OldRam = 1;
                }
                else if (execRAM == RAM.ROM0)
                {
                    ICache = EE_ROM0_Cache;
                    XCache = EE_ROM0_XCache;
                    ICachePtr = ICacheROM0Ptr;
                    runState->ICachePtr = (IntPtr)ICacheROM0Ptr;
                    runState->OldRam = 0;
                }
                else if (execRAM == RAM.EE_EXPANSION_RAM)
                {
                    ICache = EE_EXPANSION_Cache;
                    XCache = EE_EXPANSION_XCache;
                    ICachePtr = ICacheExpansionPtr;
                    runState->ICachePtr = (IntPtr)ICacheExpansionPtr;
                    runState->OldRam = 2;
                }

                runState->GlobalAddress = (int)(gi | runState->BaseAddress);
                runState->GlobalIndex = (int)(gi / 4);
            }
        }

        public void FlushRegisters()
        {
            int I;

            for (I = 0; I <= 31; I++)
            {
                GPr[I] = default;
                CPr[I] = 0;
                FPr[I].u32 = 0;
                FCr[I].u32 = 0;
                if (I < 3)
                {
                    HIloSA[I] = default;
                    HIloSA1[I] = default;
                }

                CPr[I] = 0;
            }

            CPr[0] = 0x00000000; // Index
            CPr[1] = 0x0000003F; // Random
            CPr[2] = 0x00000000; // EntryLo0
            CPr[3] = 0x00000000; // EntryLo1
            CPr[4] = 0x00000000; // Context
            CPr[5] = 0x00000000; // PageMask
            CPr[6] = 0x00000000; // Wired
            CPr[8] = 0x00000000; // BadVaddr
            CPr[9] = 0x00000000; // Count
            CPr[10] = 0x00000000; // EntryHi
            CPr[11] = 0x00000000; // Compare
            CPr[12] = 0x70400004; // Status (BEV=1, kernel mode)
            CPr[13] = 0x00000000; // Cause
            CPr[14] = 0x00000000; // EPC
            CPr[15] = 0x00002E20; // PRId (EE CPU ID)
            CPr[16] = 0x00000440; // Config
            CPr[17] = 0x00000000; // LLAddr
            CPr[18] = 0x00000000; // WatchLo
            CPr[19] = 0x00000000; // WatchHi
            CPr[20] = 0x00000000; // XContext
            CPr[26] = 0x00000000; // ECC
            CPr[27] = 0x00000000; // CacheErr
            CPr[28] = 0x00000000; // TagLo
            CPr[29] = 0x00000000; // TagHi
            CPr[30] = 0x00000000; // ErrorEPC

            FCr[0].u32 = 0x00002E20;
            FCr[31].u32 = 0x01000001;
        }
        public static readonly string[] RegisterName =
        {
            "zero","at","v0","v1",
            "a0","a1","a2","a3",
            "t0","t1","t2","t3",
            "t4","t5","t6","t7",
            "s0","s1","s2","s3",
            "s4","s5","s6","s7",
            "t8","t9","k0","k1",
            "gp","sp","fp","ra"
        };
        public enum EERegisters : int
        {
            zero = 0,
            at = 1,
            v0 = 2,
            v1 = 3,
            a0 = 4,
            a1 = 5,
            a2 = 6,
            a3 = 7,
            t0 = 8,
            t1 = 9,
            t2 = 10,
            t3 = 11,
            t4 = 12,
            t5 = 13,
            t6 = 14,
            t7 = 15,
            s0 = 16,
            s1 = 17,
            s2 = 18,
            s3 = 19,
            s4 = 20,
            s5 = 21,
            s6 = 22,
            s7 = 23,
            t8 = 24,
            t9 = 25,
            k0 = 26,
            k1 = 27,
            gp = 28,
            sp = 29,
            fp = 30,
            ra = 31
        }

        public enum COP0Registers : int
        {
            Index = 0,
            Random = 1,
            EntryLo0 = 2,
            EntryLo1 = 3,
            Context = 4,
            PageMask = 5,
            Wired = 6,
            Reserved7 = 7,
            BadVAddr = 8,
            Count = 9,
            EntryHi = 10,
            Compare = 11,
            Status = 12,
            Cause = 13,
            EPC = 14,
            PRId = 15,
            Config = 16,
            Reserved17 = 17,
            Reserved18 = 18,
            Debug = 19,
            Perf = 20,
            Reserved21 = 21,
            Reserved22 = 22,
            BadPAddr = 23,
            Reserved24 = 24,
            Reserved25 = 25,
            Reserved26 = 26,
            TagLo = 27,
            TagHi = 28,
            ErrorEPC = 30
        }


        uint[] PreservedRegsiters = new uint[300];
        private void SaveRegisters()
        {
            for (int i = 0; i < RAM.CPU_REGISTERS_EE.Length; i++)
                PreservedRegsiters[i] = RAM.CPU_REGISTERS_EE[i];
        }
        private void RestoreRegisters()
        {
            for (int i = 0; i < RAM.CPU_REGISTERS_EE.Length; i++)
                RAM.CPU_REGISTERS_EE[i] = PreservedRegsiters[i];
        }
    }
}
