using PX86;
using PX86.PS2Emulator.Memory;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU0
{
    public partial class VU0
    {
        [DllImport("kernel32.dll")]
        private static extern unsafe void* VirtualAlloc(void* address, nuint size, uint type, uint protect);

        // Tables the EE's emitted code reads off VU0's register base, allocated once with
        // RuntimeState (see Init): the dense code-page table (one byte per 4 KB EE page) and
        // the COP2 address table (128 rows of 16 bytes).
        internal const int CodePageAreaSize = 8192;
        internal const int Cop2AddressAreaSize = 128 * 16;
        internal static readonly int CodePageAreaOffset = (System.Runtime.CompilerServices.Unsafe.SizeOf<RuntimeState>() + 63) & ~63;
        internal unsafe byte* CodePageArea;
        internal unsafe byte* Cop2AddressArea;

        // Zeroed memory within 1 GB of target when a 64 KB slot is free there, else anywhere.
        // Startup only: the search is up to tens of thousands of VirtualAlloc calls.
        internal static unsafe void* AllocNear(void* target, nuint size)
        {
            if (OperatingSystem.IsWindows())
            {
                ulong t = (ulong)target & ~0xFFFFUL;
                for (ulong d = 0x10000; d < 0x40000000UL; d += 0x10000)
                {
                    void* p = VirtualAlloc((void*)(t + d), size, 0x3000, 0x04);   // MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE
                    if (p != null) return p;
                    if (t > d)
                    {
                        p = VirtualAlloc((void*)(t - d), size, 0x3000, 0x04);
                        if (p != null) return p;
                    }
                }
            }
            return System.Runtime.InteropServices.NativeMemory.AllocZeroed(size);
        }

        public unsafe void Init(ref EE.EE ee)
        {
            Cpu = ee;
            instance = this;

            _vu0Pin = GCHandle.Alloc(RAM.CPU_REGISTERS_VU0, GCHandleType.Pinned);
            v0registers = (VectorUnit_Registers*)_vu0Pin.AddrOfPinnedObject();

            // Allocated before FlushRegisters, which is the first thing to write through the
            // RuntimeState-backed properties -- near the (pinned) register file, so the EE's
            // emitted macro gates address both off the one register base (process lifetime).
            // The EE's dense code-page table (JITx86.CodePageTable) shares this one
            // allocation, after the state: the chain stores test it off the same base.
            runState = (RuntimeState*)AllocNear(v0registers, (nuint)(CodePageAreaOffset + CodePageAreaSize + Cop2AddressAreaSize));
            CodePageArea = (byte*)runState + CodePageAreaOffset;
            Cop2AddressArea = CodePageArea + CodePageAreaSize;

            MarkMacroTableWrites();

            //------------------------------------------------------- Flush All Registers
            FlushRegisters();

            //InitializeMacroTable();
            //InitializeMicroLowerTable();
            //InitializeMicroUpperTable();

            CodeMem = RAM.VU0_CODE;
            DataMem = RAM.VU0_DATA;

            // The chain image is part of building VU0, exactly as VU1 and the EE
            // build theirs from their own Init. It does not consult any switch:
            // the image always exists, and what runs is decided per call.
            VU0_JITx86.Initialize(this);
            VU0_V2.Initialize(this);

        }

    }
}
