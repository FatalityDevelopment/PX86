namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static class X86InstructionDispatch
    {
        public static readonly JITx86_ARM7.X86InstructionSet ActiveInstructionSet = JITx86_ARM7.CreateARM7InstructionSet();
    }
}
