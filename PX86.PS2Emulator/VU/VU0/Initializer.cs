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
        // Tables the EE's emitted code reads off VU0's register base, allocated once with
        // RuntimeState (see Init): the dense code-page table (one byte per 4 KB EE page) and
        // the host pointer of main RAM (register jumps compare a target's backing with it).
        internal const int CodePageAreaSize = 8192;
        internal static readonly int CodePageAreaOffset = (System.Runtime.CompilerServices.Unsafe.SizeOf<RuntimeState>() + 63) & ~63;
        internal unsafe byte* CodePageArea;
        internal unsafe long* RamPointerCell;

        public unsafe void Init(ref EE.EE ee)
        {
            Cpu = ee;
            instance = this;

            v0registers = (VectorUnit_Registers*)RAM.CPU_REGISTERS_VU0;

            // Allocated before FlushRegisters, which is the first thing to write through the
            // RuntimeState-backed properties -- in the register file's range, so the EE's
            // emitted macro gates address both off the one register base (process lifetime).
            // The EE's dense code-page table (JITx86.CodePageTable) shares this one
            // allocation, after the state: the chain stores test it off the same base.
            runState = (RuntimeState*)Vu0NearMemory.Alloc((nuint)(CodePageAreaOffset + CodePageAreaSize + sizeof(long)));
            CodePageArea = (byte*)runState + CodePageAreaOffset;
            RamPointerCell = (long*)(CodePageArea + CodePageAreaSize);
            // The debugger's memory-watch pool, off the same base (the EE reads its bitmaps there).
            PX86.PS2Emulator.Debugger.MemoryWatches.AllocatePool();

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
