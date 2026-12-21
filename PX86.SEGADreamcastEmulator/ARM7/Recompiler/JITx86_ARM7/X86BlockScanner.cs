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
        // Discovery: straight runs from the head, then from every direct branch target, until the
        // limit. A run ends where control cannot fall through or where another block begins.
        internal static class X86BlockScanner
        {
            private static readonly X86BlockShape shape = new X86BlockShape();
            private static readonly SharedJIT.IndexSet pending = new SharedJIT.IndexSet(4);

            public static X86BlockShape Build(int start, int limit)
            {
                shape.Reset();
                pending.Reset(4, 0, 0);
                pending.Add(start);
                for (int next = 0; next < pending.Count; next++)
                    ScanLinearSection(pending[next], start, limit);
                return shape;
            }

            private static void ScanLinearSection(int cursor, int blockStart, int limit)
            {
                while (cursor <= WordMask && shape.OrderedIndices.Length < limit && !shape.Positions.Contains(cursor) &&
                    !IsExistingCompiledBlockHeadTarget(cursor, blockStart))
                {
                    ref ICacheEntry op = ref EnsureDecoded(cursor);
                    if (!op.canJIT) return;
                    shape.Add(cursor);
                    if (op.Index == UndefinedOpcode) return;
                    uint condition = op.Raw32 >> 28;
                    if (condition != ConditionNever && op.Index == ISA.OpIndexes.ASM_B)
                        pending.Add(BranchTarget(cursor, op.Raw32) & WordMask);
                    if (!FallsThrough(ref op)) return;
                    cursor++;
                }
            }
        }
    }
}
