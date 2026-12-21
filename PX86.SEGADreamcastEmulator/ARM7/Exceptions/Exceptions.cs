namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;
        // A debugger breakpoint: the opcode at PC has not run.
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        // What stopped the sound CPU, for the code a run returned.
        public string GetExceptionDetails(int code) =>
            $"{(FaultContext.Length != 0 ? FaultContext : $"ARM7 opcode {runState->Opcode:X8} at {runState->FaultPC:X8} failed.")}\nARM7 PC={Position:X8} OPCODE={runState->Opcode:X8} CPSR={*CPSR:X8} code={code}.";
    }
}
