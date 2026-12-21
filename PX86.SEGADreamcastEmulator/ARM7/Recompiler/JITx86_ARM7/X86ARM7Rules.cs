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
        internal static bool IsDataProcessing(int op) => op is ISA.OpIndexes.ASM_AND or ISA.OpIndexes.ASM_EOR or ISA.OpIndexes.ASM_SUB or
            ISA.OpIndexes.ASM_RSB or ISA.OpIndexes.ASM_ADD or ISA.OpIndexes.ASM_ADC or ISA.OpIndexes.ASM_SBC or ISA.OpIndexes.ASM_RSC or
            ISA.OpIndexes.ASM_ORR or ISA.OpIndexes.ASM_MOV or ISA.OpIndexes.ASM_BIC or ISA.OpIndexes.ASM_MVN;

        internal static bool IsCoprocessor(int op) => op is ISA.OpIndexes.ASM_CDP or ISA.OpIndexes.ASM_LDC or ISA.OpIndexes.ASM_STC or
            ISA.OpIndexes.ASM_MCR or ISA.OpIndexes.ASM_MRC;

        // An opcode that stops the machine: the interpreter reports it.
        internal static bool CannotRun(ref ICacheEntry op)
        {
            uint raw = op.Raw32;
            return IsCoprocessor(op.Index) ||
                op.Index is ISA.OpIndexes.ASM_LDR or ISA.OpIndexes.ASM_LDRB or ISA.OpIndexes.ASM_STR or ISA.OpIndexes.ASM_STRB && (raw & 0x02000010u) == 0x02000010u ||
                op.Index is ISA.OpIndexes.ASM_LDM or ISA.OpIndexes.ASM_STM && (raw & 0xFFFF) == 0;
        }

        // An opcode with a debugger breakpoint belongs to the interpreter.
        private static bool CanJitDecoded(int cacheIndex) => _arm7.XCache[cacheIndex].breakPointOpType == 0;
    }
}
