#nullable disable
using ISA = PX86.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        public static class X86InstructionDispatch
        {
            private static X86InstructionSet _activeInstructionSet = X86SH4InstructionSet.Create();

            public static X86InstructionSet ActiveInstructionSet
            {
                get => _activeInstructionSet;
                set => _activeInstructionSet = value ?? X86SH4InstructionSet.Create();
            }

            // Return true when the instruction was emitted natively.
            // Return false when the block must stay on the interpreter path.
            public static bool Emit(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                _activeInstructionSet.TryEmit(x, p, ref op);
        }
    }
}
