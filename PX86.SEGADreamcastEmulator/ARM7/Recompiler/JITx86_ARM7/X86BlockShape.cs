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
        // What the scanner retained, in emission order, and where each instruction's code starts.
        internal sealed class X86BlockShape
        {
            public readonly SharedJIT.IndexBuffer OrderedIndices = new SharedJIT.IndexBuffer();
            public readonly SharedJIT.IndexMap Positions = new SharedJIT.IndexMap(4);   // index -> order
            public readonly int[] Labels = new int[8192];
            // Something in the block jumps to the instruction.
            public readonly bool[] IsTarget = new bool[8192];

            public void Reset()
            {
                OrderedIndices.Clear();
                Positions.Reset(4, 0, 0);
            }

            public void Add(int index)
            {
                int at = OrderedIndices.Length;
                Positions.Set(index, at);
                OrderedIndices.SetLength(at + 1);
                OrderedIndices[at] = index;
                IsTarget[at] = false;
            }

            public bool IsLast(int order) => order + 1 == OrderedIndices.Length;

            // The next instruction in memory is the next one emitted.
            public bool RunsOn(int order) => !IsLast(order) && OrderedIndices[order + 1] == OrderedIndices[order] + 1;

            public void MarkTarget(int target)
            {
                if (Positions.TryGetValue(target & WordMask, out int order)) IsTarget[order] = true;
            }
        }
    }
}
