using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using ICacheEntry = global::PX86.R3000A.ICacheEntry;
using JitICacheEntry = global::PX86.PS2Emulator.IOP.IOP.JitICacheEntry;

namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        // The instructions one compile works from (see the EE's DecodedOps): decoded as the
        // compile asks for them, in place until it ends, reused by the next compile that meets
        // the same word unchanged.
        public sealed class IopDecodedOps
        {
            private const int SlotCount = 1 << 13;

            private struct Slot
            {
                public int Key;          // the word, plus one
                public uint Compile;
                public uint BaseAddress;
            }

            private readonly Slot* slots = (Slot*)NativeMemory.AllocZeroed(SlotCount, (nuint)sizeof(Slot));
            private readonly ICacheEntry* decoded = (ICacheEntry*)NativeMemory.AllocZeroed(SlotCount, (nuint)sizeof(ICacheEntry));
            private uint compile, baseAddress;
            private IOP iop = null!;
            private uint* words;

            public JitICacheEntry* Jit { get; private set; }
            public int Count { get; private set; }

            public void Begin(IOP cpu)
            {
                iop = cpu;
                words = cpu.execRAM;
                baseAddress = cpu.runState->BaseAddress;
                Jit = cpu.JitICache;
                Count = IOP.Entries(Jit);
                if (++compile == 0)
                {
                    NativeMemory.Clear(slots, SlotCount * (nuint)sizeof(Slot));
                    compile = 1;
                }
            }

            public ref ICacheEntry this[int index] => ref decoded[Find(index)];

            // Whether some compile took the word in and no write has dropped it since.
            public bool IsCached(int index) => Jit[index].cacheValid;

            // Every word decodes to something the compile can look at but a zero word without
            // its handler.
            public bool IsInstruction(int index) => this[index].u32 != 0 || iop.ExecTable[global::PX86.R3000A.OpIndexes.ASM_SLL] != null;

            private int Find(int index)
            {
                int at = index & (SlotCount - 1);
                for (int probes = 0; probes < SlotCount; probes++, at = (at + 1) & (SlotCount - 1))
                {
                    Slot* slot = slots + at;
                    if (slot->Compile == compile)
                    {
                        if (slot->Key == index + 1) return at;
                        continue;
                    }
                    uint raw = words[index];
                    if (slot->Key != index + 1 || slot->BaseAddress != baseAddress || decoded[at].u32 != raw)
                    {
                        ICacheEntry* op = decoded + at;
                        *op = default;
                        op->iIndex = index;
                        op->u32 = raw;
                        op->Index = (short)(raw == 0 ? global::PX86.R3000A.OpIndexes.ASM_SLL : R3000A.Fetch(raw));
                        if (op->Index >= 0)
                            R3000A.FetchRegs(raw, op->Index, op, baseAddress);
                        slot->Key = index + 1;
                        slot->BaseAddress = baseAddress;
                    }
                    slot->Compile = compile;
                    return at;
                }
                throw new InvalidOperationException("A single IOP block decoded more than " + SlotCount + " instructions.");
            }
        }

        // A paused IOP recompiler has no interpreter caches. Begin a fresh
        // decode so a debugger write at the same PC is visible immediately.
        internal static int ExecuteFallback(IOP cpu, int index)
        {
            _ops.Begin(cpu);
            ref ICacheEntry op = ref _ops[index];
            if (op.Index < 0 || cpu.ExecTable[op.Index] == null)
                return cpu.breakOnException ? IOP.UnknownInstruction : IOP.EXC_ReservedInstruction;
            return cpu.ExecTable[op.Index](cpu, ref op);
        }

        // One compile runs at a time, on the IOP's thread.
        private static readonly IopDecodedOps _ops = new IopDecodedOps();
    }
}
