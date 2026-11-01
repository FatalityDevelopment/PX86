using ICacheEntry = global::PX86.RSP.ICacheEntry;
namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;
    using X86BlockShape = global::PX86.N64Emulator.JITx86_VR4300.X86BlockShape;
    using IndexSet = global::PX86.N64Emulator.JITx86_VR4300.IndexSet;
    using IndexMap = global::PX86.N64Emulator.JITx86_VR4300.IndexMap;
    using JITx86ExecutableMemory = global::PX86.N64Emulator.JITx86_VR4300.JITx86ExecutableMemory;
    using OwnerStore = global::PX86.N64Emulator.JITx86_VR4300.OwnerStore;
    public static unsafe partial class JITx86_RSP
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
                if (op.Width != 4 || (p.EmittingDelaySlot && IsControlFlow(index)))
                {
                    X86BlockEmitter.EmitExceptionExitBlock(x, p, p.CurrentIndex, RspUnknownInstruction);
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
                if (!p.DeferDirectLoadCount)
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
