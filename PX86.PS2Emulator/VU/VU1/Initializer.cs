using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU1
{
    public partial class VU1
    {
        public unsafe void Init(ref EE.EE ee)
        {
            Cpu = ee;
            instance = this;

            // Process-lifetime execution state. Allocated before FlushRegisters, which
            // is the first thing to write through the RuntimeState-backed properties.
            runState = (RuntimeState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));

            _vu1Pin = GCHandle.Alloc(RAM.CPU_REGISTERS_VU1, GCHandleType.Pinned);
            v1registers = (VectorUnit_Registers*)_vu1Pin.AddrOfPinnedObject();
            // Native address of the VU1 register file for the EE JIT's VU0 macro
            // loads/stores that hit the VU1 register window (VU0 data qwords 0x400-0x43F).
            NativeRegistersAddress = (ulong)_vu1Pin.AddrOfPinnedObject().ToInt64();

            //------------------------------------------------------- Flush All Registers
            FlushRegisters();

            //InitializeMicroLowerTable();
            //InitializeMicroUpperTable();

            CodeMem = RAM.VU1_CODE;
            DataMem = RAM.VU1_DATA;

            // The transfer loop is emitted code and writes the staging buffer, so it
            // needs a stable address for it. The buffer is fixed at 4096 words and is
            // never reallocated, so the pin is permanent.
            _xgkickStagingPin = GCHandle.Alloc(xgkickStaging, GCHandleType.Pinned);
            runState->XgkickStagingBase = (ulong)_xgkickStagingPin.AddrOfPinnedObject().ToInt64();

            // Built with the core, unconditionally, the same way EE.Init builds the
            // EE's chain. Whether VU1 executes native or interpreted is VIF's call,
            // made per run, not something this depends on.
            VU1_JITx86.Initialize(this);

            // The other half of the GIF hand-off: when the GIF was built first its
            // admission entry already exists, so take it now. GIFx86 publishes it
            // the other way round when VU1 was built first.
            if (Gif.instance != null)
                PublishGifNativeEntries(Gif.instance);
        }

    }
}
