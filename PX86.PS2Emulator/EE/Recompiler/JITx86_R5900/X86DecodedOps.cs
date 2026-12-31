using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using MacroAsm = global::PX86.MacroAsm;
using EeCpu = global::PX86.PS2Emulator.EE.EE;
using JitICacheEntry = global::PX86.PS2Emulator.EE.EE.JitICacheEntry;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // Decodes 'raw' at word 'index' into an entry of the caller's, and its handler when one
        // is wanted. False when the word is not an instruction.
        internal static bool DecodeOp(EeCpu ee, int index, uint raw, uint baseAddress, R5900.ICacheEntry* op, EeCpu.XCacheEntry* handler)
        {
            op->iIndex = index;
            op->u32 = raw;
            op->MacroIndex = 0;
            if (handler != null)
                *handler = default;

            op->Index = (short)(raw == 0 ? R5900.OpIndexes.ASM_NOP : R5900.Fetch(raw));
            if (op->Index >= 0)
            {
                R5900.FetchRegs(raw, op->Index, op, baseAddress);
                if (handler != null)
                    handler->Exec = ee.ExecTable[op->Index];
                return ee.ExecTable[op->Index] != null;
            }
            if (op->Index != -2)
                return false;

            op->MacroIndex = (short)MacroAsm.Fetch(raw);
            if (op->MacroIndex < 0 || MacroAsm.FetchRegs(raw, op->MacroIndex, ref *op, baseAddress) < 0)
                return false;
            if (handler != null)
                handler->MacroExec = ee.VectorUnit0.MacroTable[op->MacroIndex];
            return ee.VectorUnit0.MacroTable[op->MacroIndex] != null;
        }

        // The instructions one compile works from, decoded as it asks for them: 'ops[index]' is
        // the decoded instruction at that word of the memory being compiled, and stays in place
        // until the compile ends. Nothing decoded here outlives the code it produced except as a
        // shortcut for the next compile that meets the same word.
        public sealed class DecodedOps
        {
            // Far more than one block can scan (DefaultLinearScanLimit, plus what it inlines).
            private const int SlotCount = 1 << 15;

            private struct Slot
            {
                public int Key;          // the word, plus one
                public uint Compile;     // the compile that last used it
                public uint BaseAddress;
                public bool Valid;       // the word is an instruction
                public GprFacts Gpr;
            }

            // What the word does to the GPRs, worked out once: a compile asks for it many times.
            internal struct GprFacts
            {
                public uint Reads, Writes;
                public bool Known, Ends;
            }

            internal ref GprFacts Facts(int index) => ref slots[Find(index)].Gpr;

            private readonly Slot* slots = (Slot*)NativeMemory.AllocZeroed(SlotCount, (nuint)sizeof(Slot));
            private readonly R5900.ICacheEntry* decoded = (R5900.ICacheEntry*)NativeMemory.AllocZeroed(SlotCount, (nuint)sizeof(R5900.ICacheEntry));
            private uint compile, baseAddress;
            private EeCpu ee = null!;
            private uint* words;

            public JitICacheEntry* Jit { get; private set; }
            private BreakpointEntry* breakpoints;
            public int Count { get; private set; }

            // Starts a compile in the memory 'ee' executes.
            public void Begin(EeCpu cpu, JitICacheEntry* jit)
            {
                global::PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
                ee = cpu;
                words = cpu.execRAM;
                baseAddress = cpu.runState->BaseAddress;
                Jit = jit;
                breakpoints = cpu.Breakpoints;
                Count = EeCpu.Entries(jit);
                if (++compile == 0)
                {
                    NativeMemory.Clear(slots, SlotCount * (nuint)sizeof(Slot));
                    compile = 1;
                }
            }

            public ref R5900.ICacheEntry this[int index] => ref decoded[Find(index)];

            // Whether the word at 'index' is an instruction.
            public bool IsInstruction(int index) => slots[Find(index)].Valid;

            // Whether some compile took the word in and no write has dropped it since.
            public bool IsCached(int index) => Jit[index].cacheValid;

            // Whether a breakpoint keeps the word out of compiled code: its own, or, on a branch,
            // its delay slot's -- the two are compiled as one (InterpreterFallback runs both).
            public bool HasBreakpoint(int index) => ee.BreakpointCount != 0 && (breakpoints[index].OpType != 0 ||
                (uint)index + 1 < (uint)Count && breakpoints[index + 1].OpType != 0 && HasDelaySlot(ref this[index]));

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
                    // Not used by this compile: whatever it held may go, unless it is this word.
                    uint raw = words[index];
                    if (slot->Key != index + 1 || slot->BaseAddress != baseAddress || decoded[at].u32 != raw)
                    {
                        slot->Gpr = default;
                        slot->Valid = DecodeOp(ee, index, raw, baseAddress, decoded + at, null);
                        slot->Key = index + 1;
                        slot->BaseAddress = baseAddress;
                    }
                    slot->Compile = compile;
                    return at;
                }
                throw new InvalidOperationException("A single EE block decoded more than " + SlotCount + " instructions.");
            }
        }

        // One compile runs at a time (ManagedRecompileLock).
        private static readonly DecodedOps _ops = new DecodedOps();
    }
}
