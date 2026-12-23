using System;

namespace PX86.PS2Emulator.Memory
{
    public unsafe partial class TLB
    {
        // JIT slow-memory footers resolve RAMTYPE first.  When x86Mode is enabled the
        // EE/IOP JIT tail-enters the corresponding emitted handler below; when it is
        // disabled it uses the existing managed RAMTYPE thunk.  These pointers are built
        // once and remain stable for the life of this TLB.
        public bool x86Mode = true;

        // EE 0x10000000 hardware-register RAMTYPE.
        // The emitted body directly encodes HW_Read_EE's address switch. Plain backing
        // registers, masks and constant-value cases are native. Device cases which do not
        // expose a native module entry in this package tail through the existing managed
        // implementation until that module entry is wired.
        public delegate* unmanaged<int> HWx86_Read_EE;

        // COP1 hardware-space reader (LWC1). Not built: LWC1 goes through JITx86's
        // NativeCop1EeHwLoad32, the same register read as LW.
        public delegate* unmanaged<int> HWx86_Read_COP1;

        // IOP SBUS/SIF mirror RAMTYPE.  The emitted body directly encodes HW_Read_IOP's
        // switch: the six live SBUS words use the SIF behavior; default is backing storage.
        public delegate* unmanaged<int> HWx86_Read_IOP;

        // IOP 0x1F801000 hardware-register RAMTYPE.  Direct emitted form of
        // HW_Regs_Read_IOP; default is backing storage and live device arms retain the
        // managed fallback only where this package has no direct native module entry.
        public delegate* unmanaged<int> HWx86_Regs_Read_IOP;

        // EE 0x10000000 hardware-register writer.  Direct emitted form of HW_Write_EE for
        // native storage/mask/discard arms; live device arms fall through to the exact
        // implementation when no module-native pointer is available here.
        public delegate* unmanaged<int> HWx86_Write_EE;

        // COP1 hardware-space writer (SWC1). Not built: SWC1 goes through SprKickX86's
        // store32 for the FPRs, the same register write as SW.
        public delegate* unmanaged<int> HWx86_Write_COP1;

        // IOP SBUS/SIF mirror writer.  Direct emitted switch; six live SBUS words retain
        // their merge/side-effect behavior, default is natural-width backing storage.
        public delegate* unmanaged<int> HWx86_Write_IOP;

        // IOP 0x1F801000 register writer.  HW_Regs_Write_IOP is now one width-aware
        // interpreter entry and this is its direct emitted RAMTYPE counterpart.
        public delegate* unmanaged<int> HWx86_Regs_Write_IOP;
    }
}
