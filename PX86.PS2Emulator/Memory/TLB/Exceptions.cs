using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

namespace PX86.PS2Emulator.Memory
{
    public partial class TLB
    {
        private int EXC_TLB_Modification;
        private int EXC_TLB_Load_InstFetch;
        private int EXC_TLB_Store;
        private int EXC_AddressError_LoadFetch;
        private int EXC_AddressError_Store;
        private int EXC_BusError_Instruction;
        private int EXC_BusError_Data;

        public void SetExceptions(int excTLBModification, int excTLBLoadInstFetch, int excTLBStore, int excAddressErrorLoadFetch, int excAddressErrorStore, int excBusErrorInstruction, int excBusErrorData)
        {
            EXC_TLB_Modification = excTLBModification;
            EXC_TLB_Load_InstFetch = excTLBLoadInstFetch;
            EXC_TLB_Store = excTLBStore;
            EXC_AddressError_LoadFetch = excAddressErrorLoadFetch;
            EXC_AddressError_Store = excAddressErrorStore;
            EXC_BusError_Instruction = excBusErrorInstruction;
            EXC_BusError_Data = excBusErrorData;

            // The emitted hardware routines report this same code for an unsupported
            // width, so build the direct RAMTYPE handlers once it is known.
            BuildHwX86();
        }
    }
}
