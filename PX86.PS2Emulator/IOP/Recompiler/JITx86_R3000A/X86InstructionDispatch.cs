namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static class X86InstructionDispatch
    {
        public static readonly JITx86_R3000A.X86InstructionSet ActiveInstructionSet = JITx86_R3000A.CreateR3000AInstructionSet();
    }
}
