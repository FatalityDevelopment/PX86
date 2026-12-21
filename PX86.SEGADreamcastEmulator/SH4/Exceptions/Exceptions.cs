namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        // Emulator results (execution stops, nothing is delivered to the guest).
        public const int NoError = 0;
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;
        // Fast boot: the boot ROM reached its first system call.
        public const int FastBootReturn = -3;
        // A debugger breakpoint: the opcode at PC has not run.
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        // Guest exceptions travel as ExceptionCode - EXPEVT.
        public const int ExceptionCode = -0x10000;
        public const uint EXPEVT_TLB_MISS_READ = 0x040;
        public const uint EXPEVT_TLB_MISS_WRITE = 0x060;
        public const uint EXPEVT_INITIAL_PAGE_WRITE = 0x080;
        public const uint EXPEVT_TLB_PROTECT_READ = 0x0A0;
        public const uint EXPEVT_TLB_PROTECT_WRITE = 0x0C0;
        public const uint EXPEVT_ADDRESS_READ = 0x0E0;
        public const uint EXPEVT_ADDRESS_WRITE = 0x100;
        public const uint EXPEVT_FPU = 0x120;
        public const uint EXPEVT_TRAPA = 0x160;
        public const uint EXPEVT_ILLEGAL = 0x180;
        public const uint EXPEVT_SLOT_ILLEGAL = 0x1A0;
        public const uint EXPEVT_USER_BREAK = 0x1E0;
        public const uint EXPEVT_FPU_DISABLE = 0x800;
        public const uint EXPEVT_SLOT_FPU_DISABLE = 0x820;

        public const int EXC_ADDRESS_READ = ExceptionCode - (int)EXPEVT_ADDRESS_READ;
        public const int EXC_ADDRESS_WRITE = ExceptionCode - (int)EXPEVT_ADDRESS_WRITE;
        public const int EXC_ILLEGAL = ExceptionCode - (int)EXPEVT_ILLEGAL;
        public const int EXC_SLOT_ILLEGAL = ExceptionCode - (int)EXPEVT_SLOT_ILLEGAL;
        public const int EXC_FPU_DISABLE = ExceptionCode - (int)EXPEVT_FPU_DISABLE;

        // Undecodable opcodes stop emulation instead of entering the guest handler. An operating
        // system (address translation on) handles the faults of its programs itself.
        public bool breakOnException = true;
        internal bool StopAtUndefined => breakOnException && !tlb.Translating;

        public uint ExceptionCount => runState->ExceptionCount;
        public uint InterruptCount => runState->InterruptCount;
        public uint LastExceptionCode => runState->LastExceptionCode;
        public uint LastExceptionPC => runState->LastExceptionPC;

        // What stopped emulation, for the code a run returned; 'deviceError' when a device did.
        public string GetExceptionDetails(int code, string deviceError = "")
        {
            SelectRegion();
            // The recompiler does not keep the opcode; only a fetch that failed (a fault context) has none.
            if ((code != HardwareUnavailable || runState->Opcode == 0 && FaultContext.Length == 0) && (uint)runState->GlobalIndex < (uint)RegionEntries[runState->Region])
                runState->Opcode = execRAM[runState->GlobalIndex];
            string reason = deviceError.Length != 0 ? deviceError : FaultContext.Length != 0 ? FaultContext
                : code == UnknownInstruction ? $"Undefined SH4 opcode {runState->Opcode:X4} at {Position:X8}."
                : $"SH4 opcode {runState->Opcode:X4} ({PX86.SH4.Disassemble((ushort)runState->Opcode)}) at {Position:X8} failed ({code}).";
            return $"{reason}\nSH4 PC={Position:X8} OPCODE={runState->Opcode:X4} code={code}; last bus access={tlb.LastAccessAddress:X8} / {tlb.LastAccessWidth} bits / {(tlb.LastAccessWrite ? "write" : "read")}.\n{regDump()}";
        }
    }
}
