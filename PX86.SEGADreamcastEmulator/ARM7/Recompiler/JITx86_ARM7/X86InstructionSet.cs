#nullable disable
using System;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.ARMv3;
using ICacheEntry = PX86.ARMv3.ICacheEntry;
using SharedJIT = PX86.SEGADreamcastEmulator.SH4.JITx86;
using static global::PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static unsafe partial class JITx86_ARM7
    {
        public delegate void X86NativeVoidEmitter(X64Emitter x, X64RegPlan p, ref ICacheEntry op);

        // Backend dispatch table: op.Index -> emitter. The emitted x86 never reads ICacheEntry
        // at runtime; ICacheEntry is compile-time truth only.
        public sealed class X86InstructionSet
        {
            private readonly X86NativeVoidEmitter[] _emitters = new X86NativeVoidEmitter[256];
            public readonly string Name;

            public X86InstructionSet(string name) => Name = name;

            public void Set(int opIndex, X86NativeVoidEmitter emitter) => _emitters[opIndex] = emitter;

            public bool TryEmit(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
            {
                X86NativeVoidEmitter emitter = _emitters[op.Index];
                if (emitter == null) return false;
                emitter(x, p, ref op);
                return true;
            }
        }
    }
}
