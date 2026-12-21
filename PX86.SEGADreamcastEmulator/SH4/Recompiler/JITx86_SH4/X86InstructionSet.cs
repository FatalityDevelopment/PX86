#nullable disable
using ISA = PX86.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        public delegate void X86NativeVoidEmitter(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op);

        // Backend dispatch table: op.Index -> emitter. The emitted x86 never reads ICacheEntry
        // at runtime; ICacheEntry is compile-time truth only.
        public sealed class X86InstructionSet
        {
            private readonly X86NativeVoidEmitter[] _emitters = new X86NativeVoidEmitter[256];
            public readonly string Name;

            public X86InstructionSet(string name) => Name = name;

            public void Set(int opIndex, X86NativeVoidEmitter emitter) => _emitters[opIndex] = emitter;

            public bool TryEmit(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
            {
                X86NativeVoidEmitter emitter = _emitters[op.Index];
                if (emitter == null)
                    return false;

                // The GPR cache holds only straight from the instruction that left it.
                if (p.GprCacheProducer < 0 || p.GprCacheProducer != p.CurrentInstructionIndex - 1)
                    GprCache.Clear(p);
                p.GprCacheWrittenMask = 0;
                int deferred = x.DeferredMemoryPathCount;
                emitter(x, p, ref op);
                GetRegisterUse(ref op, out _, out uint writes);
                // A base written other than by stepping it is a new address; only register
                // operations that leave R11 alone keep it.
                bool step = op.Index == ISA.OpIndexes.ASM_ADD && op.Form == 1;
                bool access = Instructions.SH4.DecodeMemory(ref op, p.CurrentMode, out Instructions.MemoryAccess m);
                if (step) p.ResolvedOffset[op.Reg1] += (sbyte)op.Reg0;
                for (int g = 0; g < 16; g++)
                    if ((writes & (1u << g)) != 0 && !(step && g == op.Reg1) && !(access && m.Adjust != 0 && g == m.Base))
                    {
                        p.ResolvedUntil[g] = -1;
                        if (p.HostBase == g) p.HostBase = -1;
                    }
                if (!access && (!IsCountBatchable(ref op) || op.Index == ISA.OpIndexes.ASM_DIV1))
                    p.HostBase = -1;
                GprCache.Drop(p, writes & 0xFFFFu & ~p.GprCacheWrittenMask);
                p.GprCacheProducer = p.CurrentInstructionIndex;

                // The op's rare path rejoins here, after the whole op, with the cache as the
                // common path leaves it.
                for (int i = deferred; i < x.DeferredMemoryPathCount; i++)
                {
                    x.DeferredMemoryPaths[i].Resume = x.Position;
                    x.DeferredMemoryPaths[i].Guest0 = p.GprCacheGuest[0];
                    x.DeferredMemoryPaths[i].Guest1 = p.GprCacheGuest[1];
                    x.DeferredMemoryPaths[i].HostBase = p.HostBase;
                }
                return true;
            }
        }
    }
}
