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
        public unsafe void Init(ref EE.EE ee)
        {
            Cpu = ee;
            instance = this;

            // Allocated before FlushRegisters, which is the first thing to write
            // through the RuntimeState-backed properties.
            runState = (RuntimeState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));

            _vu0Pin = GCHandle.Alloc(RAM.CPU_REGISTERS_VU0, GCHandleType.Pinned);
            v0registers = (VectorUnit_Registers*)_vu0Pin.AddrOfPinnedObject();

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
