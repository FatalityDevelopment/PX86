using PX86;
using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
    public static class X86InstructionDispatch
    {
        private static X86InstructionSet _activeInstructionSet = X86EEInstructionSet.Create();

        public static X86InstructionSet ActiveInstructionSet
        {
            get => _activeInstructionSet;
            set => _activeInstructionSet = value ?? X86EEInstructionSet.Create();
        }

        // Return true when the instruction was emitted natively.
        // Return false when the block must stay on the interpreter path.
        public static bool Emit(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            return _activeInstructionSet.TryEmit(x, p, ref op);
        }
    }
}
}
