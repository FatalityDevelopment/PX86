using RSPAssembly = PX86.RSP;


namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        public void Reset()
        {
            uint pc = State->PC, status = State->Status;
            System.Runtime.InteropServices.NativeMemory.Clear(State, (nuint)sizeof(RspState));
            State->PC = pc;
            State->Status = status;
            System.Runtime.InteropServices.NativeMemory.Clear(instructionCache, 1024 * (nuint)sizeof(RSPAssembly.ICacheEntry));
            JITx86_RSP.ResetJitMetadata();
            ResetBreakpoints();
            executed = sliceLimit = faultCode = 0;
            singleIssue = false;
            State->IsBranching = 0;
            State->BranchTarget = 0;
            FaultPC = FaultInstruction = 0;
            FaultIndex = -1;
            State->Vco = State->Vcc = 0;
            State->Vce = 0;
            State->DividerInput = State->DividerResult = 0;
            State->DividerHigh = 0;
        }
    }
}
