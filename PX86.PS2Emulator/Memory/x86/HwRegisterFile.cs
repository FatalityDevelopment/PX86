using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.Memory.X86
{
    // ==================================================================================
    //  The EE hardware register file, at a fixed address.
    //
    //  RAM.HW_REGS is the 64 KB block behind 0x10000000. Native hardware modules mirror
    //  their registers into it so a guest read of an untrapped offset is a plain load,
    //  and the EE's emitted slow path reaches it the same way. Pinned once for the life
    //  of the process so emitted code can bake the address in as an immediate.
    //
    //  The array is the same storage either way -- managed code that indexes
    //  RAM.HW_REGS and emitted code that dereferences this pointer see one copy.
    // ==================================================================================
    internal static unsafe class HwRegisterFile
    {
        private static readonly GCHandle eeHandle;
        private static readonly GCHandle iopHandle;

        internal static readonly uint* Ee;
        internal static readonly uint* Iop;

        static HwRegisterFile()
        {
            eeHandle = GCHandle.Alloc(RAM.HW_REGS, GCHandleType.Pinned);
            iopHandle = GCHandle.Alloc(RAM.IOP_HW_REGS, GCHandleType.Pinned);
            Ee = (uint*)eeHandle.AddrOfPinnedObject();
            Iop = (uint*)iopHandle.AddrOfPinnedObject();
        }
    }
}
