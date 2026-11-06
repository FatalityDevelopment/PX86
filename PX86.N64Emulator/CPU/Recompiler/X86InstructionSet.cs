using ICacheEntry = global::PX86.VR4300.ICacheEntry;
namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
    {
        public delegate bool X86NativeEmitter(X64Emitter x, X64RegPlan p, ref ICacheEntry op);
        public delegate void X86NativeVoidEmitter(X64Emitter x, X64RegPlan p, ref ICacheEntry op);

        public sealed class X86InstructionSet
        {
            private readonly X86NativeEmitter[] _emitters;
            public readonly string Name;

            public X86InstructionSet(string name, int tableSize = 256)
            {
                Name = name;
                _emitters = new X86NativeEmitter[tableSize];
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Set(int opIndex, X86NativeEmitter emitter)
            {
                if ((uint)opIndex >= (uint)_emitters.Length || emitter == null)
                    return;

                _emitters[opIndex] = emitter;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Set(int opIndex, X86NativeVoidEmitter emitter)
            {
                if ((uint)opIndex >= (uint)_emitters.Length || emitter == null)
                    return;

                _emitters[opIndex] = (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                {
                    emitter(x, p, ref op);
                    return true;
                };
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryEmit(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
            {
                int index = op.Index;
                // The interpreter tests for an interrupt before every instruction.
                X86BlockEmitter.EmitInstructionCheck(x, p, p.CurrentIndex);
                if (op.Width != 4)
                {
                    X86BlockEmitter.EmitExceptionExitBlock(x, p, p.CurrentIndex, CPU.InstructionModeViolation);
                    return true;
                }
                if (p.EmittingDelaySlot && IsControlFlow(index))
                {
                    X86BlockEmitter.EmitExceptionExitBlock(x, p, p.CurrentIndex, CPU.UnknownInstruction);
                    return true;
                }
                if ((uint)index >= (uint)_emitters.Length)
                    return false;

                X86NativeEmitter emitter = _emitters[index];
                if (emitter == null)
                    return false;

                if (!emitter(x, p, ref op))
                    return false;

                // Terminal emitters own their return/retirement. Runtime faults jump
                // past this point, so only successful nonterminal instructions retire.
                if (op.Index != global::PX86.VR4300.OpIndexes.ASM_SYSCALL &&
                    op.Index != global::PX86.VR4300.OpIndexes.ASM_BREAK &&
                    op.Index != global::PX86.VR4300.OpIndexes.ASM_ERET &&
                    !p.DeferDirectLoadCount)
                    X86BlockEmitter.EmitRetireCount(x, p);
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool HasEmitter(int opIndex)
            {
                return (uint)opIndex < (uint)_emitters.Length && _emitters[opIndex] != null;
            }
        }
    }
}
