namespace PX86.N64Emulator
{
    public static class X86InstructionDispatch
    {
        public static readonly JITx86_VR4300.X86InstructionSet ActiveInstructionSet = JITx86_VR4300.CreateVR4300InstructionSet();
    }
}
