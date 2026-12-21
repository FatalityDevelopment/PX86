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
        private const uint ConditionAlways = 14, ConditionNever = 15;

        // B and BL: the target's word, not yet wrapped to the 2 MB the core fetches from.
        internal static int BranchTarget(int index, uint raw) =>
            (int)((((uint)index << 2) + 8 + (uint)((int)(raw << 8) >> 6)) >> 2);

        // Writes R15, so control never falls through it when its condition holds.
        internal static bool WritesProgramCounter(ref ICacheEntry op)
        {
            uint raw = op.Raw32;
            switch (op.Index)
            {
                case ISA.OpIndexes.ASM_B: case ISA.OpIndexes.ASM_BL: case ISA.OpIndexes.ASM_SWI: return true;
                case ISA.OpIndexes.ASM_LDR: case ISA.OpIndexes.ASM_LDRB: return ((raw >> 12) & 15) == 15;
                case ISA.OpIndexes.ASM_LDM: return (raw & 0x8000) != 0;
            }
            return IsDataProcessing(op.Index) && ((raw >> 12) & 15) == 15;
        }

        // Control can go on to the next instruction in memory.
        internal static bool FallsThrough(ref ICacheEntry op)
        {
            uint condition = op.Raw32 >> 28;
            return op.Index != UndefinedOpcode && (condition != ConditionAlways || !WritesProgramCounter(ref op) && !CannotRun(ref op));
        }

        private static bool IsExistingCompiledBlockHeadTarget(int target, int currentStart) =>
            target != currentStart && IsLiveHead(target);
    }
}
