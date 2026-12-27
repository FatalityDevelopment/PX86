using static global::PX86.PS2Emulator.IOP.IOP;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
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
                if (index < 0 || (p.EmittingDelaySlot && IsControlFlow(index)))
                {
                    X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, UnknownInstruction);
                    return true;
                }
                if ((uint)index >= (uint)_emitters.Length)
                    return false;

                X86NativeEmitter emitter = _emitters[index];
                if (emitter == null)
                    return false;

                p.HotIn = p.HotAluGpr;
                p.HotAluGpr = 0;
                if (!emitter(x, p, ref op))
                    return false;

                // Terminal emitters own their return/retirement. Runtime faults jump
                // past this point, so only successful nonterminal instructions retire.
                if (op.Index != global::PX86.R3000A.OpIndexes.ASM_SYSCALL &&
                    op.Index != global::PX86.R3000A.OpIndexes.ASM_BREAK &&
                    !IsUnconditionalTrap(op.Index))
                    p.PendingCount++;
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
