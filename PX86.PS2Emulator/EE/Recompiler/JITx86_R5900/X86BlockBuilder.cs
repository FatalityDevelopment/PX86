using PX86;
using static global::PX86.PS2Emulator.EE.EE;

using MacroOpIndexes = global::PX86.OpIndexes;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
    public struct X86BuildResult
    {
        public int CodeLength;
        internal X64Emitter Emitter;
        public bool NativeComplete;
        public int NativeOpCount;
        public int EmittedX86InstructionCount;
        public int TerminalBounceIndex;
        internal X86BlockShape Shape;
        // Profile attribution (Ctrl+F10): each retained instruction's cache index and the
        // offset of its first emitted byte. Filled at compile time only.
        internal IndexBuffer InstructionIndices;
        internal IndexBuffer InstructionOffsets;
    }

    public static class X86BlockBuilder
    {
        private static int GprOff(int r) => X64RegPlan.GprOffset(r);
        private static int CprOff(int r) => X64RegPlan.CprOffset(r);
        private static int FcrOff(int r) => X64RegPlan.FcrOffset(r);
        private const uint FpuFlagC = 0x00800000u;

        private const int CompileOpcodeTableSize = 2048;
        private const byte PlanUseCPr = 1 << 0;
        private const byte PlanUseHIloSA = 1 << 1;
        private const byte PlanUseHIloSA1 = 1 << 2;
        private const byte PlanUseFPr = 1 << 3;
        private const byte PlanUseFCr = 1 << 4;
        private const byte PlanUseFAcc = 1 << 5;

        private const byte OpcodeFlagPacked = 1 << 0;
        private const byte OpcodeFlagTlbMemory = 1 << 1;
        private const byte OpcodeFlagGprLoad = 1 << 2;
        // Store provenance selects whether a resolved lineage needs an ICache backing.
        private const byte OpcodeFlagTlbStore = 1 << 3;
        private const int OpcodeMetaPlanShift = 9;
        private const byte MacroFlagSupportsFlagCache = 1 << 0;
        private const byte MacroFlagVolatileXmmOnly = 1 << 1;
        private const byte MacroFlagWritesAcc = 1 << 2;
        private const byte MacroFlagMaskedXYZ = 1 << 3;
        private const byte MacroFlagNoFtRegister = 1 << 4;
        private const byte MacroFlagReadsAcc = 1 << 5;
        private const byte MacroFlagWritesVf = 1 << 6;

        private delegate void KnownGprConstantHandler(ref R5900.ICacheEntry op, X64RegPlan p);

        private static readonly ushort[] OpcodeMetadata = BuildOpcodeMetadataTable();
        private static readonly KnownGprConstantHandler[] KnownGprConstantHandlers = BuildKnownGprConstantHandlerTable();
        private static readonly byte[] MacroCompileFlags = BuildMacroCompileFlagsTable();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static ushort[] BuildOpcodeMetadataTable()
        {
            byte[] compileFlags = BuildOpcodeCompileFlagsTable();
            byte[] planFlags = BuildRegisterPlanUsageTable();
            ushort[] table = new ushort[CompileOpcodeTableSize];

            for (int i = 0; i < table.Length; i++)
                table[i] = (ushort)(compileFlags[i] | (planFlags[i] << OpcodeMetaPlanShift));

            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void SetPlanFlags(byte[] table, byte flags, params int[] opcodes)
        {
            for (int i = 0; i < opcodes.Length; i++)
            {
                int opcode = opcodes[i];
                if ((uint)opcode < (uint)table.Length)
                    table[opcode] |= flags;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void SetOpcodeFlags(byte[] table, byte flags, params int[] opcodes)
        {
            for (int i = 0; i < opcodes.Length; i++)
            {
                int opcode = opcodes[i];
                if ((uint)opcode < (uint)table.Length)
                    table[opcode] |= flags;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte[] BuildOpcodeCompileFlagsTable()
        {
            byte[] table = new byte[CompileOpcodeTableSize];

            SetOpcodeFlags(table, OpcodeFlagPacked,
				R5900.OpIndexes.ASM_PADDB,
				R5900.OpIndexes.ASM_PADDH,
				R5900.OpIndexes.ASM_PADDSB,
				R5900.OpIndexes.ASM_PADDSH,
				R5900.OpIndexes.ASM_PADDUB,
				R5900.OpIndexes.ASM_PADDUH,
				R5900.OpIndexes.ASM_PSUBB,
				R5900.OpIndexes.ASM_PSUBH,
                R5900.OpIndexes.ASM_PSUBSB,
                R5900.OpIndexes.ASM_PSUBSH,
                R5900.OpIndexes.ASM_PSUBUB,
                R5900.OpIndexes.ASM_PSUBUH,
                R5900.OpIndexes.ASM_PCEQB,
                R5900.OpIndexes.ASM_PCEQH,
                R5900.OpIndexes.ASM_PCGTB,
                R5900.OpIndexes.ASM_PCGTH,
                R5900.OpIndexes.ASM_PSLLH,
                R5900.OpIndexes.ASM_PSLLW,
                R5900.OpIndexes.ASM_PSRLH,
                R5900.OpIndexes.ASM_PSRLW,
                R5900.OpIndexes.ASM_PSRAH,
                R5900.OpIndexes.ASM_PSRAW,
                R5900.OpIndexes.ASM_PPACW,
                R5900.OpIndexes.ASM_PAND,
                R5900.OpIndexes.ASM_POR,
                R5900.OpIndexes.ASM_PNOR,
                R5900.OpIndexes.ASM_PXOR,
                R5900.OpIndexes.ASM_PADDW,
                R5900.OpIndexes.ASM_PSUBW,
                R5900.OpIndexes.ASM_PCEQW,
                R5900.OpIndexes.ASM_PCGTW,
                R5900.OpIndexes.ASM_PMAXW,
                R5900.OpIndexes.ASM_PMINW,
                R5900.OpIndexes.ASM_PMAXH,
                R5900.OpIndexes.ASM_PMINH,
                R5900.OpIndexes.ASM_PABSH,
                R5900.OpIndexes.ASM_PADDSW,
                R5900.OpIndexes.ASM_PADDUW,
                R5900.OpIndexes.ASM_PSUBSW,
                R5900.OpIndexes.ASM_PSUBUW,
                R5900.OpIndexes.ASM_PCPYH,
                R5900.OpIndexes.ASM_PREVH,
                R5900.OpIndexes.ASM_PPACH,
                R5900.OpIndexes.ASM_PPACB,
                R5900.OpIndexes.ASM_PABSW,
                R5900.OpIndexes.ASM_PMFHI,
                R5900.OpIndexes.ASM_PMFLO,
                R5900.OpIndexes.ASM_PMTHI,
                R5900.OpIndexes.ASM_PMTLO,
                R5900.OpIndexes.ASM_PCPYLD,
                R5900.OpIndexes.ASM_PCPYUD,
                R5900.OpIndexes.ASM_PROT3W,
                R5900.OpIndexes.ASM_MTSAB,
                R5900.OpIndexes.ASM_MTSAH,
                R5900.OpIndexes.ASM_PEXTLB,
                R5900.OpIndexes.ASM_PEXTLH,
                R5900.OpIndexes.ASM_PEXTLW,
                R5900.OpIndexes.ASM_PEXTUB,
                R5900.OpIndexes.ASM_PEXTUH,
                R5900.OpIndexes.ASM_PEXTUW,
                R5900.OpIndexes.ASM_PEXT5,
                R5900.OpIndexes.ASM_PPAC5,
                R5900.OpIndexes.ASM_PMFHL_LW,
                R5900.OpIndexes.ASM_PMFHL_UW,
                R5900.OpIndexes.ASM_PMTHL_LW,
                R5900.OpIndexes.ASM_PLZCW,
                R5900.OpIndexes.ASM_PSLLVW,
                R5900.OpIndexes.ASM_PSRLVW,
                R5900.OpIndexes.ASM_PSRAVW,
                R5900.OpIndexes.ASM_QFSRV,
                R5900.OpIndexes.ASM_PREF,
                R5900.OpIndexes.ASM_PEXCH,
                R5900.OpIndexes.ASM_PEXCW,
                R5900.OpIndexes.ASM_PEXEH,
                R5900.OpIndexes.ASM_PEXEW,
                R5900.OpIndexes.ASM_PMFHL_LH,
                R5900.OpIndexes.ASM_PMFHL_SH,
                R5900.OpIndexes.ASM_PADSBH,
                R5900.OpIndexes.ASM_PINTEH,
                R5900.OpIndexes.ASM_PINTH,
                R5900.OpIndexes.ASM_PMULTH,
                R5900.OpIndexes.ASM_PMULTW,
                R5900.OpIndexes.ASM_PMULTUW,
                R5900.OpIndexes.ASM_PMADDUW,
                R5900.OpIndexes.ASM_PMADDW,
                R5900.OpIndexes.ASM_PMADDH,
                R5900.OpIndexes.ASM_PMSUBH,
                R5900.OpIndexes.ASM_PMSUBW,
                R5900.OpIndexes.ASM_PHMADH,
                R5900.OpIndexes.ASM_PHMSBH,
                R5900.OpIndexes.ASM_PMFHL_SLW,
                R5900.OpIndexes.ASM_PDIVBW,
                R5900.OpIndexes.ASM_PDIVUW,
                R5900.OpIndexes.ASM_PDIVW);

            SetOpcodeFlags(table, OpcodeFlagTlbMemory,
                R5900.OpIndexes.ASM_LB,
                R5900.OpIndexes.ASM_LBU,
                R5900.OpIndexes.ASM_LH,
                R5900.OpIndexes.ASM_LHU,
                R5900.OpIndexes.ASM_LW,
                R5900.OpIndexes.ASM_LWU,
                R5900.OpIndexes.ASM_LD,
                R5900.OpIndexes.ASM_LQ,
                R5900.OpIndexes.ASM_LWL,
                R5900.OpIndexes.ASM_LWR,
                R5900.OpIndexes.ASM_LDL,
                R5900.OpIndexes.ASM_LDR,
                R5900.OpIndexes.ASM_SB,
                R5900.OpIndexes.ASM_SH,
                R5900.OpIndexes.ASM_SW,
                R5900.OpIndexes.ASM_SD,
                R5900.OpIndexes.ASM_SQ,
                R5900.OpIndexes.ASM_SWL,
                R5900.OpIndexes.ASM_SWR,
                R5900.OpIndexes.ASM_SDL,
                R5900.OpIndexes.ASM_SDR,
                R5900.OpIndexes.ASM_LWC1,
                R5900.OpIndexes.ASM_SWC1);

            SetOpcodeFlags(table, OpcodeFlagTlbStore,
                R5900.OpIndexes.ASM_SB,
                R5900.OpIndexes.ASM_SH,
                R5900.OpIndexes.ASM_SW,
                R5900.OpIndexes.ASM_SD,
                R5900.OpIndexes.ASM_SQ,
                R5900.OpIndexes.ASM_SWL,
                R5900.OpIndexes.ASM_SWR,
                R5900.OpIndexes.ASM_SDL,
                R5900.OpIndexes.ASM_SDR,
                R5900.OpIndexes.ASM_SWC1);

            SetOpcodeFlags(table, OpcodeFlagGprLoad,
                R5900.OpIndexes.ASM_LB,
                R5900.OpIndexes.ASM_LBU,
                R5900.OpIndexes.ASM_LH,
                R5900.OpIndexes.ASM_LHU,
                R5900.OpIndexes.ASM_LW,
                R5900.OpIndexes.ASM_LWU,
                R5900.OpIndexes.ASM_LD,
                R5900.OpIndexes.ASM_LQ,
                R5900.OpIndexes.ASM_LWL,
                R5900.OpIndexes.ASM_LWR,
                R5900.OpIndexes.ASM_LDL,
                R5900.OpIndexes.ASM_LDR);

            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte[] BuildMacroCompileFlagsTable()
        {
            byte[] table = new byte[CompileOpcodeTableSize];

            SetOpcodeFlags(table, MacroFlagSupportsFlagCache,
                MacroOpIndexes.ASM_MACRO_VADD,
                MacroOpIndexes.ASM_MACRO_VADDA,
                MacroOpIndexes.ASM_MACRO_VADDAi,
                MacroOpIndexes.ASM_MACRO_VADDAq,
                MacroOpIndexes.ASM_MACRO_VADDAw,
                MacroOpIndexes.ASM_MACRO_VADDAx,
                MacroOpIndexes.ASM_MACRO_VADDAy,
                MacroOpIndexes.ASM_MACRO_VADDAz,
                MacroOpIndexes.ASM_MACRO_VADDi,
                MacroOpIndexes.ASM_MACRO_VADDq,
                MacroOpIndexes.ASM_MACRO_VADDw,
                MacroOpIndexes.ASM_MACRO_VADDx,
                MacroOpIndexes.ASM_MACRO_VADDy,
                MacroOpIndexes.ASM_MACRO_VADDz,
                MacroOpIndexes.ASM_MACRO_VMADD,
                MacroOpIndexes.ASM_MACRO_VMADDA,
                MacroOpIndexes.ASM_MACRO_VMADDAi,
                MacroOpIndexes.ASM_MACRO_VMADDAq,
                MacroOpIndexes.ASM_MACRO_VMADDAw,
                MacroOpIndexes.ASM_MACRO_VMADDAx,
                MacroOpIndexes.ASM_MACRO_VMADDAy,
                MacroOpIndexes.ASM_MACRO_VMADDAz,
                MacroOpIndexes.ASM_MACRO_VMADDi,
                MacroOpIndexes.ASM_MACRO_VMADDq,
                MacroOpIndexes.ASM_MACRO_VMADDw,
                MacroOpIndexes.ASM_MACRO_VMADDx,
                MacroOpIndexes.ASM_MACRO_VMADDy,
                MacroOpIndexes.ASM_MACRO_VMADDz,
                MacroOpIndexes.ASM_MACRO_VMSUB,
                MacroOpIndexes.ASM_MACRO_VMSUBA,
                MacroOpIndexes.ASM_MACRO_VMSUBAi,
                MacroOpIndexes.ASM_MACRO_VMSUBAq,
                MacroOpIndexes.ASM_MACRO_VMSUBAw,
                MacroOpIndexes.ASM_MACRO_VMSUBAx,
                MacroOpIndexes.ASM_MACRO_VMSUBAy,
                MacroOpIndexes.ASM_MACRO_VMSUBAz,
                MacroOpIndexes.ASM_MACRO_VMSUBi,
                MacroOpIndexes.ASM_MACRO_VMSUBq,
                MacroOpIndexes.ASM_MACRO_VMSUBw,
                MacroOpIndexes.ASM_MACRO_VMSUBx,
                MacroOpIndexes.ASM_MACRO_VMSUBy,
                MacroOpIndexes.ASM_MACRO_VMSUBz,
                MacroOpIndexes.ASM_MACRO_VMUL,
                MacroOpIndexes.ASM_MACRO_VMULA,
                MacroOpIndexes.ASM_MACRO_VMULAi,
                MacroOpIndexes.ASM_MACRO_VMULAq,
                MacroOpIndexes.ASM_MACRO_VMULAw,
                MacroOpIndexes.ASM_MACRO_VMULAx,
                MacroOpIndexes.ASM_MACRO_VMULAy,
                MacroOpIndexes.ASM_MACRO_VMULAz,
                MacroOpIndexes.ASM_MACRO_VMULi,
                MacroOpIndexes.ASM_MACRO_VMULq,
                MacroOpIndexes.ASM_MACRO_VMULw,
                MacroOpIndexes.ASM_MACRO_VMULx,
                MacroOpIndexes.ASM_MACRO_VMULy,
                MacroOpIndexes.ASM_MACRO_VMULz,
                MacroOpIndexes.ASM_MACRO_VOPMSUB,
                MacroOpIndexes.ASM_MACRO_VOPMULA,
                MacroOpIndexes.ASM_MACRO_VSUB,
                MacroOpIndexes.ASM_MACRO_VSUBA,
                MacroOpIndexes.ASM_MACRO_VSUBAi,
                MacroOpIndexes.ASM_MACRO_VSUBAq,
                MacroOpIndexes.ASM_MACRO_VSUBAw,
                MacroOpIndexes.ASM_MACRO_VSUBAx,
                MacroOpIndexes.ASM_MACRO_VSUBAy,
                MacroOpIndexes.ASM_MACRO_VSUBAz,
                MacroOpIndexes.ASM_MACRO_VSUBi,
                MacroOpIndexes.ASM_MACRO_VSUBq,
                MacroOpIndexes.ASM_MACRO_VSUBw,
                MacroOpIndexes.ASM_MACRO_VSUBx,
                MacroOpIndexes.ASM_MACRO_VSUBy,
                MacroOpIndexes.ASM_MACRO_VSUBz);

            SetOpcodeFlags(table, MacroFlagVolatileXmmOnly,
                MacroOpIndexes.ASM_MACRO_BC2F,
                MacroOpIndexes.ASM_MACRO_BC2FL,
                MacroOpIndexes.ASM_MACRO_BC2T,
                MacroOpIndexes.ASM_MACRO_BC2TL,
                MacroOpIndexes.ASM_MACRO_CFC2,
                MacroOpIndexes.ASM_MACRO_CTC2,
                MacroOpIndexes.ASM_MACRO_VCALLMS,
                MacroOpIndexes.ASM_MACRO_VCALLMSR,
                MacroOpIndexes.ASM_MACRO_VIADD,
                MacroOpIndexes.ASM_MACRO_VIADDI,
                MacroOpIndexes.ASM_MACRO_VIAND,
                MacroOpIndexes.ASM_MACRO_VILWR,
                MacroOpIndexes.ASM_MACRO_VIOR,
                MacroOpIndexes.ASM_MACRO_VISUB,
                MacroOpIndexes.ASM_MACRO_VISWR,
                MacroOpIndexes.ASM_MACRO_VWAITQ,
                MacroOpIndexes.ASM_MACRO_VNOP,
                MacroOpIndexes.ASM_MACRO_VDIV,
                MacroOpIndexes.ASM_MACRO_VRSQRT,
                MacroOpIndexes.ASM_MACRO_VSQRT,
                MacroOpIndexes.ASM_MACRO_VRGET,
                MacroOpIndexes.ASM_MACRO_VRINIT,
                MacroOpIndexes.ASM_MACRO_VRNEXT,
                MacroOpIndexes.ASM_MACRO_VRXOR,
                MacroOpIndexes.ASM_MACRO_SQC2);

            SetOpcodeFlags(table, MacroFlagWritesAcc,
                MacroOpIndexes.ASM_MACRO_VADDA, MacroOpIndexes.ASM_MACRO_VADDAi, MacroOpIndexes.ASM_MACRO_VADDAq, MacroOpIndexes.ASM_MACRO_VADDAw, MacroOpIndexes.ASM_MACRO_VADDAx, MacroOpIndexes.ASM_MACRO_VADDAy, MacroOpIndexes.ASM_MACRO_VADDAz,
                MacroOpIndexes.ASM_MACRO_VMADDA, MacroOpIndexes.ASM_MACRO_VMADDAi, MacroOpIndexes.ASM_MACRO_VMADDAq, MacroOpIndexes.ASM_MACRO_VMADDAw, MacroOpIndexes.ASM_MACRO_VMADDAx, MacroOpIndexes.ASM_MACRO_VMADDAy, MacroOpIndexes.ASM_MACRO_VMADDAz,
                MacroOpIndexes.ASM_MACRO_VMSUBA, MacroOpIndexes.ASM_MACRO_VMSUBAi, MacroOpIndexes.ASM_MACRO_VMSUBAq, MacroOpIndexes.ASM_MACRO_VMSUBAw, MacroOpIndexes.ASM_MACRO_VMSUBAx, MacroOpIndexes.ASM_MACRO_VMSUBAy, MacroOpIndexes.ASM_MACRO_VMSUBAz,
                MacroOpIndexes.ASM_MACRO_VMULA, MacroOpIndexes.ASM_MACRO_VMULAi, MacroOpIndexes.ASM_MACRO_VMULAq, MacroOpIndexes.ASM_MACRO_VMULAw, MacroOpIndexes.ASM_MACRO_VMULAx, MacroOpIndexes.ASM_MACRO_VMULAy, MacroOpIndexes.ASM_MACRO_VMULAz,
                MacroOpIndexes.ASM_MACRO_VSUBA, MacroOpIndexes.ASM_MACRO_VSUBAi, MacroOpIndexes.ASM_MACRO_VSUBAq, MacroOpIndexes.ASM_MACRO_VSUBAw, MacroOpIndexes.ASM_MACRO_VSUBAx, MacroOpIndexes.ASM_MACRO_VSUBAy, MacroOpIndexes.ASM_MACRO_VSUBAz, MacroOpIndexes.ASM_MACRO_VOPMULA);

            SetOpcodeFlags(table, MacroFlagWritesVf,
                MacroOpIndexes.ASM_MACRO_VADD, MacroOpIndexes.ASM_MACRO_VADDi, MacroOpIndexes.ASM_MACRO_VADDq, MacroOpIndexes.ASM_MACRO_VADDw, MacroOpIndexes.ASM_MACRO_VADDx, MacroOpIndexes.ASM_MACRO_VADDy, MacroOpIndexes.ASM_MACRO_VADDz,
                MacroOpIndexes.ASM_MACRO_VMADD, MacroOpIndexes.ASM_MACRO_VMADDi, MacroOpIndexes.ASM_MACRO_VMADDq, MacroOpIndexes.ASM_MACRO_VMADDw, MacroOpIndexes.ASM_MACRO_VMADDx, MacroOpIndexes.ASM_MACRO_VMADDy, MacroOpIndexes.ASM_MACRO_VMADDz,
                MacroOpIndexes.ASM_MACRO_VMSUB, MacroOpIndexes.ASM_MACRO_VMSUBi, MacroOpIndexes.ASM_MACRO_VMSUBq, MacroOpIndexes.ASM_MACRO_VMSUBw, MacroOpIndexes.ASM_MACRO_VMSUBx, MacroOpIndexes.ASM_MACRO_VMSUBy, MacroOpIndexes.ASM_MACRO_VMSUBz,
                MacroOpIndexes.ASM_MACRO_VMUL, MacroOpIndexes.ASM_MACRO_VMULi, MacroOpIndexes.ASM_MACRO_VMULq, MacroOpIndexes.ASM_MACRO_VMULw, MacroOpIndexes.ASM_MACRO_VMULx, MacroOpIndexes.ASM_MACRO_VMULy, MacroOpIndexes.ASM_MACRO_VMULz,
                MacroOpIndexes.ASM_MACRO_VSUB, MacroOpIndexes.ASM_MACRO_VSUBi, MacroOpIndexes.ASM_MACRO_VSUBq, MacroOpIndexes.ASM_MACRO_VSUBw, MacroOpIndexes.ASM_MACRO_VSUBx, MacroOpIndexes.ASM_MACRO_VSUBy, MacroOpIndexes.ASM_MACRO_VSUBz, MacroOpIndexes.ASM_MACRO_VOPMSUB);

            SetOpcodeFlags(table, MacroFlagMaskedXYZ, MacroOpIndexes.ASM_MACRO_VOPMULA, MacroOpIndexes.ASM_MACRO_VOPMSUB);
            SetOpcodeFlags(table, MacroFlagNoFtRegister,
                MacroOpIndexes.ASM_MACRO_VADDAi, MacroOpIndexes.ASM_MACRO_VADDAq, MacroOpIndexes.ASM_MACRO_VADDi, MacroOpIndexes.ASM_MACRO_VADDq,
                MacroOpIndexes.ASM_MACRO_VMADDAi, MacroOpIndexes.ASM_MACRO_VMADDAq, MacroOpIndexes.ASM_MACRO_VMADDi, MacroOpIndexes.ASM_MACRO_VMADDq,
                MacroOpIndexes.ASM_MACRO_VMSUBAi, MacroOpIndexes.ASM_MACRO_VMSUBAq, MacroOpIndexes.ASM_MACRO_VMSUBi, MacroOpIndexes.ASM_MACRO_VMSUBq,
                MacroOpIndexes.ASM_MACRO_VMULAi, MacroOpIndexes.ASM_MACRO_VMULAq, MacroOpIndexes.ASM_MACRO_VMULi, MacroOpIndexes.ASM_MACRO_VMULq,
                MacroOpIndexes.ASM_MACRO_VSUBAi, MacroOpIndexes.ASM_MACRO_VSUBAq, MacroOpIndexes.ASM_MACRO_VSUBi, MacroOpIndexes.ASM_MACRO_VSUBq);
            SetOpcodeFlags(table, MacroFlagReadsAcc,
                MacroOpIndexes.ASM_MACRO_VMADD, MacroOpIndexes.ASM_MACRO_VMADDA, MacroOpIndexes.ASM_MACRO_VMADDAi, MacroOpIndexes.ASM_MACRO_VMADDAq, MacroOpIndexes.ASM_MACRO_VMADDAw, MacroOpIndexes.ASM_MACRO_VMADDAx, MacroOpIndexes.ASM_MACRO_VMADDAy, MacroOpIndexes.ASM_MACRO_VMADDAz, MacroOpIndexes.ASM_MACRO_VMADDi, MacroOpIndexes.ASM_MACRO_VMADDq, MacroOpIndexes.ASM_MACRO_VMADDw, MacroOpIndexes.ASM_MACRO_VMADDx, MacroOpIndexes.ASM_MACRO_VMADDy, MacroOpIndexes.ASM_MACRO_VMADDz,
                MacroOpIndexes.ASM_MACRO_VMSUB, MacroOpIndexes.ASM_MACRO_VMSUBA, MacroOpIndexes.ASM_MACRO_VMSUBAi, MacroOpIndexes.ASM_MACRO_VMSUBAq, MacroOpIndexes.ASM_MACRO_VMSUBAw, MacroOpIndexes.ASM_MACRO_VMSUBAx, MacroOpIndexes.ASM_MACRO_VMSUBAy, MacroOpIndexes.ASM_MACRO_VMSUBAz, MacroOpIndexes.ASM_MACRO_VMSUBi, MacroOpIndexes.ASM_MACRO_VMSUBq, MacroOpIndexes.ASM_MACRO_VMSUBw, MacroOpIndexes.ASM_MACRO_VMSUBx, MacroOpIndexes.ASM_MACRO_VMSUBy, MacroOpIndexes.ASM_MACRO_VMSUBz, MacroOpIndexes.ASM_MACRO_VOPMSUB);

            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte[] BuildRegisterPlanUsageTable()
        {
            byte[] table = new byte[CompileOpcodeTableSize];

            SetPlanFlags(table, PlanUseCPr,
				R5900.OpIndexes.ASM_MFC0, R5900.OpIndexes.ASM_MTC0,
				R5900.OpIndexes.ASM_BC0F, R5900.OpIndexes.ASM_BC0FL, R5900.OpIndexes.ASM_BC0T, R5900.OpIndexes.ASM_BC0TL,
                R5900.OpIndexes.ASM_DI, R5900.OpIndexes.ASM_EI, R5900.OpIndexes.ASM_BREAK, R5900.OpIndexes.ASM_SYSCALL, R5900.OpIndexes.ASM_ERET);

            SetPlanFlags(table, PlanUseHIloSA,
                R5900.OpIndexes.ASM_MFHI, R5900.OpIndexes.ASM_MFLO, R5900.OpIndexes.ASM_MTHI, R5900.OpIndexes.ASM_MTLO,
                R5900.OpIndexes.ASM_MULT, R5900.OpIndexes.ASM_MULTU, R5900.OpIndexes.ASM_MADD, R5900.OpIndexes.ASM_MADDU,
                R5900.OpIndexes.ASM_DIV, R5900.OpIndexes.ASM_DIVU);

            SetPlanFlags(table, PlanUseHIloSA1,
                R5900.OpIndexes.ASM_MFSA, R5900.OpIndexes.ASM_MTSA, R5900.OpIndexes.ASM_MTSAB, R5900.OpIndexes.ASM_MTSAH, R5900.OpIndexes.ASM_QFSRV,
                R5900.OpIndexes.ASM_MFHI1, R5900.OpIndexes.ASM_MFLO1, R5900.OpIndexes.ASM_MTHI1, R5900.OpIndexes.ASM_MTLO1,
                R5900.OpIndexes.ASM_MULT1, R5900.OpIndexes.ASM_MULTU1, R5900.OpIndexes.ASM_MADD1, R5900.OpIndexes.ASM_MADDU1,
                R5900.OpIndexes.ASM_DIV1, R5900.OpIndexes.ASM_DIVU1);

            SetPlanFlags(table, PlanUseHIloSA | PlanUseHIloSA1,
                R5900.OpIndexes.ASM_PMFHI, R5900.OpIndexes.ASM_PMFLO, R5900.OpIndexes.ASM_PMTHI, R5900.OpIndexes.ASM_PMTLO,
                R5900.OpIndexes.ASM_PMADDW, R5900.OpIndexes.ASM_PMADDH, R5900.OpIndexes.ASM_PMSUBW, R5900.OpIndexes.ASM_PMSUBH,
                R5900.OpIndexes.ASM_PMULTH, R5900.OpIndexes.ASM_PMULTW, R5900.OpIndexes.ASM_PMULTUW, R5900.OpIndexes.ASM_PMADDUW,
                R5900.OpIndexes.ASM_PHMADH, R5900.OpIndexes.ASM_PHMSBH,
                R5900.OpIndexes.ASM_PMFHL_LW, R5900.OpIndexes.ASM_PMFHL_UW, R5900.OpIndexes.ASM_PMFHL_LH,
                R5900.OpIndexes.ASM_PMFHL_SH, R5900.OpIndexes.ASM_PMFHL_SLW, R5900.OpIndexes.ASM_PMTHL_LW,
                R5900.OpIndexes.ASM_PDIVBW, R5900.OpIndexes.ASM_PDIVUW, R5900.OpIndexes.ASM_PDIVW);

            SetPlanFlags(table, PlanUseFPr,
                R5900.OpIndexes.ASM_LWC1, R5900.OpIndexes.ASM_SWC1, R5900.OpIndexes.ASM_MFC1, R5900.OpIndexes.ASM_MTC1,
                R5900.OpIndexes.ASM_ABS_S, R5900.OpIndexes.ASM_MOV_S, R5900.OpIndexes.ASM_NEG_S, R5900.OpIndexes.ASM_MAX_S, R5900.OpIndexes.ASM_MIN_S,
                R5900.OpIndexes.ASM_ADD_S, R5900.OpIndexes.ASM_SUB_S, R5900.OpIndexes.ASM_ADDA_S, R5900.OpIndexes.ASM_SUBA_S,
                R5900.OpIndexes.ASM_SQRT_S, R5900.OpIndexes.ASM_RSQRT_S, R5900.OpIndexes.ASM_MUL_S, R5900.OpIndexes.ASM_MULA_S,
                R5900.OpIndexes.ASM_MADD_S, R5900.OpIndexes.ASM_MADDA_S, R5900.OpIndexes.ASM_MSUB_S, R5900.OpIndexes.ASM_MSUBA_S,
                R5900.OpIndexes.ASM_DIV_S, R5900.OpIndexes.ASM_CVT_S_W, R5900.OpIndexes.ASM_CVT_W_S,
                R5900.OpIndexes.ASM_C_EQ_S, R5900.OpIndexes.ASM_C_LE_S, R5900.OpIndexes.ASM_C_LT_S);

            SetPlanFlags(table, PlanUseFCr,
                R5900.OpIndexes.ASM_CFC1, R5900.OpIndexes.ASM_CTC1,
                R5900.OpIndexes.ASM_BC1F, R5900.OpIndexes.ASM_BC1FL, R5900.OpIndexes.ASM_BC1T, R5900.OpIndexes.ASM_BC1TL,
                R5900.OpIndexes.ASM_ABS_S, R5900.OpIndexes.ASM_NEG_S, R5900.OpIndexes.ASM_MAX_S, R5900.OpIndexes.ASM_MIN_S, R5900.OpIndexes.ASM_C_F_S,
                R5900.OpIndexes.ASM_ADD_S, R5900.OpIndexes.ASM_SUB_S, R5900.OpIndexes.ASM_ADDA_S, R5900.OpIndexes.ASM_SUBA_S,
                R5900.OpIndexes.ASM_SQRT_S, R5900.OpIndexes.ASM_RSQRT_S, R5900.OpIndexes.ASM_MUL_S, R5900.OpIndexes.ASM_MULA_S,
                R5900.OpIndexes.ASM_MADD_S, R5900.OpIndexes.ASM_MADDA_S, R5900.OpIndexes.ASM_MSUB_S, R5900.OpIndexes.ASM_MSUBA_S,
                R5900.OpIndexes.ASM_DIV_S, R5900.OpIndexes.ASM_CVT_S_W,
                R5900.OpIndexes.ASM_C_EQ_S, R5900.OpIndexes.ASM_C_LE_S, R5900.OpIndexes.ASM_C_LT_S);

            SetPlanFlags(table, PlanUseFAcc,
                R5900.OpIndexes.ASM_ADDA_S, R5900.OpIndexes.ASM_SUBA_S, R5900.OpIndexes.ASM_MULA_S,
                R5900.OpIndexes.ASM_MADD_S, R5900.OpIndexes.ASM_MADDA_S, R5900.OpIndexes.ASM_MSUB_S, R5900.OpIndexes.ASM_MSUBA_S);

            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static KnownGprConstantHandler[] BuildKnownGprConstantHandlerTable()
        {
            KnownGprConstantHandler[] table = new KnownGprConstantHandler[CompileOpcodeTableSize];
            table[R5900.OpIndexes.ASM_LUI] = KnownLui;
            table[R5900.OpIndexes.ASM_ADDI] = KnownAdd32Immediate;
            table[R5900.OpIndexes.ASM_ADDIU] = KnownAdd32Immediate;
            table[R5900.OpIndexes.ASM_DADDI] = KnownAdd64Immediate;
            table[R5900.OpIndexes.ASM_DADDIU] = KnownAdd64Immediate;
            table[R5900.OpIndexes.ASM_ORI] = KnownOrImmediate;
            table[R5900.OpIndexes.ASM_ANDI] = KnownAndImmediate;
            table[R5900.OpIndexes.ASM_XORI] = KnownXorImmediate;
            table[R5900.OpIndexes.ASM_ADDU] = KnownAdd32Registers;
            table[R5900.OpIndexes.ASM_DADDU] = KnownAdd64Registers;
            table[R5900.OpIndexes.ASM_SUBU] = KnownSubtract32Registers;
            table[R5900.OpIndexes.ASM_DSUBU] = KnownSubtract64Registers;
            table[R5900.OpIndexes.ASM_OR] = KnownOrRegisters;
            table[R5900.OpIndexes.ASM_AND] = KnownAndRegisters;
            table[R5900.OpIndexes.ASM_XOR] = KnownXorRegisters;
            return table;
        }

        private struct BranchPatch
        {
            public int Rel32;
            public int TargetIndex;
            // A CALL patch is the only edge allowed to enter an inline-footer label:
            // that label begins by popping the pushed continuation. Any JMP reaching it
            // would pop the block's own frame and desync RSP for the rest of the block.
            public bool IsCall;
        }

        // Fixed-capacity temporary collections, owned by the thread's CompileWorkspace.
        // No guest-PC-range-sized allocations or resize/copy paths during compilation.
        private sealed class BranchPatchBuffer
        {
            private readonly BranchPatch[] _items = new BranchPatch[8192];
            public int Count { get; private set; }
            public BranchPatch this[int index] => _items[index];

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Clear() => Count = 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(int rel32, int targetIndex, bool isCall = false)
            {
                if (Count == _items.Length)
                    throw new InvalidOperationException("EE JIT fixed branch-patch workspace exhausted.");
                _items[Count++] = new BranchPatch { Rel32 = rel32, TargetIndex = targetIndex, IsCall = isCall };
            }
        }

        private sealed class ArrayIndexSet
        {
            private const int MaxEntries = 8192;
            private int _min, _max;
            private readonly IndexTable _values = new IndexTable();
            private readonly int[] _items = new int[MaxEntries];

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Reset(int min, int max)
            {
                _values.Clear();
                _min = min;
                _max = max;
            }

            public int this[int position] => _items[position];

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(int value)
            {
                if (value < _min || value > _max) return;
                if (_values.Contains(value)) return;
                if (_values.Count == MaxEntries)
                    throw new InvalidOperationException("EE JIT fixed index-set workspace exhausted.");
                _items[_values.Count] = value;
                _values.Set(value, 0);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Contains(int value) => value >= _min && value <= _max && _values.Contains(value);

            public int Count => _values.Count;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void CopySortedTo(IndexBuffer destination)
            {
                destination.SetLength(_values.Count);
                for (int i = 0; i < destination.Length; i++) destination[i] = _items[i];
                destination.Sort();
            }
        }

        private sealed class IntTraceBuffer
        {
            private readonly int[] _items = new int[8192];
            public int Count { get; private set; }
            public int this[int index] => _items[index];

            public void Reset(int capacity) => Count = 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(int value)
            {
                if (Count == _items.Length)
                    throw new InvalidOperationException("EE JIT fixed trace workspace exhausted.");
                _items[Count++] = value;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void CopyTo(IndexBuffer destination)
            {
                destination.SetLength(Count);
                for (int i = 0; i < Count; i++) destination[i] = _items[i];
            }
        }

        private sealed class ArrayIndexMap
        {
            private const int MaxEntries = 8192;
            private int _min, _max;
            private readonly IndexTable _values = new IndexTable();

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Reset(int min, int max)
            {
                _values.Clear();
                _min = min;
                _max = max;
            }

            public int this[int key]
            {
                set
                {
                    if (key < _min || key > _max)
                        throw new IndexOutOfRangeException();
                    if (_values.Count == MaxEntries && !_values.Contains(key))
                        throw new InvalidOperationException("EE JIT fixed label workspace exhausted.");
                    _values.Set(key, value);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGetValue(int key, out int value)
            {
                if (key >= _min && key <= _max) return _values.TryGetValue(key, out value);
                value = 0;
                return false;
            }
        }

        private sealed class CompileWorkspace
        {
            public readonly ArrayIndexMap Labels = new ArrayIndexMap();
            public readonly ArrayIndexSet Retained = new ArrayIndexSet();
            public readonly ArrayIndexSet InlineFooterTargets = new ArrayIndexSet();
            public readonly ArrayIndexSet FlatIndices = new ArrayIndexSet();
            public readonly ArrayIndexSet InlinedIndices = new ArrayIndexSet();
            public readonly ArrayIndexSet JumpTargets = new ArrayIndexSet();
            public readonly ArrayIndexSet JoinTargets = new ArrayIndexSet();
            public readonly ArrayIndexSet ConsumedDelays = new ArrayIndexSet();
            public readonly ArrayIndexSet LoopPath = new ArrayIndexSet();
            public readonly ArrayIndexSet LinearScanned = new ArrayIndexSet();
            public readonly ArrayIndexSet LinearOwned = new ArrayIndexSet();
            public readonly BranchPatchBuffer BranchPatches = new BranchPatchBuffer();
            public readonly IntTraceBuffer LinearTrace = new IntTraceBuffer();
            public readonly X86BlockShape LinearShape = new X86BlockShape();
            public readonly IndexBuffer AttributionIndices = new IndexBuffer();
            public readonly IndexBuffer AttributionOffsets = new IndexBuffer();
            public readonly IndexBuffer CompatibilityIndices = new IndexBuffer();

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Reset(int minIndex, int maxIndex)
            {
                Labels.Reset(minIndex, maxIndex);
                Retained.Reset(minIndex, maxIndex);
                InlineFooterTargets.Reset(minIndex, maxIndex);
                FlatIndices.Reset(minIndex, maxIndex);
                InlinedIndices.Reset(minIndex, maxIndex);
                JumpTargets.Reset(minIndex, maxIndex);
                JoinTargets.Reset(minIndex, maxIndex);
                ConsumedDelays.Reset(minIndex, maxIndex + 1);
                LinearScanned.Reset(minIndex, maxIndex + 1);
                LinearOwned.Reset(minIndex, maxIndex + 1);
                LinearTrace.Reset(Math.Min(Math.Max(1, maxIndex - minIndex + 1), 64));
                BranchPatches.Clear();
            }
        }

        [ThreadStatic]
        private static CompileWorkspace _compileWorkspace;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static CompileWorkspace AcquireCompileWorkspace(int minIndex, int maxIndex)
        {
            CompileWorkspace workspace = _compileWorkspace;
            if (workspace == null)
            {
                workspace = new CompileWorkspace();
                _compileWorkspace = workspace;
            }
            workspace.Reset(minIndex, maxIndex);
            return workspace;
        }

        [ThreadStatic]
        private static X64Emitter _compileEmitter;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static X64Emitter AcquireCompileEmitter()
        {
            X64Emitter emitter = _compileEmitter;
            if (emitter == null)
            {
                emitter = new X64Emitter();
                _compileEmitter = emitter;
            }
            else
            {
                emitter.Reset();
            }
            return emitter;
        }

        // Instructions whose COUNT retire may be folded into the next flush: they cannot
        // leave the block mid-instruction (no trap, no memory access, no call out) and
        // cannot observe COUNT. A straight run of them retires as one COUNT += n, emitted
        // before the next instruction that is not one of them, before every label an edge
        // can land on, and before every exit -- so COUNT is exact wherever it is seen.
        private static readonly bool[] CountBatchable = BuildCountBatchable();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool[] BuildCountBatchable()
        {
            int[] ops =
            {
                R5900.OpIndexes.ASM_NOP,
                R5900.OpIndexes.ASM_ADDU, R5900.OpIndexes.ASM_ADDIU, R5900.OpIndexes.ASM_SUBU,
                R5900.OpIndexes.ASM_DADDU, R5900.OpIndexes.ASM_DADDIU, R5900.OpIndexes.ASM_DSUBU,
                R5900.OpIndexes.ASM_AND, R5900.OpIndexes.ASM_ANDI, R5900.OpIndexes.ASM_OR, R5900.OpIndexes.ASM_ORI,
                R5900.OpIndexes.ASM_XOR, R5900.OpIndexes.ASM_XORI, R5900.OpIndexes.ASM_NOR, R5900.OpIndexes.ASM_LUI,
                R5900.OpIndexes.ASM_SLT, R5900.OpIndexes.ASM_SLTI, R5900.OpIndexes.ASM_SLTU, R5900.OpIndexes.ASM_SLTIU,
                R5900.OpIndexes.ASM_SLL, R5900.OpIndexes.ASM_SRL, R5900.OpIndexes.ASM_SRA,
                R5900.OpIndexes.ASM_SLLV, R5900.OpIndexes.ASM_SRLV, R5900.OpIndexes.ASM_SRAV,
                R5900.OpIndexes.ASM_DSLL, R5900.OpIndexes.ASM_DSRL, R5900.OpIndexes.ASM_DSRA,
                R5900.OpIndexes.ASM_DSLL32, R5900.OpIndexes.ASM_DSRL32, R5900.OpIndexes.ASM_DSRA32,
                R5900.OpIndexes.ASM_DSLLV, R5900.OpIndexes.ASM_DSRLV, R5900.OpIndexes.ASM_DSRAV,
                R5900.OpIndexes.ASM_MOVZ, R5900.OpIndexes.ASM_MOVN,
                R5900.OpIndexes.ASM_MFHI, R5900.OpIndexes.ASM_MFLO, R5900.OpIndexes.ASM_MTHI, R5900.OpIndexes.ASM_MTLO,
                R5900.OpIndexes.ASM_MFHI1, R5900.OpIndexes.ASM_MFLO1, R5900.OpIndexes.ASM_MTHI1, R5900.OpIndexes.ASM_MTLO1,
            };
            int max = 0;
            for (int i = 0; i < ops.Length; i++)
                if (ops[i] > max) max = ops[i];
            bool[] table = new bool[max + 1];
            for (int i = 0; i < ops.Length; i++)
                if (ops[i] >= 0)
                    table[ops[i]] = true;
            return table;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsCountBatchable(int opIndex) =>
            (uint)opIndex < (uint)CountBatchable.Length && CountBatchable[opIndex];

        // Instructions that may leave the GPR cache valid for the next one (JITx86.GprCache):
        // the pure ALU set and the TLB memory ops. Their emitters either write through the
        // cache or have their destinations dropped afterwards by TryEmit.
        // Instructions whose COUNT retirement joins the pending batch: the pure ALU set,
        // which never observes COUNT, and the TLB memory ops, whose only COUNT observers
        // (hardware handlers, faults, invalidation) sit on rare paths that add the exact
        // pending count themselves (Instructions.EE.EmitDeferredMemoryPaths).

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsCountDeferrable(int opIndex) =>
            IsCountBatchable(opIndex) || IsTlbMemoryOp(opIndex) || IsCountFreeRegisterOp(opIndex) ||
            IsTrappingAdd(opIndex);

        // ADD/ADDI/DADD/DADDI/SUB/DSUB: plain ALU ops whose only COUNT observer is the
        // overflow exception, whose per-site stub adds the cycles pending at that site
        // (X86BlockEmitter.EmitOverflowExitBlock). Their emitters read and write through
        // GprCache like the ALU set.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsTrappingAdd(int opIndex) =>
            (opIndex == R5900.OpIndexes.ASM_ADD || opIndex == R5900.OpIndexes.ASM_ADDI ||
            opIndex == R5900.OpIndexes.ASM_DADD || opIndex == R5900.OpIndexes.ASM_DADDI ||
            opIndex == R5900.OpIndexes.ASM_SUB || opIndex == R5900.OpIndexes.ASM_DSUB);

        // Register-only instructions that neither observe COUNT nor fault nor leave the
        // block: the packed MMI set and the COP1 register ops (not the BC1 branches; R5900
        // FPU never traps). Their retirement joins the pending batch like the ALU set's,
        // instead of one ADD per instruction plus a flush of the batch before each.
        private static readonly bool[] CountFreeRegisterOps = BuildCountFreeRegisterOps();

        private static bool[] BuildCountFreeRegisterOps()
        {
            bool[] table = new bool[CompileOpcodeTableSize];
            for (int i = 0; i < table.Length; i++)
                table[i] = (OpcodeMetadata[i] & OpcodeFlagPacked) != 0;
            int[] cop1 =
            {
                R5900.OpIndexes.ASM_ADD_S, R5900.OpIndexes.ASM_SUB_S, R5900.OpIndexes.ASM_MUL_S,
                R5900.OpIndexes.ASM_DIV_S, R5900.OpIndexes.ASM_SQRT_S, R5900.OpIndexes.ASM_RSQRT_S,
                R5900.OpIndexes.ASM_ADDA_S, R5900.OpIndexes.ASM_SUBA_S, R5900.OpIndexes.ASM_MULA_S,
                R5900.OpIndexes.ASM_MADD_S, R5900.OpIndexes.ASM_MSUB_S,
                R5900.OpIndexes.ASM_MADDA_S, R5900.OpIndexes.ASM_MSUBA_S,
                R5900.OpIndexes.ASM_ABS_S, R5900.OpIndexes.ASM_MOV_S, R5900.OpIndexes.ASM_NEG_S,
                R5900.OpIndexes.ASM_MIN_S, R5900.OpIndexes.ASM_MAX_S,
                R5900.OpIndexes.ASM_CVT_S_W, R5900.OpIndexes.ASM_CVT_W_S,
                R5900.OpIndexes.ASM_C_EQ_S, R5900.OpIndexes.ASM_C_LE_S, R5900.OpIndexes.ASM_C_LT_S,
                R5900.OpIndexes.ASM_C_F_S,
                R5900.OpIndexes.ASM_MFC1, R5900.OpIndexes.ASM_MTC1,
            };
            for (int i = 0; i < cop1.Length; i++)
                if ((uint)cop1[i] < (uint)table.Length)
                    table[cop1[i]] = true;
            return table;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsCountFreeRegisterOp(int opIndex) =>
            (uint)opIndex < (uint)CountFreeRegisterOps.Length && CountFreeRegisterOps[opIndex];

        // Register-only EE instructions that cannot start, stop or reach VU0 (no memory
        // access, no control flow, no COP2): the ALU batch set, the packed MMI set and the
        // COP1 register ops. Compile-time VU0 knowledge (idle, clamped VF/ACC) carries
        // across them from one COP2 macro to the next.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsVu0NeutralOp(int opIndex) =>
            IsCountBatchable(opIndex) || IsCountFreeRegisterOp(opIndex) || IsTrappingAdd(opIndex);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static bool IsGprCacheAware(int opIndex) =>
            IsCountBatchable(opIndex) || IsTlbMemoryOp(opIndex) || IsTrappingAdd(opIndex);

        // A COP1 or MMI emitter may consume/write the authoritative register bank
        // without touching R12/RDI, which hold the two write-through GPR mappings.
        // Keep *unmodified* mappings through those instructions. Branches/other
        // control flow must still terminate provenance at their existing barriers.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static bool IsGprCachePreserving(ref R5900.ICacheEntry op)
        {
            int index = op.Index;
            if (IsGprCacheAware(index)) return true;
            if ((uint)index < (uint)OpcodeMetadata.Length && (OpcodeMetadata[index] & OpcodeFlagPacked) != 0) return true;
            if (index == R5900.OpIndexes.ASM_LWC1 || index == R5900.OpIndexes.ASM_SWC1) return true;
            if ((op.u32 >> 26) != 0x11u) return false;
            return index != R5900.OpIndexes.ASM_BC1F && index != R5900.OpIndexes.ASM_BC1FL &&
                   index != R5900.OpIndexes.ASM_BC1T && index != R5900.OpIndexes.ASM_BC1TL;
        }

        // These forms write Rt without reading its old contents. The conservative
        // fallback remains Rs|Rt for instructions with more complicated input rules.
        // This is allocation-only analysis: an extra read bit can waste a cache slot,
        // but no bit here can change an architectural value.
        // A conditional branch forward whose not-taken side the instructions after it continue.
        internal static bool IsForwardConditional(ref R5900.ICacheEntry op, int index) =>
            IsConditionalBranch(ref op) && !IsAlwaysTakenConditionalBranch(ref op) && op.bTarget > index;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static uint GprCacheReadMask(ref R5900.ICacheEntry op)
        {
            if (op.Index == R5900.OpIndexes.ASM_MTC1 || op.Index == R5900.OpIndexes.ASM_CTC1)
                return 1u << (op.Rt & 31);
            if (op.Index == R5900.OpIndexes.ASM_LWC1 || op.Index == R5900.OpIndexes.ASM_SWC1)
                return 1u << (op.Rs & 31);
            if ((op.u32 >> 26) == 0x11u)
                return 0; // COP1 arithmetic/compare/move reads FPRs, not GPRs.
            switch (op.Index)
            {
                case R5900.OpIndexes.ASM_NOP:
                case R5900.OpIndexes.ASM_LUI:
                case R5900.OpIndexes.ASM_MFHI:
                case R5900.OpIndexes.ASM_MFLO:
                case R5900.OpIndexes.ASM_MFHI1:
                case R5900.OpIndexes.ASM_MFLO1:
                    return 0;
                case R5900.OpIndexes.ASM_ADDI:
                case R5900.OpIndexes.ASM_ADDIU:
                case R5900.OpIndexes.ASM_DADDI:
                case R5900.OpIndexes.ASM_DADDIU:
                case R5900.OpIndexes.ASM_ANDI:
                case R5900.OpIndexes.ASM_ORI:
                case R5900.OpIndexes.ASM_XORI:
                case R5900.OpIndexes.ASM_SLTI:
                case R5900.OpIndexes.ASM_SLTIU:
                case R5900.OpIndexes.ASM_MTHI:
                case R5900.OpIndexes.ASM_MTLO:
                case R5900.OpIndexes.ASM_MTHI1:
                case R5900.OpIndexes.ASM_MTLO1:
                    return 1u << (op.Rs & 31);
                case R5900.OpIndexes.ASM_SLL:
                case R5900.OpIndexes.ASM_SRL:
                case R5900.OpIndexes.ASM_SRA:
                case R5900.OpIndexes.ASM_DSLL:
                case R5900.OpIndexes.ASM_DSRL:
                case R5900.OpIndexes.ASM_DSRA:
                case R5900.OpIndexes.ASM_DSLL32:
                case R5900.OpIndexes.ASM_DSRL32:
                case R5900.OpIndexes.ASM_DSRA32:
                    return 1u << (op.Rt & 31);
                case R5900.OpIndexes.ASM_LB:
                case R5900.OpIndexes.ASM_LBU:
                case R5900.OpIndexes.ASM_LH:
                case R5900.OpIndexes.ASM_LHU:
                case R5900.OpIndexes.ASM_LW:
                case R5900.OpIndexes.ASM_LWU:
                case R5900.OpIndexes.ASM_LD:
                case R5900.OpIndexes.ASM_LQ:
                case R5900.OpIndexes.ASM_JR:
                case R5900.OpIndexes.ASM_JALR:
                case R5900.OpIndexes.ASM_BLEZ:
                case R5900.OpIndexes.ASM_BLEZL:
                case R5900.OpIndexes.ASM_BGTZ:
                case R5900.OpIndexes.ASM_BGTZL:
                case R5900.OpIndexes.ASM_BLTZ:
                case R5900.OpIndexes.ASM_BLTZL:
                case R5900.OpIndexes.ASM_BGEZ:
                case R5900.OpIndexes.ASM_BGEZL:
                    return 1u << (op.Rs & 31);
                case R5900.OpIndexes.ASM_J:
                case R5900.OpIndexes.ASM_JAL:
                    return 0;
                case -2:
                    // Macros read the bank, but for the address of a memory transfer.
                    return op.MacroIndex == MacroOpIndexes.ASM_MACRO_LQC2 || op.MacroIndex == MacroOpIndexes.ASM_MACRO_SQC2
                        ? 1u << (op.Rs & 31) : 0;
                default:
                    return (1u << (op.Rs & 31)) | (1u << (op.Rt & 31));
            }
        }

        // A conditional branch whose not-taken side goes on with the register cache: the one
        // form EmitNativeBranch emits with the slot ahead of the compare, or (branch-likely)
        // on the taken side alone.
        private static bool KeepsGprCachePast(DecodedOps cache, int index)
        {
            ref R5900.ICacheEntry op = ref cache[index];
            if (!IsConditionalBranch(ref op) || IsAlwaysTakenConditionalBranch(ref op) || IsLinkBranch(ref op) ||
                index + 1 >= cache.Count || !cache.IsCached(index + 1))
                return false;
            return IsLikely(ref op) || DelaySlotLeavesCondition(ref op, ref cache[index + 1]);
        }

        // Compiler-only reuse planning. Look across up to 32 contiguous cache-aware
        // operations rather than losing a profitable value after eight instructions.
        // Stop at every non-cache-aware instruction (but include its read operands so
        // a terminal branch compare can still reuse an ALU result). Never cross an
        // invalid instruction. A register overwritten before a future read does not
        // make its OLD value worth retaining; conditional writes conservatively end
        // that value's lifetime too. All runtime writes remain write-through.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static uint GprCacheWantAfter(DecodedOps cache, int index, X64RegPlan p, ArrayIndexSet joins = null)
        {
            uint want = 0;
            uint near = 0;
            uint overwritten = 1u; // $zero is never cached.
            int end = Math.Min(cache.Count - 1, index + 32);
            for (int k = index + 1; k <= end; k++)
            {
                if (!cache.IsCached(k) || (joins != null && joins.Contains(k)))
                    break;
                ref DecodedOps.GprFacts facts = ref cache.Facts(k);
                if (!facts.Known)
                {
                    ref R5900.ICacheEntry n = ref cache[k];
                    facts.Reads = GprCacheReadMask(ref n);
                    facts.Writes = GetPotentialGprWriteMask(ref n);
                    facts.Ends = n.Index == -2 ? IsNativeBranch(ref n) : !IsGprCachePreserving(ref n);
                    facts.Known = true;
                }
                uint reads = facts.Reads & ~overwritten;
                want |= reads;
                if (k <= index + 4)
                    near |= reads;
                overwritten |= facts.Writes;
                if (facts.Ends && (joins == null || cache[k].Index == -2 || !KeepsGprCachePast(cache, k)))
                    break;
            }
            p.GprCacheNearMask = near;
            return want;
        }

        // Allocation-only lookahead for the two normalized COP1 operand XMMs.
        // Do not retain a value past its next architectural write, a packed op
        // (which uses XMM7), a macro, or any non-linear/control-flow boundary.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static uint FpuOperandWantAfter(DecodedOps cache, int index, X64RegPlan p)
        {
            uint want = 0;
            uint repeated = 0;
            uint overwritten = 0;
            int end = Math.Min(cache.Count - 1, index + 12);
            for (int k = index + 1; k <= end; k++)
            {
                if (!cache.IsCached(k))
                    break;
                ref R5900.ICacheEntry next = ref cache[k];
                if (!X86InstructionSet.FpuOperandCache.IsPreserving(next.Index))
                    break;
                uint reads = X86InstructionSet.FpuOperandCache.NormalizedReadMask(ref next) & ~overwritten;
                repeated |= reads & want;
                want |= reads;
                overwritten |= X86InstructionSet.FpuOperandCache.WriteMask(ref next);
            }
            p.FpuOperandCacheRepeatMask = repeated;
            return want;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void FlushNopCycles(X64Emitter x, X64RegPlan p, ref int pendingNopCycles)
        {
            X86BlockEmitter.EmitRetireCount(x, p, pendingNopCycles);
            pendingNopCycles = 0;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static X86BuildResult BuildStreamingLinear(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int start, int scanLimit, int normalReturnValue, int excArithmeticOverflow, X64RegPlan? plan = null, X86InstructionSet? instructionSet = null)
        {
            X64RegPlan p = plan ?? X64RegPlan.Default();
            X86InstructionSet set = instructionSet ?? X86InstructionDispatch.ActiveInstructionSet;
            int blockLimit = scanLimit > 0 ? scanLimit : DefaultLinearScanLimit;
            int hardEnd = Math.Min(cache.Count - 1, start + blockLimit - 1);

            X86BuildResult result = new X86BuildResult
            {
                NativeComplete = false,
                TerminalBounceIndex = -1
            };

            if ((uint)start >= (uint)cache.Count)
                return result;

            int markMin = start;
            int markMax = hardEnd + 1;
            CompileWorkspace linearWorkspace = AcquireCompileWorkspace(markMin, markMax);
            ArrayIndexSet scanned = linearWorkspace.LinearScanned;
            ArrayIndexSet owned = linearWorkspace.LinearOwned;
            IntTraceBuffer traceEvents = EnableTraceLog ? linearWorkspace.LinearTrace : null;

            int maxIndex = start - 1;
            int stopIndex = -1;
            X86StopReason stopReason = X86StopReason.None;
            bool emittedReturn = false;
            bool needsCfgScanner = false;

            if (ConfigureRegisterPlanUsageLinear(ee, cache, start, hardEnd, set, p, out int prescannedThrough, out int retainableThrough))
            {
                result.TerminalBounceIndex = start;
                return result;
            }

            X64Emitter x = AcquireCompileEmitter();
            if (p.UseVu0Base && NativeVu0Registers == 0)
            {
                BuildNativeVu0Pointers(ee);
                if (NativeVu0Registers == 0)
                {
                    result.TerminalBounceIndex = start;
                    return result;
                }
            }
            X86BlockEmitter.EmitInitBlock(x, p, ee.x86CtxPtr, ee.JitICache, start, ee.tlbMapTablePtr);

            int pendingNopCycles = 0;
            for (int cursor = start; cursor <= hardEnd; cursor++)
            {
                if (cursor > prescannedThrough && !EnsureDecoded(ee, cache, cursor))
                {
                    stopIndex = cursor;
                    stopReason = X86StopReason.DecodeFailed;
                    break;
                }

                ref R5900.ICacheEntry op = ref cache[cursor];
                scanned.Add(cursor);
                TraceRecordIndex(traceEvents, cursor);

                if (cursor > retainableThrough && !CanRetainDecoded(set, ref op))
                {
                    stopIndex = cursor;
                    stopReason = X86StopReason.CannotJit;
                    break;
                }

                if (IsConditionalBranch(ref op) || IsControlFlowWithDelaySlot(ref op) || IsRegisterJump(ref op))
                {
                    stopIndex = cursor;
                    stopReason = X86StopReason.ControlFlow;
                    needsCfgScanner = true;
                    break;
                }

                owned.Add(cursor);
                maxIndex = cursor;
                if (!IsCountDeferrable(op.Index))
                {
                    FlushNopCycles(x, p, ref pendingNopCycles);
                }

                if (p.Vu0FlagStateCacheRunMode)
                {
                    bool cacheSafe = op.Index == -2 && MacroSupportsFlagStateCache(op.MacroIndex);
                    if (p.Vu0FlagStateCacheActive && !cacheSafe)
                        X86BlockEmitter.EmitFlushVu0FlagStateCacheRun(x, p);
                    else if (!p.Vu0FlagStateCacheActive && cacheSafe &&
                             NextLinearInstructionSupportsFlagStateCache(ee, cache, cursor, hardEnd, set))
                        X86BlockEmitter.EmitEnterVu0FlagStateCacheRun(x, p);
                }

                if (op.Index == R5900.OpIndexes.ASM_BREAK)
                {
                    X86BlockEmitter.EmitBreakTerminalBlock(x, p, cursor);
                    result.NativeOpCount++;
                    emittedReturn = true;
                    stopIndex = cursor;
                    stopReason = X86StopReason.TerminalSystem;
                    break;
                }

                if (op.Index == R5900.OpIndexes.ASM_SYSCALL)
                {
                    X86BlockEmitter.EmitSyscallTerminalBlock(x, p, cursor, 1);
                    result.NativeOpCount++;
                    emittedReturn = true;
                    stopIndex = cursor;
                    stopReason = X86StopReason.TerminalSystem;
                    break;
                }

                if (op.Index == R5900.OpIndexes.ASM_ERET)
                {
                    X86BlockEmitter.EmitEretTerminalBlock(x, p, 1);
                    result.NativeOpCount++;
                    emittedReturn = true;
                    stopIndex = cursor;
                    stopReason = X86StopReason.TerminalSystem;
                    break;
                }

                p.SuppressVu0DestWrite = CanSuppressCurrentVu0DestinationWrite(ee, cache, cursor, hardEnd, set, ref op);
                p.SuppressVu0MacMirrorWrite = op.Index == -2 && MacroSupportsFlagStateCache(op.MacroIndex) &&
                                                NextLinearInstructionSupportsFlagStateCache(ee, cache, cursor, hardEnd, set);

                EmitChainInstructionBases(x, p, ref op);
                p.CurrentInstructionIndex = cursor;
                p.GprCacheWantMask = GprCacheWantAfter(cache, cursor, p);
                p.FpuOperandCacheWantMask = FpuOperandWantAfter(cache, cursor, p);
                p.PendingCountCycles = pendingNopCycles;
                if (!set.TryEmit(x, p, ref op))
                {
                    stopIndex = cursor;
                    stopReason = X86StopReason.NotEmitted;
                    result.TerminalBounceIndex = cursor;
                    break;
                }

                InvalidateResolvedMemoryBasesAfterWrite(x, p, ref op);
                AdvanceDirectMemoryReuseState(ref op, p);
                AdvanceKnownGprConstantState(ref op, p);
                if (IsCountDeferrable(op.Index))
                    pendingNopCycles++;
                else
                    X86BlockEmitter.EmitRetireCount(x, p, 1);
                result.NativeOpCount++;
            }

            FlushNopCycles(x, p, ref pendingNopCycles);

            if (needsCfgScanner || owned.Count == 0 || result.NativeOpCount <= 0)
            {
                result.Shape = null;
                result.NativeComplete = false;
                result.NativeOpCount = 0;
                return result;
            }

            if (!emittedReturn)
            {
                if (p.Vu0FlagStateCacheRunMode)
                    X86BlockEmitter.EmitFlushVu0FlagStateCacheRun(x, p);
                X86BlockEmitter.EmitNormalBlockExitBlock(x, p, maxIndex, normalReturnValue);
            }

            if (x.NegativeReturnPatches.Count != 0)
            {
                int negativeReturn = x.Position;
                for (int i = 0; i < x.NegativeReturnPatches.Count; i++)
                    x.PatchRel32(x.NegativeReturnPatches[i], negativeReturn);
                x.NegativeReturnPatches.Clear();
                X86BlockEmitter.EmitReturnEaxBlock(x, p);
            }

            if (p.CheckOverflow && x.OverflowPatches.Count != 0)
            {
                X86BlockEmitter.EmitOverflowExitBlock(x, p, excArithmeticOverflow);
            }

            if (p.CompileMode == X86CompileMode.Chain)
                x.BeginColdCode();
            x.EmitColdPaths();
            Instructions.EE.EmitDeferredMemoryPaths(x, p);
            X86BlockEmitter.EmitNativeInvalidationFooter(x, start);
            Instructions.EE.EmitSharedMemoryFooters(x, p);
            X86BlockEmitter.EmitSharedReturnEpilogue(x, p);
            result.CodeLength = x.Code.Count;
            result.Emitter = x;
            result.EmittedX86InstructionCount = EnableTraceLog ? X64InstructionDecoder.CountInstructions(x.Code, x.Code.Count) : 0;
            X86BlockShape linearShape = linearWorkspace.LinearShape;
            linearShape.Reset();
            owned.CopySortedTo(linearShape.OwnedIndices);
            linearShape.OrderedIndices.CopyFrom(linearShape.OwnedIndices);
            if (EnableTraceLog) scanned.CopySortedTo(linearShape.ScannedIndices);
            if (traceEvents != null) traceEvents.CopyTo(linearShape.TraceEvents);
            linearShape.MaxIndex = maxIndex;
            linearShape.StopIndex = stopIndex;
            linearShape.StopReason = stopReason;
            result.Shape = linearShape;
            result.NativeComplete = true;
            return result;
        }



        private delegate int BranchConditionEmitter(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken);

        private static readonly bool[] NoGprInstruction = CreateNoGprInstructionTable();
        private static readonly bool[] NativeBranch = CreateNativeBranchTable();
        private static readonly bool[] LikelyBranch = CreateLikelyBranchTable();
        private static readonly bool[] NativeMacroBranch = CreateNativeMacroBranchTable();
        private static readonly bool[] LikelyMacroBranch = CreateLikelyMacroBranchTable();
        private static readonly BranchConditionEmitter[] BranchConditionEmitters = CreateBranchConditionEmitterTable();
        private static readonly BranchConditionEmitter[] MacroBranchConditionEmitters = CreateMacroBranchConditionEmitterTable();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool[] CreateNoGprInstructionTable()
        {
            bool[] table = new bool[4096];
            int[] ops =
            {
                R5900.OpIndexes.ASM_BC1F, R5900.OpIndexes.ASM_BC1FL, R5900.OpIndexes.ASM_BC1T, R5900.OpIndexes.ASM_BC1TL,
                R5900.OpIndexes.ASM_ABS_S, R5900.OpIndexes.ASM_MOV_S, R5900.OpIndexes.ASM_NEG_S, R5900.OpIndexes.ASM_MAX_S,
                R5900.OpIndexes.ASM_MIN_S, R5900.OpIndexes.ASM_C_F_S, R5900.OpIndexes.ASM_ADD_S, R5900.OpIndexes.ASM_SUB_S,
                R5900.OpIndexes.ASM_ADDA_S, R5900.OpIndexes.ASM_SUBA_S, R5900.OpIndexes.ASM_SQRT_S, R5900.OpIndexes.ASM_RSQRT_S,
                R5900.OpIndexes.ASM_MUL_S, R5900.OpIndexes.ASM_MULA_S, R5900.OpIndexes.ASM_MADD_S, R5900.OpIndexes.ASM_MADDA_S,
                R5900.OpIndexes.ASM_MSUB_S, R5900.OpIndexes.ASM_MSUBA_S, R5900.OpIndexes.ASM_DIV_S, R5900.OpIndexes.ASM_CVT_S_W,
                R5900.OpIndexes.ASM_CVT_W_S, R5900.OpIndexes.ASM_C_EQ_S, R5900.OpIndexes.ASM_C_LE_S, R5900.OpIndexes.ASM_C_LT_S
            };
            for (int i = 0; i < ops.Length; i++) table[ops[i]] = true;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool[] CreateNativeBranchTable()
        {
            bool[] table = new bool[4096];
            int[] ops =
            {
                R5900.OpIndexes.ASM_BEQ, R5900.OpIndexes.ASM_BEQL, R5900.OpIndexes.ASM_BNE, R5900.OpIndexes.ASM_BNEL,
                R5900.OpIndexes.ASM_BGTZ, R5900.OpIndexes.ASM_BGTZL, R5900.OpIndexes.ASM_BLEZ, R5900.OpIndexes.ASM_BLEZL,
                R5900.OpIndexes.ASM_BGEZ, R5900.OpIndexes.ASM_BGEZL, R5900.OpIndexes.ASM_BGEZAL, R5900.OpIndexes.ASM_BGEZALL,
                R5900.OpIndexes.ASM_BLTZ, R5900.OpIndexes.ASM_BLTZL, R5900.OpIndexes.ASM_BLTZAL, R5900.OpIndexes.ASM_BLTZALL,
                R5900.OpIndexes.ASM_BC0F, R5900.OpIndexes.ASM_BC0FL, R5900.OpIndexes.ASM_BC0T, R5900.OpIndexes.ASM_BC0TL,
                R5900.OpIndexes.ASM_BC1F, R5900.OpIndexes.ASM_BC1FL, R5900.OpIndexes.ASM_BC1T, R5900.OpIndexes.ASM_BC1TL
            };
            for (int i = 0; i < ops.Length; i++) table[ops[i]] = true;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool[] CreateLikelyBranchTable()
        {
            bool[] table = new bool[4096];
            int[] ops =
            {
                R5900.OpIndexes.ASM_BEQL, R5900.OpIndexes.ASM_BNEL, R5900.OpIndexes.ASM_BGTZL, R5900.OpIndexes.ASM_BLEZL,
                R5900.OpIndexes.ASM_BGEZL, R5900.OpIndexes.ASM_BGEZALL, R5900.OpIndexes.ASM_BLTZL, R5900.OpIndexes.ASM_BLTZALL,
                R5900.OpIndexes.ASM_BC0FL, R5900.OpIndexes.ASM_BC0TL, R5900.OpIndexes.ASM_BC1FL, R5900.OpIndexes.ASM_BC1TL
            };
            for (int i = 0; i < ops.Length; i++) table[ops[i]] = true;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool[] CreateNativeMacroBranchTable()
        {
            bool[] table = new bool[256];
            table[global::PX86.OpIndexes.ASM_MACRO_BC2F] = true;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2FL] = true;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2T] = true;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2TL] = true;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool[] CreateLikelyMacroBranchTable()
        {
            bool[] table = new bool[256];
            table[global::PX86.OpIndexes.ASM_MACRO_BC2FL] = true;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2TL] = true;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static BranchConditionEmitter[] CreateBranchConditionEmitterTable()
        {
            BranchConditionEmitter[] table = new BranchConditionEmitter[4096];
            table[R5900.OpIndexes.ASM_BEQ] = EmitBranchBeq;
            table[R5900.OpIndexes.ASM_BEQL] = EmitBranchBeq;
            table[R5900.OpIndexes.ASM_BNE] = EmitBranchBne;
            table[R5900.OpIndexes.ASM_BNEL] = EmitBranchBne;
            table[R5900.OpIndexes.ASM_BGEZ] = EmitBranchBgez;
            table[R5900.OpIndexes.ASM_BGEZL] = EmitBranchBgez;
            table[R5900.OpIndexes.ASM_BGEZAL] = EmitBranchBgez;
            table[R5900.OpIndexes.ASM_BGEZALL] = EmitBranchBgez;
            table[R5900.OpIndexes.ASM_BLTZ] = EmitBranchBltz;
            table[R5900.OpIndexes.ASM_BLTZL] = EmitBranchBltz;
            table[R5900.OpIndexes.ASM_BLTZAL] = EmitBranchBltz;
            table[R5900.OpIndexes.ASM_BLTZALL] = EmitBranchBltz;
            table[R5900.OpIndexes.ASM_BGTZ] = EmitBranchBgtz;
            table[R5900.OpIndexes.ASM_BGTZL] = EmitBranchBgtz;
            table[R5900.OpIndexes.ASM_BLEZ] = EmitBranchBlez;
            table[R5900.OpIndexes.ASM_BLEZL] = EmitBranchBlez;
            table[R5900.OpIndexes.ASM_BC0F] = EmitBranchBc0f;
            table[R5900.OpIndexes.ASM_BC0FL] = EmitBranchBc0f;
            table[R5900.OpIndexes.ASM_BC0T] = EmitBranchBc0t;
            table[R5900.OpIndexes.ASM_BC0TL] = EmitBranchBc0t;
            table[R5900.OpIndexes.ASM_BC1F] = EmitBranchBc1f;
            table[R5900.OpIndexes.ASM_BC1FL] = EmitBranchBc1f;
            table[R5900.OpIndexes.ASM_BC1T] = EmitBranchBc1t;
            table[R5900.OpIndexes.ASM_BC1TL] = EmitBranchBc1t;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static BranchConditionEmitter[] CreateMacroBranchConditionEmitterTable()
        {
            BranchConditionEmitter[] table = new BranchConditionEmitter[256];
            table[global::PX86.OpIndexes.ASM_MACRO_BC2F] = EmitBranchBc2f;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2FL] = EmitBranchBc2f;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2T] = EmitBranchBc2t;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2TL] = EmitBranchBc2t;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBeq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            constKnown = false; constTaken = false;
            if (op.Rs == op.Rt) { constKnown = true; constTaken = true; return -1; }
            if (op.Rs == 0) { GprCache.CmpZero64(x, p, op.Rt); return x.JzRel32Placeholder(); }
            if (op.Rt == 0) { GprCache.CmpZero64(x, p, op.Rs); return x.JzRel32Placeholder(); }
            GprCache.CmpEqual64(x, p, p.T0, op.Rs, op.Rt); return x.JeRel32Placeholder();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBne(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            constKnown = false; constTaken = false;
            if (op.Rs == op.Rt) { constKnown = true; constTaken = false; return -1; }
            if (op.Rs == 0) { GprCache.CmpZero64(x, p, op.Rt); return x.JnzRel32Placeholder(); }
            if (op.Rt == 0) { GprCache.CmpZero64(x, p, op.Rs); return x.JnzRel32Placeholder(); }
            GprCache.CmpEqual64(x, p, p.T0, op.Rs, op.Rt); return x.JnzRel32Placeholder();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBgez(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = op.Rs == 0; constTaken = constKnown; if (constKnown) return -1; GprCache.CmpZero64(x, p, op.Rs); return x.JgeRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBltz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = op.Rs == 0; constTaken = false; if (constKnown) return -1; GprCache.CmpZero64(x, p, op.Rs); return x.JlRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBgtz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = op.Rs == 0; constTaken = false; if (constKnown) return -1; GprCache.CmpZero64(x, p, op.Rs); return x.JgRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBlez(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = op.Rs == 0; constTaken = constKnown; if (constKnown) return -1; GprCache.CmpZero64(x, p, op.Rs); return x.JleRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBc0f(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = false; constTaken = false; x.TestMem8Imm8(p.CPrBase, p.CprOffsetFromBase(CprOff(13)) + 2, 0x80); return x.JzRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBc0t(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = false; constTaken = false; x.TestMem8Imm8(p.CPrBase, p.CprOffsetFromBase(CprOff(13)) + 2, 0x80); return x.JnzRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBc1f(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = false; constTaken = false; x.TestMem8Imm8(p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)) + 2, (byte)(FpuFlagC >> 16)); return x.JzRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBc1t(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        { constKnown = false; constTaken = false; x.TestMem8Imm8(p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)) + 2, (byte)(FpuFlagC >> 16)); return x.JnzRel32Placeholder(); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBc2f(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            constKnown = false; constTaken = false;
            // Bit clear (VU1 not busy) -> TEST result 0 -> ZF=1 -> Jz taken.
            x.TestMem8Imm8(X64Reg.RBP, Vu0RegistersVpuStatOffset + 1, 1);
            return x.JzRel32Placeholder();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitBranchBc2t(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            constKnown = false; constTaken = false;
            // Bit set (VU1 busy) -> TEST result nonzero -> ZF=0 -> Jnz taken.
            x.TestMem8Imm8(X64Reg.RBP, Vu0RegistersVpuStatOffset + 1, 1);
            return x.JnzRel32Placeholder();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ResetRegisterPlanUsage(X64RegPlan p)
        {
            // Always keep GPR live: most EE integer/control/memory skeletons consume it,
            // and it is cheap compared with misclassifying an opcode. The remaining bases
            // are enabled only when the retained block actually contains instructions that
            // can consume them.
            p.UseGPrBase = true;
            p.UseHIloSABase = false;
            p.UseHIloSA1Base = false;
            p.UseCPrBase = false;
            p.UseFPrBase = false;
            p.UseFCrBase = false;
            p.UseFAccBase = false;
            p.UseVu0Base = false;
            p.UseVu0NonvolatileXmm = false;
            p.UseVu0FlagStateCache = false;
            p.Vu0FlagStateCacheRunMode = false;
            p.Vu0FlagStateCacheActive = false;
            p.SuppressVu0DestWrite = false;
            p.SuppressVu0MacMirrorWrite = false;
            p.UseTlbMapBase = false;
            p.UseTlbMapPointer = false;
            p.MemoryResolveCacheMask = 0;
            p.MemoryStoreBaseMask = 0;
            p.MemoryReuseStraightLine = false;
            p.MemoryBaseReuseCompileSeenMask = 0;
            p.DirectMemoryReuseMask = 0;
            p.DirectMemorySeedMask = 0;
            p.EnableKnownGprConstants = false;
            p.KnownGprMask = 1u; // r0 is always known zero
            Array.Clear(p.KnownGprValues, 0, p.KnownGprValues.Length);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool InstructionUsesGPr(ref R5900.ICacheEntry op)
        {
            if (op.Index == -2)
                return true;

            int index = op.Index;
            return (uint)index >= (uint)NoGprInstruction.Length || !NoGprInstruction[index];
        }

        // A cached resolution costs a full first translation plus frame seeding.
        // Require enough subsequent hits to pay that cost; CFG blocks need extra
        // margin because accesses on different branches may never run together.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void SelectMemoryBaseReuse(X64RegPlan p, int[] uses)
        {
            p.MemoryResolveCacheMask = 0;
            for (int reg = 1; reg < 32; reg++)
            {
                bool stores = (p.MemoryStoreBaseMask & (1u << reg)) != 0;
                int minimumUses = p.MemoryReuseStraightLine ? (stores ? 8 : 5) : (stores ? 12 : 8);
                if (uses[reg] >= minimumUses)
                    p.MemoryResolveCacheMask |= 1u << reg;
            }
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ConfigureRegisterPlanUsage(DecodedOps cache, ReadOnlySpan<int> indices, X64RegPlan p)
        {
            ResetRegisterPlanUsage(p);
            if (indices == null)
                return;

            int[] memoryBaseUses = p.MemoryBaseUses;
            Array.Clear(memoryBaseUses, 0, memoryBaseUses.Length);
            bool sawRetained = false;
            bool anyNeedsGPr = false;
            bool sawTlbMemory = false;
            bool allFlagCacheSafe = true;
            int flagCacheMacroCount = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if ((uint)idx >= (uint)cache.Count)
                    continue;
                ref R5900.ICacheEntry op = ref cache[idx];
                sawRetained = true;
                if (InstructionUsesGPr(ref op)) anyNeedsGPr = true;
                MarkRegisterPlanUsage(ref op, p);
                if (op.Index == -2 && MacroSupportsFlagStateCache(op.MacroIndex)) flagCacheMacroCount++;
                else allFlagCacheSafe = false;
                if (IsTlbMemoryOp(op.Index))
                {
                    if (op.Rs != 0)
                    {
                        memoryBaseUses[op.Rs & 31]++;
                        if ((OpcodeMetadata[op.Index] & OpcodeFlagTlbStore) != 0)
                            p.MemoryStoreBaseMask |= 1u << (op.Rs & 31);
                    }
                    sawTlbMemory = true;
                }
            }
            SelectMemoryBaseReuse(p, memoryBaseUses);

            // Avoid preserving/loading RBX when every retained instruction is a
            // VU0 macro or a COP1 path that does not touch EE GPR state.
            if (sawRetained && !anyNeedsGPr)
                p.UseGPrBase = false;
            p.UseVu0FlagStateCache = false;
            p.Vu0FlagStateCacheRunMode = false;
            p.Vu0FlagStateCacheActive = false;
            ForceChainVu0FlagPlan(p);

            // CFG-retained blocks keep the runtime-validated generic reuse path. A runtime
            // edge may enter after an earlier emitted access, so compile-time direct reuse
            // seeding is intentionally disabled here.
            p.DirectMemoryReuseMask = 0;
            p.DirectMemorySeedMask = 0;
            // CFG-retained blocks may have multiple runtime entries. Do not propagate
            // compile-time GPR constants across an entry path we cannot prove.
            p.EnableKnownGprConstants = false;
            p.KnownGprMask = 1u;
            Array.Clear(p.KnownGprValues, 0, p.KnownGprValues.Length);

            p.UseTlbMapPointer = sawTlbMemory;
            p.UseTlbMapBase = sawTlbMemory && !p.UseVu0Base;
            ApplyMemoryBaseReusePolicy(p);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool ConfigureRegisterPlanUsageLinear(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int start, int hardEnd, X86InstructionSet set, X64RegPlan p, out int decodedThrough, out int retainableThrough)
        {
            decodedThrough = start - 1;
            retainableThrough = start - 1;
            ResetRegisterPlanUsage(p);
            p.MemoryReuseStraightLine = true;
            p.EnableKnownGprConstants = true;
            p.KnownGprMask = 1u;
            int[] memoryBaseUses = p.MemoryBaseUses;
            Array.Clear(memoryBaseUses, 0, memoryBaseUses.Length);
            bool sawRetained = false;
            bool anyNeedsGPr = false;
            bool sawTlbMemory = false;
            bool allFlagCacheSafe = true;
            int flagCacheMacroCount = 0;
            int currentFlagCacheRun = 0;
            int maxFlagCacheRun = 0;
            bool needsCfgScanner = false;
            for (int cursor = start; cursor <= hardEnd; cursor++)
            {
                if (!EnsureDecoded(ee, cache, cursor))
                    break;

                decodedThrough = cursor;
                ref R5900.ICacheEntry op = ref cache[cursor];
                if (!CanRetainDecoded(set, ref op))
                    break;

                retainableThrough = cursor;
                sawRetained = true;
                if (InstructionUsesGPr(ref op)) anyNeedsGPr = true;
                MarkRegisterPlanUsage(ref op, p);
                if (op.Index == -2 && MacroSupportsFlagStateCache(op.MacroIndex))
                {
                    flagCacheMacroCount++;
                    currentFlagCacheRun++;
                    if (currentFlagCacheRun > maxFlagCacheRun) maxFlagCacheRun = currentFlagCacheRun;
                }
                else
                {
                    allFlagCacheSafe = false;
                    currentFlagCacheRun = 0;
                }
                if (IsTlbMemoryOp(op.Index))
                {
                    if (op.Rs != 0)
                    {
                        memoryBaseUses[op.Rs & 31]++;
                        if ((OpcodeMetadata[op.Index] & OpcodeFlagTlbStore) != 0)
                            p.MemoryStoreBaseMask |= 1u << (op.Rs & 31);
                    }

                    // Every TLB memory op resolves through the MapEntry lookup, so every
                    // one of them needs the map-table pointer. There is no compile-time
                    // address specialization to exempt them: suppressing this left blocks
                    // whose accesses all had known addresses with UseTlbMapPointer=false,
                    // and the shared resolver footer then read an uninitialized frame slot
                    // as the map table.
                    sawTlbMemory = true;
                }

                AdvanceKnownGprConstantState(ref op, p);

                if (IsConditionalBranch(ref op) || IsControlFlowWithDelaySlot(ref op) || IsRegisterJump(ref op))
                {
                    needsCfgScanner = true;
                    break;
                }

                if (op.Index == R5900.OpIndexes.ASM_BREAK || op.Index == R5900.OpIndexes.ASM_SYSCALL || op.Index == R5900.OpIndexes.ASM_ERET)
                    break;
            }
            // Pure macro and GPR-free COP1 blocks do not need the EE GPR base.
            if (sawRetained && !anyNeedsGPr)
                p.UseGPrBase = false;
            p.UseVu0FlagStateCache = false;
            p.Vu0FlagStateCacheRunMode = false;
            p.Vu0FlagStateCacheActive = false;
            ForceChainVu0FlagPlan(p);

            // Cache only lineages long enough to amortize the first resolution and
            // seeding. Every later hit still validates vBase/size across page boundaries.
            p.MemoryBaseReuseCompileSeenMask = 0;
            SelectMemoryBaseReuse(p, memoryBaseUses);

            // The old same-path direct path skipped the range validation above and could
            // reuse a stale entry when an address crossed a mapping boundary. Keep it off;
            // the validated cache is nearly as cheap on hit and is safe for all offsets.
            p.DirectMemoryReuseMask = 0;
            p.DirectMemorySeedMask = 0;

            // Restart constant propagation at the real block entry after using it during
            // the pre-scan to determine whether a TLB base is needed at all.
            p.EnableKnownGprConstants = true;
            p.KnownGprMask = 1u;

            p.UseTlbMapPointer = sawTlbMemory;
            p.UseTlbMapBase = sawTlbMemory && !p.UseVu0Base;
            ApplyMemoryBaseReusePolicy(p);

            return needsCfgScanner;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool CanSuppressCurrentVu0DestinationWrite(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index, int hardEnd, X86InstructionSet set, ref R5900.ICacheEntry current)
        {
            if (current.Index != -2 || !TryGetVu0ArithmeticWrite(ref current, out bool currentAcc, out int currentReg, out int remainingMask))
                return false;

            // Walk only the straight-line arithmetic region.  The current publication is
            // dead iff every written lane is overwritten before any instruction can read it.
            for (int nextIndex = index + 1; nextIndex <= hardEnd && (uint)nextIndex < (uint)cache.Count; nextIndex++)
            {
                if (!cache.IsCached(nextIndex) && !EnsureDecoded(ee, cache, nextIndex))
                    return false;

                ref R5900.ICacheEntry next = ref cache[nextIndex];
                if (!CanRetainDecoded(set, ref next) || next.Index != -2 ||
                    !TryGetVu0ArithmeticWrite(ref next, out bool nextAcc, out int nextReg, out int nextMask))
                    return false;

                if (currentAcc)
                {
                    if (Vu0ArithmeticReadsAcc(next.MacroIndex))
                        return false;
                }
                else if (currentReg != 0 && Vu0ArithmeticReadsVf(ref next, currentReg))
                {
                    return false;
                }

                if (currentAcc == nextAcc && currentReg == nextReg)
                {
                    remainingMask &= ~nextMask;
                    if ((remainingMask & 0x0F) == 0)
                        return true;
                }
            }

            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool TryGetVu0ArithmeticWrite(ref R5900.ICacheEntry op, out bool writesAcc, out int reg, out int mask)
        {
            writesAcc = false;
            reg = 0;
            mask = op.MacroDest & 0x0F;
            if (mask == 0 || (uint)op.MacroIndex >= (uint)MacroCompileFlags.Length)
                return false;

            byte flags = MacroCompileFlags[op.MacroIndex];
            if ((flags & MacroFlagMaskedXYZ) != 0)
                mask &= 0x0E;
            if (mask == 0)
                return false;

            writesAcc = (flags & MacroFlagWritesAcc) != 0;
            if (writesAcc)
                return true;
            if ((flags & MacroFlagWritesVf) == 0)
                return false;

            reg = op.Fd;
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool Vu0ArithmeticReadsVf(ref R5900.ICacheEntry op, int reg)
        {
            if (op.Fs == reg)
                return true;
            return Vu0ArithmeticUsesFtRegister(op.MacroIndex) && op.Ft == reg;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Vu0ArithmeticUsesFtRegister(int macroIndex)
        {
            return (uint)macroIndex >= (uint)MacroCompileFlags.Length ||
                   (MacroCompileFlags[macroIndex] & MacroFlagNoFtRegister) == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Vu0ArithmeticReadsAcc(int macroIndex)
        {
            return (uint)macroIndex < (uint)MacroCompileFlags.Length &&
                   (MacroCompileFlags[macroIndex] & MacroFlagReadsAcc) != 0;
        }

        // Macros that neither read nor write MAC/STATUS/the flag pipe and cannot start VU0,
        // fault or leave the block: a flag-liveness walk steps over them.
        private static bool MacroIsFlagNeutral(int macroIndex) => macroIndex switch
        {
            global::PX86.OpIndexes.ASM_MACRO_QMFC2 or
            // LQC2/SQC2 touch only VF and memory; their one exit is the bus error a crashing
            // game takes, after which the flag pipe index is moot.
            global::PX86.OpIndexes.ASM_MACRO_LQC2 or global::PX86.OpIndexes.ASM_MACRO_SQC2 or
            global::PX86.OpIndexes.ASM_MACRO_QMTC2 or
            global::PX86.OpIndexes.ASM_MACRO_VMOVE or
            global::PX86.OpIndexes.ASM_MACRO_VMR32 or
            global::PX86.OpIndexes.ASM_MACRO_VNOP or
            global::PX86.OpIndexes.ASM_MACRO_VMFIR or
            global::PX86.OpIndexes.ASM_MACRO_VMTIR or
            global::PX86.OpIndexes.ASM_MACRO_VIADD or
            global::PX86.OpIndexes.ASM_MACRO_VIADDI or
            global::PX86.OpIndexes.ASM_MACRO_VISUB or
            global::PX86.OpIndexes.ASM_MACRO_VIAND or
            global::PX86.OpIndexes.ASM_MACRO_VIOR or
            global::PX86.OpIndexes.ASM_MACRO_VFTOI0 or
            global::PX86.OpIndexes.ASM_MACRO_VFTOI4 or
            global::PX86.OpIndexes.ASM_MACRO_VFTOI12 or
            global::PX86.OpIndexes.ASM_MACRO_VFTOI15 or
            global::PX86.OpIndexes.ASM_MACRO_VITOF0 or
            global::PX86.OpIndexes.ASM_MACRO_VITOF4 or
            global::PX86.OpIndexes.ASM_MACRO_VITOF12 or
            global::PX86.OpIndexes.ASM_MACRO_VITOF15 or
            global::PX86.OpIndexes.ASM_MACRO_VABS or
            global::PX86.OpIndexes.ASM_MACRO_VMAX or
            global::PX86.OpIndexes.ASM_MACRO_VMAXi or
            global::PX86.OpIndexes.ASM_MACRO_VMAXx or
            global::PX86.OpIndexes.ASM_MACRO_VMAXy or
            global::PX86.OpIndexes.ASM_MACRO_VMAXz or
            global::PX86.OpIndexes.ASM_MACRO_VMAXw or
            global::PX86.OpIndexes.ASM_MACRO_VMINI or
            global::PX86.OpIndexes.ASM_MACRO_VMINIi or
            global::PX86.OpIndexes.ASM_MACRO_VMINIx or
            global::PX86.OpIndexes.ASM_MACRO_VMINIy or
            global::PX86.OpIndexes.ASM_MACRO_VMINIz or
            global::PX86.OpIndexes.ASM_MACRO_VMINIw or
            // The divider's D/I and their sticky copies are its own bits of STATUS, and VCLIP
            // writes CLIP alone.
            global::PX86.OpIndexes.ASM_MACRO_VDIV or
            global::PX86.OpIndexes.ASM_MACRO_VSQRT or
            global::PX86.OpIndexes.ASM_MACRO_VRSQRT or
            global::PX86.OpIndexes.ASM_MACRO_VWAITQ or
            global::PX86.OpIndexes.ASM_MACRO_VCLIP => true,
            _ => false
        };


        // Are the MAC and Z/S conditions of the flag-writing macro at indices[pos] dead? Another
        // flag writer follows in emission order, contiguous, with nothing in between that
        // can read the flags (CFC2, VCALLMS, any other macro, memory access, control flow,
        // an entering label). Only register-only EE ops and flag-neutral macros may sit
        // between them. The current writer leaves VU0 idle (its finish gate) and nothing in
        // the walk can restart it, so no gate can leave the block before the next writer.
        private static bool Vu0FlagsDeadAhead(DecodedOps cache, ReadOnlySpan<int> indices, int pos,
            ArrayIndexSet jumpTargets, ArrayIndexSet inlineFooterTargets, X86BlockShape shape)
        {
            for (int j = pos + 1; Vu0RunContinues(cache, indices, j, jumpTargets, inlineFooterTargets, shape); j++)
            {
                ref R5900.ICacheEntry op = ref cache[indices[j]];
                if (op.Index == -2 && MacroSupportsFlagStateCache(op.MacroIndex))
                    return true;
            }
            return false;
        }

        private static bool ClearsFpuFlagsOU(int opIndex) => opIndex is
            R5900.OpIndexes.ASM_ABS_S or R5900.OpIndexes.ASM_NEG_S or R5900.OpIndexes.ASM_MAX_S or R5900.OpIndexes.ASM_MIN_S or
            R5900.OpIndexes.ASM_ADD_S or R5900.OpIndexes.ASM_SUB_S or R5900.OpIndexes.ASM_MUL_S or
            R5900.OpIndexes.ASM_ADDA_S or R5900.OpIndexes.ASM_SUBA_S or R5900.OpIndexes.ASM_MULA_S or
            R5900.OpIndexes.ASM_MADD_S or R5900.OpIndexes.ASM_MSUB_S or R5900.OpIndexes.ASM_MADDA_S or R5900.OpIndexes.ASM_MSUBA_S;

        // Does a later instruction clear O and U as the one at indices[pos] does, with only
        // register instructions between that neither read FCR31 out nor can raise an exception?
        private static bool FpuFlagsDeadAhead(DecodedOps cache, ReadOnlySpan<int> indices, int pos,
            ArrayIndexSet jumpTargets, ArrayIndexSet inlineFooterTargets, X86BlockShape shape)
        {
            if (!ClearsFpuFlagsOU(cache[indices[pos]].Index))
                return false;
            for (int j = pos + 1; Vu0RunContinues(cache, indices, j, jumpTargets, inlineFooterTargets, shape); j++)
            {
                int op = cache[indices[j]].Index;
                if (ClearsFpuFlagsOU(op))
                    return true;
                if (op == -2 || IsTrappingAdd(op) || op == R5900.OpIndexes.ASM_CFC1 || op == R5900.OpIndexes.ASM_CTC1)
                    return false;
            }
            return false;
        }

        // Is indices[j] reached only straight from indices[j - 1], and one of the instructions a
        // liveness walk over VU0's macro state steps over: FMAC macros, flag-neutral macros,
        // register-only EE ops?
        private static bool Vu0RunContinues(DecodedOps cache, ReadOnlySpan<int> indices, int j,
            ArrayIndexSet jumpTargets, ArrayIndexSet inlineFooterTargets, X86BlockShape shape)
        {
            if (j >= indices.Length)
                return false;
            int idx = indices[j];
            if (idx != indices[j - 1] + 1 || (uint)idx >= (uint)cache.Count ||
                jumpTargets.Contains(idx) || inlineFooterTargets.Contains(idx))
                return false;
            if (shape != null && (shape.IsElidedAlwaysTakenBranch(idx) || shape.IsInlineBranch(idx) ||
                shape.IsInlineReturnDelay(idx) || shape.IsInlineReturnJump(idx) || shape.IsRegisterJumpDelayExit(idx)))
                return false;
            if (!cache.IsCached(idx) || cache.HasBreakpoint(idx))
                return false;
            ref R5900.ICacheEntry op = ref cache[idx];
            return op.Index == -2
                ? MacroSupportsFlagStateCache(op.MacroIndex) || MacroIsFlagNeutral(op.MacroIndex)
                : IsVu0NeutralOp(op.Index);
        }

        // Is every lane the macro at indices[pos] writes to ACC overwritten before anything reads
        // it from memory? The macro right after it may read them (it takes them from XMM0) but
        // no other lane; past that, no read of a lane still standing.
        private static bool Vu0AccDeadAhead(DecodedOps cache, ReadOnlySpan<int> indices, int pos,
            ArrayIndexSet jumpTargets, ArrayIndexSet inlineFooterTargets, X86BlockShape shape)
        {
            static bool WritesAcc(ref R5900.ICacheEntry op, out int lanes)
            {
                int flags = (uint)op.MacroIndex < (uint)MacroCompileFlags.Length ? MacroCompileFlags[op.MacroIndex] : 0;
                lanes = (flags & MacroFlagMaskedXYZ) != 0 ? 0xE : op.MacroDest & 0xF;
                return (flags & MacroFlagWritesAcc) != 0;
            }
            if (cache[indices[pos]].Index != -2 || !WritesAcc(ref cache[indices[pos]], out int written) || written == 0)
                return false;
            int standing = written;
            for (int j = pos + 1; Vu0RunContinues(cache, indices, j, jumpTargets, inlineFooterTargets, shape); j++)
            {
                ref R5900.ICacheEntry op = ref cache[indices[j]];
                if (op.Index != -2)
                    continue;
                // A macro computes on the lanes it writes: those are the lanes of ACC it reads.
                bool writes = WritesAcc(ref op, out int lanes);
                if (Vu0ArithmeticReadsAcc(op.MacroIndex) &&
                    (j == pos + 1 ? (lanes & ~written) != 0 : (lanes & standing) != 0))
                    return false;
                if (writes && (standing &= ~lanes) == 0)
                    return true;
            }
            return false;
        }

        // The VF registers COP2 macros read ahead of pos, through the unbroken run of macros
        // and VU0-neutral ops that follows it (no label, no other instruction), before a macro
        // writes them. A macro's fs and ft fields are taken as reads (an over-estimate only
        // costs a register copy). Decides which clamped operands keep an XMM slot.
        private static uint Vu0VfReadsAhead(DecodedOps cache, ReadOnlySpan<int> indices, int pos,
            ArrayIndexSet jumpTargets, ArrayIndexSet inlineFooterTargets, int[] nextRead)
        {
            uint reads = 0, written = 0;
            for (int j = pos + 1; j < indices.Length && j <= pos + 32; j++)
            {
                int idx = indices[j];
                if (idx != indices[j - 1] + 1 || (uint)idx >= (uint)cache.Count ||
                    jumpTargets.Contains(idx) || inlineFooterTargets.Contains(idx))
                    break;
                ref R5900.ICacheEntry op = ref cache[idx];
                if (!cache.IsCached(idx))
                    break;
                if (op.Index == -2)
                {
                    uint w = op.u32;
                    uint operands = (1u << (int)((w >> 11) & 31u)) | (1u << (int)((w >> 16) & 31u));
                    uint fresh = operands & ~written & ~reads;
                    while (fresh != 0)
                    {
                        nextRead[System.Numerics.BitOperations.TrailingZeroCount(fresh)] = j - pos;
                        fresh &= fresh - 1;
                    }
                    reads |= operands & ~written;
                    written |= PX86.PS2Emulator.VU.VU0.VU0.MacroVfWriteMask(op.MacroIndex, w);
                    continue;
                }
                if (!IsVu0NeutralOp(op.Index))
                    break;
            }
            return reads & ~1u;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool NextLinearInstructionSupportsFlagStateCache(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index, int hardEnd, X86InstructionSet set)
        {
            int next = index + 1;
            if (next > hardEnd || (uint)next >= (uint)cache.Count)
                return false;
            if (!cache.IsCached(next) && !EnsureDecoded(ee, cache, next))
                return false;
            ref R5900.ICacheEntry op = ref cache[next];
            return CanRetainDecoded(set, ref op) && op.Index == -2 && MacroSupportsFlagStateCache(op.MacroIndex);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static bool MacroSupportsFlagStateCache(int macroIndex)
        {
            return (uint)macroIndex < (uint)MacroCompileFlags.Length &&
                   (MacroCompileFlags[macroIndex] & MacroFlagSupportsFlagCache) != 0;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool MacroUsesNonvolatileXmm(int macroIndex)
        {
            // Preserve the prior conservative default: unknown macros retain the
            // nonvolatile XMM save/restore path.
            return (uint)macroIndex >= (uint)MacroCompileFlags.Length ||
                   (MacroCompileFlags[macroIndex] & MacroFlagVolatileXmmOnly) == 0;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ForceChainVu0FlagPlan(X64RegPlan p)
        {
            if (p.CompileMode != X86CompileMode.Chain)
                return;
            p.UseVu0FlagStateCache = false;
            p.Vu0FlagStateCacheRunMode = false;
            p.Vu0FlagStateCacheActive = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EmitChainInstructionBases(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // RBX permanently addresses the complete unified EE register backing.
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void MarkFpuRegisterPlanUsage(int opIndex, X64RegPlan p)
        {
            if ((uint)opIndex >= (uint)OpcodeMetadata.Length)
                return;

            byte flags = (byte)(OpcodeMetadata[opIndex] >> OpcodeMetaPlanShift);
            if ((flags & PlanUseFPr) != 0) p.UseFPrBase = true;
            if ((flags & PlanUseFCr) != 0) p.UseFCrBase = true;
            if ((flags & PlanUseFAcc) != 0) p.UseFAccBase = true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsPackedEeInstruction(int opIndex)
        {
            return (uint)opIndex < (uint)OpcodeMetadata.Length &&
                   (OpcodeMetadata[opIndex] & OpcodeFlagPacked) != 0;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void MarkRegisterPlanUsage(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (op.Index == -2)
            {
                p.UseVu0Base = true;
                if (MacroUsesNonvolatileXmm(op.MacroIndex))
                    p.UseVu0NonvolatileXmm = true;
                return;
            }

            if (IsTlbMemoryOp(op.Index))
            {
                p.UseTlbMapPointer = true;
                p.UseTlbMapBase = true;
            }

            // Ordinary EE packed/PSet emitters also use XMM6-XMM15 as scratch.
            // These registers are nonvolatile under the Windows x64 ABI, so blocks
            // containing any PSet instruction must preserve the same full XMM set.
            if (IsPackedEeInstruction(op.Index))
                p.UseVu0NonvolatileXmm = true;

            MarkFpuRegisterPlanUsage(op.Index, p);

            if ((uint)op.Index < (uint)OpcodeMetadata.Length)
            {
                byte flags = (byte)(OpcodeMetadata[op.Index] >> OpcodeMetaPlanShift);
                if ((flags & PlanUseCPr) != 0) p.UseCPrBase = true;
                if ((flags & PlanUseHIloSA) != 0) p.UseHIloSABase = true;
                if ((flags & PlanUseHIloSA1) != 0) p.UseHIloSA1Base = true;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void AdvanceKnownGprConstantState(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (!p.EnableKnownGprConstants)
                return;

            int opIndex = op.Index;
            if ((uint)opIndex < (uint)KnownGprConstantHandlers.Length)
            {
                KnownGprConstantHandler handler = KnownGprConstantHandlers[opIndex];
                if (handler != null)
                {
                    handler(ref op, p);
                    return;
                }
            }

            uint writes = GetPotentialGprWriteMask(ref op);
            while (writes != 0)
            {
                int reg = System.Numerics.BitOperations.TrailingZeroCount(writes);
                p.KillKnownGprValue(reg);
                writes &= writes - 1;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownLui(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            int rt = op.Rt & 31;
            if (rt != 0)
                p.SetKnownGprValue(rt, unchecked((ulong)(long)(int)(op.Imm << 16)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownAdd32Immediate(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            int rt = op.Rt & 31;
            if (rt == 0) return;
            if (p.TryGetKnownGprValue(op.Rs, out ulong value))
                p.SetKnownGprValue(rt, unchecked((ulong)(long)(int)((uint)value + (uint)op.Imm)));
            else
                p.KillKnownGprValue(rt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownAdd64Immediate(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            int rt = op.Rt & 31;
            if (rt == 0) return;
            if (p.TryGetKnownGprValue(op.Rs, out ulong value))
                p.SetKnownGprValue(rt, unchecked(value + (ulong)(long)op.Imm));
            else
                p.KillKnownGprValue(rt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownOrImmediate(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            int rt = op.Rt & 31;
            if (rt == 0) return;
            if (p.TryGetKnownGprValue(op.Rs, out ulong value))
                p.SetKnownGprValue(rt, value | (ushort)op.uImm);
            else
                p.KillKnownGprValue(rt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownAndImmediate(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            int rt = op.Rt & 31;
            if (rt == 0) return;
            if (p.TryGetKnownGprValue(op.Rs, out ulong value))
                p.SetKnownGprValue(rt, value & (ushort)op.uImm);
            else
                p.KillKnownGprValue(rt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownXorImmediate(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            int rt = op.Rt & 31;
            if (rt == 0) return;
            if (p.TryGetKnownGprValue(op.Rs, out ulong value))
                p.SetKnownGprValue(rt, value ^ (ushort)op.uImm);
            else
                p.KillKnownGprValue(rt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool TryGetKnownBinaryOperands(ref R5900.ICacheEntry op, X64RegPlan p, out int rd, out ulong left, out ulong right)
        {
            rd = op.Rd & 31;
            left = 0;
            right = 0;

            if (rd == 0)
                return false;

            if (!p.TryGetKnownGprValue(op.Rs, out left) ||
                !p.TryGetKnownGprValue(op.Rt, out right))
            {
                p.KillKnownGprValue(rd);
                return false;
            }

            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownAdd32Registers(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (TryGetKnownBinaryOperands(ref op, p, out int rd, out ulong left, out ulong right))
                p.SetKnownGprValue(rd, unchecked((ulong)(long)(int)((uint)left + (uint)right)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownAdd64Registers(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (TryGetKnownBinaryOperands(ref op, p, out int rd, out ulong left, out ulong right))
                p.SetKnownGprValue(rd, unchecked(left + right));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownSubtract32Registers(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (TryGetKnownBinaryOperands(ref op, p, out int rd, out ulong left, out ulong right))
                p.SetKnownGprValue(rd, unchecked((ulong)(long)(int)((uint)left - (uint)right)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownSubtract64Registers(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (TryGetKnownBinaryOperands(ref op, p, out int rd, out ulong left, out ulong right))
                p.SetKnownGprValue(rd, unchecked(left - right));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownOrRegisters(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (TryGetKnownBinaryOperands(ref op, p, out int rd, out ulong left, out ulong right))
                p.SetKnownGprValue(rd, left | right);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownAndRegisters(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (TryGetKnownBinaryOperands(ref op, p, out int rd, out ulong left, out ulong right))
                p.SetKnownGprValue(rd, left & right);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void KnownXorRegisters(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            if (TryGetKnownBinaryOperands(ref op, p, out int rd, out ulong left, out ulong right))
                p.SetKnownGprValue(rd, left ^ right);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void InvalidateResolvedMemoryBasesAfterWrite(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Self-relative immediate adjustment is still the same address lineage. Keep
            // the resolved MapEntry* alive; the backing/vBase remain authoritative for
            // that pointer walk. This is critical for SP frame adjustments and
            // pointer-walking memory loops.
            if ((op.Index == R5900.OpIndexes.ASM_ADDI ||
                 op.Index == R5900.OpIndexes.ASM_ADDIU ||
                 op.Index == R5900.OpIndexes.ASM_DADDI ||
                 op.Index == R5900.OpIndexes.ASM_DADDIU) &&
                op.Rt != 0 && op.Rt == op.Rs)
                return;

            uint writes = GetPotentialGprWriteMask(ref op) & p.MemoryResolveCacheMask;
            if (writes == 0)
                return;

            // A replacement of the architectural base value ends the resolved lineage.
            // Clear both compile-time reuse knowledge and the runtime MapEntry* slot so
            // whichever CFG path executes the write must resolve that base again.
            p.KillMemoryBaseCompileReuse(writes);
            while (writes != 0)
            {
                int reg = System.Numerics.BitOperations.TrailingZeroCount(writes);
                X86BlockEmitter.ClearResolvedMemoryBase(x, reg);
                writes &= writes - 1;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void InvalidateResolvedMemoryLinkRegister(X64Emitter x, X64RegPlan p, int reg)
        {
            if (reg == 0)
                return;
            uint bit = 1u << (reg & 31);
            if ((p.MemoryResolveCacheMask & bit) == 0)
                return;
            p.KillMemoryBaseCompileReuse(bit);
            X86BlockEmitter.ClearResolvedMemoryBase(x, reg);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void AdvanceDirectMemoryReuseState(ref R5900.ICacheEntry op, X64RegPlan p)
        {
            uint active = p.DirectMemoryReuseMask;
            if (active == 0)
                return;

            // A self immediate add/sub is a pointer walk, not a new address lineage.
            // The already-resolved MapEntry* remains reusable exactly as requested.
            if ((op.Index == R5900.OpIndexes.ASM_ADDI ||
                 op.Index == R5900.OpIndexes.ASM_ADDIU ||
                 op.Index == R5900.OpIndexes.ASM_DADDI ||
                 op.Index == R5900.OpIndexes.ASM_DADDIU) &&
                op.Rt != 0 && op.Rt == op.Rs)
                return;

            uint writes = GetPotentialGprWriteMask(ref op);
            p.DirectMemorySeedMask &= ~(writes & active);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static uint GetPotentialGprWriteMask(ref R5900.ICacheEntry op)
        {
            // Memory destinations are explicit in the decode metadata. Stores/COP1
            // memory do not replace a GPR; integer loads replace Rt.
            if (IsTlbMemoryOp(op.Index))
            {
                if (IsGprLoadMemoryOp(op.Index) && op.Rt != 0)
                    return 1u << (op.Rt & 31);
                return 0;
            }

            // VU macro transfers are the only macro-class instructions here that write
            // an EE GPR. Everything else in the macro set leaves EE GPRs untouched.
            if (op.Index == -2)
            {
                if ((op.MacroIndex == MacroOpIndexes.ASM_MACRO_QMFC2 ||
                     op.MacroIndex == MacroOpIndexes.ASM_MACRO_CFC2) && op.Rt != 0)
                    return 1u << (op.Rt & 31);
                return 0;
            }

            // Architectural link writes are implicit.
            if (op.Index == R5900.OpIndexes.ASM_JAL || IsLinkBranch(ref op))
                return 1u << 31;
            if (op.Index == R5900.OpIndexes.ASM_JALR)
                return op.Rd == 0 ? 0u : 1u << (op.Rd & 31);

            // COP moves that read a coprocessor write Rt. The corresponding MTC/CTC
            // directions only consume Rt and must not kill a resolved base.
            if (op.Index == R5900.OpIndexes.ASM_MFC0 ||
                op.Index == R5900.OpIndexes.ASM_MFC1 ||
                op.Index == R5900.OpIndexes.ASM_CFC1)
                return op.Rt == 0 ? 0u : 1u << (op.Rt & 31);

            uint primary = op.u32 >> 26;
            switch (primary)
            {
                // SPECIAL and MMI integer producers use Rd. Some members of these
                // groups only update HI/LO/SA; their decoded Rd is normally zero, and
                // conservatively clearing a nonzero Rd only loses reuse, never safety.
                case 0x00:
                case 0x1C:
                    return op.Rd == 0 ? 0u : 1u << (op.Rd & 31);

                // Immediate integer producers write Rt.
                case 0x08: // ADDI
                case 0x09: // ADDIU
                case 0x0A: // SLTI
                case 0x0B: // SLTIU
                case 0x0C: // ANDI
                case 0x0D: // ORI
                case 0x0E: // XORI
                case 0x0F: // LUI
                case 0x18: // DADDI
                case 0x19: // DADDIU
                    return op.Rt == 0 ? 0u : 1u << (op.Rt & 31);

                // J, ordinary branches, branch-likely forms and coprocessor command
                // groups do not replace a GPR here. Link forms were handled above.
                case 0x01:
                case 0x02:
                case 0x04:
                case 0x05:
                case 0x06:
                case 0x07:
                case 0x10:
                case 0x11:
                case 0x12:
                case 0x14:
                case 0x15:
                case 0x16:
                case 0x17:
                    return 0;
            }

            // Unknown/nonstandard opcode shape: be conservative. Extra clears only cost
            // an optimization opportunity; retaining a stale MapEntry* would be wrong.
            uint mask = 0;
            if (op.Rt != 0) mask |= 1u << (op.Rt & 31);
            if (op.Rd != 0) mask |= 1u << (op.Rd & 31);
            return mask;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsGprLoadMemoryOp(int opIndex)
        {
            return (uint)opIndex < (uint)OpcodeMetadata.Length &&
                   (OpcodeMetadata[opIndex] & OpcodeFlagGprLoad) != 0;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static bool IsTlbMemoryOp(int opIndex)
        {
            return (uint)opIndex < (uint)OpcodeMetadata.Length &&
                   (OpcodeMetadata[opIndex] & OpcodeFlagTlbMemory) != 0;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void TraceRecordIndex(IntTraceBuffer traceEvents, int index)
        {
            if (traceEvents == null)
                return;

            traceEvents.Add(index);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool CanRetainDecoded(X86InstructionSet instructionSet, ref R5900.ICacheEntry op)
        {
            if (_ops.HasBreakpoint(op.iIndex))
                return false;

            if (op.Index == -2)
                return op.MacroIndex >= 0;

            return op.Index >= 0 && CanJit(op.Index);
        }

        // Builds a native x86 body from an ordered retained-index list.
        // This intentionally mirrors BlockJIT's scanner shape: retained code does not have
        // to be physically contiguous.  Dead fallthrough gaps containing J/JAL/JR/JALR or
        // non-native memory ops must not poison a legal queued forward branch target.
        // R5900.ICacheEntry is compile-time truth only. Generated x86 never reads R5900.ICacheEntry.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static X86BuildResult Build(DecodedOps cache, X86BlockShape shape, int normalReturnValue, int excArithmeticOverflow, X64RegPlan? plan = null, X86InstructionSet? instructionSet = null)
        {
            return Build(cache, shape != null ? shape.OrderedIndices.AsSpan() : ReadOnlySpan<int>.Empty, shape, normalReturnValue, excArithmeticOverflow, plan, instructionSet);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static X86BuildResult Build(DecodedOps cache, int[] indices, int normalReturnValue, int excArithmeticOverflow, X64RegPlan? plan = null, X86InstructionSet? instructionSet = null)
        {
            return Build(cache, indices, null, normalReturnValue, excArithmeticOverflow, plan, instructionSet);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static X86BuildResult Build(DecodedOps cache, ReadOnlySpan<int> indices, X86BlockShape shape, int normalReturnValue, int excArithmeticOverflow, X64RegPlan? plan = null, X86InstructionSet? instructionSet = null)
        {
            X64RegPlan p = plan ?? X64RegPlan.Default();
            X64Emitter x = AcquireCompileEmitter();
            X86InstructionSet set = instructionSet ?? X86InstructionDispatch.ActiveInstructionSet;

            X86BuildResult result = new X86BuildResult
            {
                NativeComplete = true,
                TerminalBounceIndex = -1
            };

            if (indices.Length == 0)
            {
                result.NativeComplete = false;
                return result;
            }

            int startIndex = indices[0];
            int minIndex = indices[0];
            int maxIndex = indices[0];
            for (int i = 1; i < indices.Length; i++)
            {
                if (indices[i] < minIndex) minIndex = indices[i];
                if (indices[i] > maxIndex) maxIndex = indices[i];
            }
            CompileWorkspace workspace = AcquireCompileWorkspace(minIndex, maxIndex);
            ArrayIndexMap labels = workspace.Labels;
            ArrayIndexSet retained = workspace.Retained;
            for (int i = 0; i < indices.Length; i++)
                retained.Add(indices[i]);

            // Every scanner-approved direct JAL target is emitted once as a native
            // footer entry. All JAL sites call that label instead of duplicating or
            // jumping through the guest body.
            ArrayIndexSet inlineFooterTargets = workspace.InlineFooterTargets;

            // Instructions an in-block up-branch may jump between: ones the scanner reached
            // only at inline depth 0. An inlined JAL body runs under its CALL's return
            // address (RSP = frame base - 16) and leaves through ADD RSP,8 / RET, so a jump
            // between the caller and a body skips that CALL or that RET: the body's RET then
            // pops a frame slot (RET into the stack). Scanner
            // index events carry their depth in bits 24-30; skip/stop markers are negative.
            ArrayIndexSet flatIndices = workspace.FlatIndices;
            if (shape != null && p.CompileMode == X86CompileMode.Chain)
            {
                ArrayIndexSet inlinedIndices = workspace.InlinedIndices;
                ReadOnlySpan<int> depthEvents = shape.InlineDepthEvents.AsSpan();
                for (int i = 0; i < depthEvents.Length; i++)
                {
                    int ev = depthEvents[i];
                    if (ev >= 0 && ((ev >> 24) & 0x7F) != 0)
                        inlinedIndices.Add(ev & 0x00FFFFFF);
                }
                for (int i = 0; i < depthEvents.Length; i++)
                {
                    int ev = depthEvents[i];
                    if (ev >= 0 && ((ev >> 24) & 0x7F) == 0 && !inlinedIndices.Contains(ev & 0x00FFFFFF))
                        flatIndices.Add(ev & 0x00FFFFFF);
                }
            }

            if (shape != null)
            {
                for (int i = 0; i + 1 < indices.Length; i++)
                {
                    int idx = indices[i];
                    // Every inlined JAL target is entered by CALL and left by RET, so the
                    // hardware pairs them and arbitrary nesting is correct by construction.
                    // Both exit kinds stay legal from inside a body: a returning JR RA RETs,
                    // and a terminal JR leaves through the shared epilogue, which restores
                    // RSP from the frame base and so unwinds any nesting depth.
                    // A JAL back to the caller's own code in this block is a loop, not a call. One to
                    // the delay slot of a routine's return would leave with that return.
                    if (shape.IsElidedAlwaysTakenBranch(idx) && cache[idx].Index == R5900.OpIndexes.ASM_JAL &&
                        shape.TryGetForcedNext(idx + 1, out int footerTarget) &&
                        !(p.CompileMode == X86CompileMode.Chain && (flatIndices.Contains(footerTarget) || shape.IsInlineReturnDelay(footerTarget))))
                        inlineFooterTargets.Add(footerTarget);
                }
            }

            // Delay slots consumed by paired control emission never receive labels.
            // Edges that point at them must be terminal, not in-block patches;
            // otherwise patch resolution fails and the whole block bounces to the
            // interpreter, violating "branches targeting non-retained ops become
            // terminal branches".
            ArrayIndexSet consumedDelays = workspace.ConsumedDelays;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                // What runs in the slot of an inlined return leaves with it: no edge may land there.
                if (shape != null && p.CompileMode == X86CompileMode.Chain && shape.IsInlineReturnDelay(idx))
                    consumedDelays.Add(idx);
                if ((uint)idx >= (uint)cache.Count || i + 1 >= indices.Length || indices[i + 1] != idx + 1)
                    continue;

                bool pairedControl =
                    shape != null &&
                    (shape.IsElidedAlwaysTakenBranch(idx) ||
                     shape.IsInlineBranch(idx) ||
                     (IsRegisterJump(ref cache[idx]) && shape.IsRegisterJumpDelayExit(idx + 1)));

                if (pairedControl)
                    consumedDelays.Add(idx + 1);
            }

            BranchPatchBuffer patches = workspace.BranchPatches;


            // Labels an in-block jump/call edge can land on. The fallthrough path flushes
            // its pending COUNT cycles before every such label (and before every non-NOP),
            // so a NOP run is only split where something can actually enter it.
            ArrayIndexSet jumpTargets = workspace.JumpTargets;
            // The same labels without those only a conditional branch's own not-taken side
            // reaches (the instruction after its delay slot).
            ArrayIndexSet joinTargets = workspace.JoinTargets;
            if (shape != null)
            {
                for (int i = 0; i < indices.Length; i++)
                {
                    int idx = indices[i];
                    if ((uint)idx >= (uint)cache.Count)
                        continue;
                    if (shape.TryGetForcedNext(idx, out int continuationTarget))
                    {
                        jumpTargets.Add(continuationTarget);
                        joinTargets.Add(continuationTarget);
                    }
                    // In-block up-branch edges land here (EmitUpBranchInBlock).
                    if (p.CompileMode == X86CompileMode.Chain && IsConditionalBranch(ref cache[idx]) &&
                        cache[idx].bTarget <= idx && retained.Contains(cache[idx].bTarget) &&
                        flatIndices.Contains(idx) && flatIndices.Contains(cache[idx].bTarget))
                    {
                        jumpTargets.Add(cache[idx].bTarget);
                        joinTargets.Add(cache[idx].bTarget);
                    }
                    bool control = shape.IsInlineBranch(idx) || shape.IsElidedAlwaysTakenBranch(idx) ||
                                   shape.IsRegisterJumpDelayExit(idx + 1) || shape.IsInlineReturnJump(idx);
                    if (!control)
                        continue;
                    jumpTargets.Add(idx + 2);
                    jumpTargets.Add(cache[idx].bTarget);
                    jumpTargets.Add(cache[idx].iTarget);
                    if (!shape.IsInlineBranch(idx) || !IsConditionalBranch(ref cache[idx]))
                        joinTargets.Add(idx + 2);
                    joinTargets.Add(cache[idx].bTarget);
                    joinTargets.Add(cache[idx].iTarget);
                    if (shape.TryGetForcedNext(idx + 1, out int forcedNextTarget))
                    {
                        jumpTargets.Add(forcedNextTarget);
                        joinTargets.Add(forcedNextTarget);
                    }
                }
                if (shape.IsVerticalBranchBlock)
                {
                    jumpTargets.Add(shape.VerticalTargetIndex);
                    joinTargets.Add(shape.VerticalTargetIndex);
                }
                for (int i = 0; i < indices.Length; i++)
                    if (inlineFooterTargets.Contains(indices[i]))
                    {
                        jumpTargets.Add(indices[i]);
                        joinTargets.Add(indices[i]);
                    }
            }

            if (p.CompileMode == X86CompileMode.Chain)
            {
                // Chain mode has one permanent ABI owned by RunX86Chain. A block may
                // discover local memory scratch requirements, but it may not remap or
                // disable architectural base registers.
                int[] chainMemoryBaseUses = p.MemoryBaseUses;
                Array.Clear(chainMemoryBaseUses, 0, chainMemoryBaseUses.Length);
                p.MemoryStoreBaseMask = 0;
                p.MemoryReuseStraightLine = false;
                for (int n = 0; n < indices.Length; n++)
                {
                    ref R5900.ICacheEntry op = ref cache[indices[n]];
                    if (IsTlbMemoryOp(op.Index))
                    {
                        int rs = op.Rs & 31;
                        if (rs != 0)
                        {
                            chainMemoryBaseUses[rs]++;
                            if ((OpcodeMetadata[op.Index] & OpcodeFlagTlbStore) != 0)
                                p.MemoryStoreBaseMask |= 1u << rs;
                        }
                    }
                }
                SelectMemoryBaseReuse(p, chainMemoryBaseUses);
                p.MemoryBaseReuseCompileSeenMask = 0;
                p.DirectMemoryReuseMask = 0;
                p.DirectMemorySeedMask = 0;
                p.EnableKnownGprConstants = false;
                p.KnownGprMask = 1u;
                p.UseTlbMapBase = false;
                p.UseTlbMapPointer = true;
                ApplyMemoryBaseReusePolicy(p);
            }
            else
            {
                ConfigureRegisterPlanUsage(cache, indices, p);
            }
            if (p.UseVu0Base && NativeVu0Registers == 0)
            {
                BuildNativeVu0Pointers(_ee);
                if (NativeVu0Registers == 0)
                {
                    result.TerminalBounceIndex = startIndex;
                    return result;
                }
            }
            X86BlockEmitter.EmitInitBlock(x, p, _ee.x86CtxPtr, _ee.JitICache, startIndex, _ee.tlbMapTablePtr);

            // Emit this block's compile-time final index directly into
            // RuntimeState.nextPCindex before any guest path executes. This preserves
            // the exit default without storing a duplicate blockEnd in ICache.
            // Explicit control-flow exits still overwrite nextPCindex as needed.
            X86BlockEmitter.EmitDefaultNextPcIndex(x, p, maxIndex);

            int pendingNopCycles = 0;
            bool previousPlain = false;
            bool alignCarried = false;
            bool branchPassed = false;
            // For memory runs (MemoryRuns.Begin), about the instruction k on from the one at runAt.
            int runAt = 0;
            int[] order = indices.ToArray();
            bool FollowsRun(int k)
            {
                int at = runAt + k - order[runAt];
                return at < order.Length && order[at] == k && !jumpTargets.Contains(k) && !inlineFooterTargets.Contains(k);
            }
            Func<int, bool> runInterrupted = k => !FollowsRun(k) ||
                (shape != null && (shape.IsInlineReturnDelay(k) || shape.IsElidedAlwaysTakenBranch(k) || shape.IsInlineBranch(k) ||
                                   (shape.IsVerticalBranchBlock && k == shape.VerticalBranchIndex)));
            Func<int, bool> runJoined = k => !FollowsRun(k);
            for (int i = 0; i < indices.Length; i++)
            {
                int cacheIndex = indices[i];
                // A macro whose gate will not run joins the COUNT batch too. Decided here with
                // the state TryEmit will see: an entry label or a non-plain predecessor clears
                // the idle knowledge below, so those keep the gate (and the flush).
                bool countDeferrable = (uint)cacheIndex < (uint)cache.Count &&
                    (IsCountDeferrable(cache[cacheIndex].Index) ||
                     (previousPlain && !jumpTargets.Contains(cacheIndex) && !inlineFooterTargets.Contains(cacheIndex) &&
                      set.MacroCountFree(p, ref cache[cacheIndex], cacheIndex)) ||
                     MemoryRuns.Contains(p, cacheIndex));
                if (!countDeferrable || jumpTargets.Contains(cacheIndex) ||
                    (shape != null && shape.IsInlineReturnDelay(cacheIndex)))
                    FlushNopCycles(x, p, ref pendingNopCycles);
                // Collected sticky bits are settled before anything but the macro they were carried
                // to (safety net: the builder only carries them to that macro).
                if (p.Vu0StickyLanes != 0 &&
                    ((uint)cacheIndex >= (uint)cache.Count || cache[cacheIndex].Index != -2 || !previousPlain ||
                     i == 0 || indices[i - 1] + 1 != cacheIndex || jumpTargets.Contains(cacheIndex) ||
                     inlineFooterTargets.Contains(cacheIndex)))
                    MacroArithmetic.FlushSticky(x, p);
                labels[cacheIndex] = x.Position;
                // Another path can enter here: nothing proven about VU0 survives the merge.
                if (jumpTargets.Contains(cacheIndex) || inlineFooterTargets.Contains(cacheIndex))
                {
                    p.Vu0KnownIdle = false;
                    p.Vu0ClampProducer = -1;
                    p.Vu0SmartNoteProducer = -1;
                    p.Vu0ClampSlotProducer = -1;
                    p.Vu0Xmm0Producer = -1;
                    p.GprCacheProducer = -1;
                    p.FpuNormalizedProducer = -1;
                    p.FpuOperandCacheProducer = -1;
                }
                // Compile-time knowledge carried from instruction to instruction is valid only
                // when the previous loop pass emitted a plain instruction: branch, jump, return
                // and terminal handlers emit code (calls into inlined bodies, delay-slot copies
                // on two paths) that the next instruction does not simply follow.
                if (!previousPlain)
                {
                    p.Vu0KnownIdle = false;
                    p.Vu0ClampProducer = -1;
                    p.Vu0SmartNoteProducer = -1;
                    p.Vu0ClampSlotProducer = -1;
                    p.Vu0Xmm0Producer = -1;
                    p.GprCacheProducer = -1;
                    p.FpuNormalizedProducer = -1;
                    p.FpuOperandCacheProducer = -1;
                    // Past a branch only its own not-taken side leads here.
                    if (p.GprCarryIndex == cacheIndex && branchPassed && !joinTargets.Contains(cacheIndex))
                    {
                        p.GprCacheGuest[0] = p.GprCarry0;
                        p.GprCacheGuest[1] = p.GprCarry1;
                        p.GprCacheProducer = cacheIndex - 1;
                    }
                }
                p.GprCarryIndex = -1;
                branchPassed = false;
                if ((!previousPlain && !alignCarried) || joinTargets.Contains(cacheIndex))
                    p.AlignProducer = -1;
                alignCarried = false;
                p.AlignSnapshotIndex = -1;
                previousPlain = false;

                if (inlineFooterTargets.Contains(cacheIndex))
                {
                    // Only a CALL may reach the POP below. When the physically preceding
                    // retained instruction is contiguous, host code can also fall through
                    // into this label, which would pop the block's own frame. Close the
                    // preceding path first; if it already exited, this is dead code.
                    if (i > 0 && indices[i - 1] == cacheIndex - 1)
                    {
                        X86BlockEmitter.EmitNormalBlockExitBlock(x, p, indices[i - 1], normalReturnValue);
                        labels[cacheIndex] = x.Position;
                    }

                    // The CALL's return address stays on the native stack, exactly as for
                    // the shared memory footers. Locals are frame-base relative so the
                    // eight-byte shift is harmless; this only restores 16-byte call-site
                    // alignment for helper calls emitted inside the body. Nesting is the
                    // hardware's own CALL/RET pairing and needs no bookkeeping.
                    x.SubRspImm8(8);
                }

                if ((uint)cacheIndex >= (uint)cache.Count)
                {
                    result.NativeComplete = false;
                    result.TerminalBounceIndex = cacheIndex;
                    break;
                }

                if (IsNativeBranch(ref cache[cacheIndex]) || IsRegisterJump(ref cache[cacheIndex]))
                    AddressAlignment.Snapshot(p, ref cache[cacheIndex], cacheIndex);

                if (shape != null && shape.IsElidedAlwaysTakenBranch(cacheIndex))
                {
                    if (i + 1 >= indices.Length || indices[i + 1] != cacheIndex + 1 ||
                        !EmitElidedAlwaysTakenControl(x, p, set, cache, indices, retained, consumedDelays, inlineFooterTargets, flatIndices, startIndex, i, shape, patches))
                    {
                        result.NativeComplete = false;
                        result.TerminalBounceIndex = cacheIndex;
                        break;
                    }

                    result.NativeOpCount += 2;
                    i++;
                    continue;
                }

                if (shape != null && indices.Length == 1 && shape.IsInlineBranch(cacheIndex))
                {
                    EmitBranchWithJumpInSlot(x, p, cache, cacheIndex);
                    result.NativeOpCount += 2;
                    continue;
                }

                if (shape != null && shape.IsInlineBranch(cacheIndex))
                {
                    if (i + 1 >= indices.Length || indices[i + 1] != cacheIndex + 1 ||
                        !EmitNativeBranch(x, p, set, cache, indices, retained, consumedDelays, inlineFooterTargets, flatIndices, startIndex, i, shape, patches,
                            fallthroughFollows: i + 2 < indices.Length && indices[i + 2] == cacheIndex + 2 &&
                                                !inlineFooterTargets.Contains(cacheIndex + 2)))
                    {
                        result.NativeComplete = false;
                        result.TerminalBounceIndex = cacheIndex;
                        break;
                    }

                    // A forward branch: its not-taken side goes on with what was proven before it
                    // (a loop's back edge may have run the loop's counter down in one step).
                    if (IsConditionalBranch(ref cache[cacheIndex]) && cache[cacheIndex].bTarget > cacheIndex)
                    {
                        AddressAlignment.LeaveBranch(p, ref cache[cacheIndex + 1], cacheIndex);
                        alignCarried = true;
                    }
                    branchPassed = true;
                    result.NativeOpCount += 2; // branch + owned delay slot
                    i++; // delay slot was emitted by EmitNativeBranch
                    continue;
                }

                if (shape != null && IsRegisterJump(ref cache[cacheIndex]) && shape.IsRegisterJumpDelayExit(cacheIndex + 1))
                {
                    if (i + 1 >= indices.Length || indices[i + 1] != cacheIndex + 1 ||
                        !EmitNativeRegisterJump(x, p, set, cache, indices, i))
                    {
                        result.NativeComplete = false;
                        result.TerminalBounceIndex = cacheIndex;
                        break;
                    }

                    result.NativeOpCount += 2;
                    i++;
                    continue;
                }

                if (shape != null && shape.IsInlineReturnDelay(cacheIndex))
                {
                    if (!EmitInlineReturnDelay(x, p, set, cache, cacheIndex, i, shape, patches, retained, consumedDelays, startIndex))
                    {
                        result.NativeComplete = false;
                        result.TerminalBounceIndex = cacheIndex;
                        break;
                    }

                    result.NativeOpCount++;
                    continue;
                }

                if (cache[cacheIndex].Index == R5900.OpIndexes.ASM_BREAK)
                {
                    X86BlockEmitter.EmitBreakTerminalBlock(x, p, cacheIndex);
                    result.NativeOpCount++;
                    continue;
                }

                if (cache[cacheIndex].Index == R5900.OpIndexes.ASM_SYSCALL)
                {
                    X86BlockEmitter.EmitSyscallTerminalBlock(x, p, cacheIndex, 1);
                    result.NativeOpCount++;
                    continue;
                }

                if (cache[cacheIndex].Index == R5900.OpIndexes.ASM_ERET)
                {
                    X86BlockEmitter.EmitEretTerminalBlock(x, p, 1);
                    result.NativeOpCount++;
                    continue;
                }

                if (p.MemoryRun == null)
                {
                    runAt = i;
                    MemoryRuns.Begin(x, p, set, cache, cacheIndex, pendingNopCycles, runInterrupted, runJoined);
                    countDeferrable |= p.MemoryRun != null;
                }
                EmitChainInstructionBases(x, p, ref cache[cacheIndex]);
                p.CurrentInstructionIndex = cacheIndex;
                p.GprCacheWantMask = GprCacheWantAfter(cache, cacheIndex, p, joinTargets);
                p.FpuOperandCacheWantMask = FpuOperandWantAfter(cache, cacheIndex, p);
                p.PendingCountCycles = pendingNopCycles;
                p.Vu0FlagsDead = cache[cacheIndex].Index == -2 &&
                    MacroSupportsFlagStateCache(cache[cacheIndex].MacroIndex) &&
                    Vu0FlagsDeadAhead(cache, indices, i, jumpTargets, inlineFooterTargets, shape);
                p.Vu0ClampSlotWant = cache[cacheIndex].Index == -2
                    ? Vu0VfReadsAhead(cache, indices, i, jumpTargets, inlineFooterTargets, p.Vu0VfNextRead) : 0u;
                p.Vu0AccStoreDead = p.CompileMode == X86CompileMode.Chain &&
                    Vu0AccDeadAhead(cache, indices, i, jumpTargets, inlineFooterTargets, shape);
                p.FpuFlagsDead = p.CompileMode == X86CompileMode.Chain &&
                    FpuFlagsDeadAhead(cache, indices, i, jumpTargets, inlineFooterTargets, shape);
                // Sticky bits stay collected for the next macro only when that macro is the
                // very next thing this loop emits (contiguous, no label, no special shape).
                p.Vu0StickyMayCarry = cache[cacheIndex].Index == -2 && i + 1 < indices.Length &&
                    indices[i + 1] == cacheIndex + 1 && (uint)(cacheIndex + 1) < (uint)cache.Count &&
                    cache.IsCached(cacheIndex + 1) && cache[cacheIndex + 1].Index == -2 &&
                    MacroArithmetic.KeepsSticky(cache[cacheIndex + 1].MacroIndex) &&
                    !jumpTargets.Contains(cacheIndex + 1) && !inlineFooterTargets.Contains(cacheIndex + 1) &&
                    (shape == null || (!shape.IsInlineReturnDelay(cacheIndex + 1) &&
                                       !shape.IsElidedAlwaysTakenBranch(cacheIndex + 1) &&
                                       !shape.IsInlineBranch(cacheIndex + 1) &&
                                       !(shape.IsVerticalBranchBlock && cacheIndex + 1 == shape.VerticalBranchIndex)));
                bool emittedPlain = set.TryEmit(x, p, ref cache[cacheIndex]);
                p.Vu0FlagsDead = false;
                p.Vu0ClampSlotWant = 0;
                p.Vu0StickyMayCarry = false;
                p.Vu0AccStoreDead = false;
                p.FpuFlagsDead = false;
                if (!emittedPlain)
                {
                    result.NativeComplete = false;
                    result.TerminalBounceIndex = cacheIndex;
                    break;
                }

                InvalidateResolvedMemoryBasesAfterWrite(x, p, ref cache[cacheIndex]);
                AdvanceDirectMemoryReuseState(ref cache[cacheIndex], p);
                AdvanceKnownGprConstantState(ref cache[cacheIndex], p);
                MemoryRuns.End(x, p, cacheIndex);
                if (countDeferrable)
                    pendingNopCycles++;
                else
                    X86BlockEmitter.EmitRetireCount(x, p, 1);
                result.NativeOpCount++;
                previousPlain = true;

                if (shape != null &&
                    shape.IsVerticalBranchBlock &&
                    cacheIndex >= shape.VerticalTargetIndex &&
                    cacheIndex < shape.VerticalBranchIndex &&
                    cacheIndex + 1 == shape.VerticalBranchIndex)
                {
                    FlushNopCycles(x, p, ref pendingNopCycles);
                    X86BlockEmitter.EmitVerticalBlockExitBlock(x, p, cacheIndex, normalReturnValue);
                    previousPlain = false;
                    continue;
                }

                // Retained-index blocks may contain multiple legal source sections separated
                // by dead/unretained instructions.  Host machine code is still physically
                // contiguous, so a section must not fall through into the next retained
                // section unless the MIPS indices are also contiguous.  BlockJIT's IL shape
                // uses labels/returns for these path boundaries; x86 must do the same.
                // Example: branch target 8000029C retained, but 800002A0 SQ is not native;
                // the emitted 8000029C section must return with blockEnd=8000029C instead
                // of falling into another unrelated retained section such as 8000032C.
                bool gapIsElidedInlineReturn =
                    shape != null &&
                    i + 1 < indices.Length &&
                    indices[i + 1] == cacheIndex + 2 &&
                    shape.IsInlineReturnJump(cacheIndex + 1) &&
                    shape.IsInlineReturnDelay(indices[i + 1]);

                bool leavesBody = p.CompileMode == X86CompileMode.Chain && i + 1 < indices.Length &&
                    flatIndices.Contains(cacheIndex) != flatIndices.Contains(indices[i + 1]);
                if (i + 1 < indices.Length && indices[i + 1] != cacheIndex + 1 && !gapIsElidedInlineReturn || leavesBody)
                {
                    FlushNopCycles(x, p, ref pendingNopCycles);
                    X86BlockEmitter.EmitNormalBlockExitBlock(x, p, cacheIndex, normalReturnValue);
                    previousPlain &= !leavesBody;
                }
            }

            FlushNopCycles(x, p, ref pendingNopCycles);
            MacroArithmetic.FlushSticky(x, p);

            for (int i = 0; i < patches.Count; i++)
            {
                int rel = patches[i].Rel32;
                if (!labels.TryGetValue(patches[i].TargetIndex, out int label))
                {
                    result.NativeComplete = false;
                    result.TerminalBounceIndex = patches[i].TargetIndex;
                    break;
                }

                // An inline-footer label starts with the POP that balances its CALL.
                // Entering it with a JMP silently shifts RSP by 8 for the remainder of
                // the block: every [RSP+disp] local (SP fast-memory base/mask, TLB
                // pointer, footer-return slots, saved XMMs) then reads the wrong slot
                // and the epilogue restores garbage into the preserved registers.
                // Refuse the shape instead of emitting it.
                if (!patches[i].IsCall && inlineFooterTargets.Contains(patches[i].TargetIndex))
                {
                    result.NativeComplete = false;
                    result.TerminalBounceIndex = patches[i].TargetIndex;
                    break;
                }

                x.PatchRel32(rel, label);
            }

            int normalEnd = indices[indices.Length - 1];
            while (shape != null && shape.IsInlineReturnDelay(normalEnd) && shape.TryGetForcedNext(normalEnd, out int inlineReturnNext))
                normalEnd = inlineReturnNext - 1;

            if (cache[normalEnd].Index != R5900.OpIndexes.ASM_BREAK &&
                cache[normalEnd].Index != R5900.OpIndexes.ASM_SYSCALL &&
                cache[normalEnd].Index != R5900.OpIndexes.ASM_ERET)
            {
                // Normal/native fallthrough completion must refresh the executing head entry too.
                X86BlockEmitter.EmitNormalBlockExitBlock(x, p, normalEnd, normalReturnValue);
            }
            if (x.NegativeReturnPatches.Count != 0)
            {
                int negativeReturn = x.Position;
                for (int i = 0; i < x.NegativeReturnPatches.Count; i++)
                    x.PatchRel32(x.NegativeReturnPatches[i], negativeReturn);
                x.NegativeReturnPatches.Clear();

                X86BlockEmitter.EmitReturnEaxBlock(x, p);
            }

            if (p.CheckOverflow && x.OverflowPatches.Count != 0)
            {
                X86BlockEmitter.EmitOverflowExitBlock(x, p, excArithmeticOverflow);
            }

            if (p.CompileMode == X86CompileMode.Chain)
                x.BeginColdCode();
            x.EmitColdPaths();
            Instructions.EE.EmitDeferredMemoryPaths(x, p);
            X86BlockEmitter.EmitNativeInvalidationFooter(x, indices[0]);
            Instructions.EE.EmitSharedMemoryFooters(x, p);
            X86BlockEmitter.EmitSharedReturnEpilogue(x, p);
            result.CodeLength = x.Code.Count;
            result.Emitter = x;
            if (result.NativeComplete)
            {
                IndexBuffer attributionIndices = workspace.AttributionIndices;
                IndexBuffer attributionOffsets = workspace.AttributionOffsets;
                attributionIndices.SetLength(indices.Length);
                attributionOffsets.SetLength(indices.Length);
                for (int k = 0; k < indices.Length; k++)
                {
                    attributionIndices[k] = indices[k];
                    attributionOffsets[k] = labels.TryGetValue(indices[k], out int at) ? at : -1;
                }
                result.InstructionIndices = attributionIndices;
                result.InstructionOffsets = attributionOffsets;
            }
            result.EmittedX86InstructionCount = EnableTraceLog ? X64InstructionDecoder.CountInstructions(x.Code, x.Code.Count) : 0;
            return result;
        }

        // Compatibility overload for older contiguous call sites.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static X86BuildResult Build(DecodedOps cache, int startIndex, int opCount, int normalReturnValue, int excArithmeticOverflow, X64RegPlan? plan = null, X86InstructionSet? instructionSet = null)
        {
            IndexBuffer indices = _compileWorkspace?.CompatibilityIndices ?? (_compileWorkspace = new CompileWorkspace()).CompatibilityIndices;
            indices.SetLength(opCount);
            for (int i = 0; i < opCount; i++) indices[i] = startIndex + i;
            return Build(cache, indices.AsSpan(), null, normalReturnValue, excArithmeticOverflow, plan, instructionSet);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsNativeBranch(ref R5900.ICacheEntry op)
        {
            if (op.Index == -2)
            {
                int macroIndex = op.MacroIndex;
                return (uint)macroIndex < (uint)NativeMacroBranch.Length && NativeMacroBranch[macroIndex];
            }

            int index = op.Index;
            return (uint)index < (uint)NativeBranch.Length && NativeBranch[index];
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsLikely(ref R5900.ICacheEntry op)
        {
            if (op.Index == -2)
            {
                int macroIndex = op.MacroIndex;
                return (uint)macroIndex < (uint)LikelyMacroBranch.Length && LikelyMacroBranch[macroIndex];
            }

            int index = op.Index;
            return (uint)index < (uint)LikelyBranch.Length && LikelyBranch[index];
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsLinkBranch(ref R5900.ICacheEntry op)
        {
            return op.Index == R5900.OpIndexes.ASM_BGEZAL || op.Index == R5900.OpIndexes.ASM_BGEZALL ||
                   op.Index == R5900.OpIndexes.ASM_BLTZAL || op.Index == R5900.OpIndexes.ASM_BLTZALL;
        }

        // A branch with a J or JAL in its delay slot, a whole block. Taken, the slot's jump runs
        // last and wins (a JAL links). Not taken, the block ends in front of the jump, which then
        // runs as an ordinary one; a branch-likely skips it.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitBranchWithJumpInSlot(X64Emitter x, X64RegPlan p, DecodedOps cache, int branchIndex)
        {
            ref R5900.ICacheEntry op = ref cache[branchIndex];
            ref R5900.ICacheEntry jump = ref cache[branchIndex + 1];

            EmitChainInstructionBases(x, p, ref op);
            p.CurrentInstructionIndex = branchIndex;
            GprCache.Clear(p);
            int toTaken = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);

            if (!constKnown || !constTaken)
            {
                if (IsLinkBranch(ref op))
                    EmitBranchLink(x, p, ref op);
                X86BlockEmitter.EmitRetireCount(x, p, 1);
                X86BlockEmitter.EmitNormalBlockExitBlock(x, p, IsLikely(ref op) ? branchIndex + 1 : branchIndex, 0);
                if (constKnown)
                    return;
            }

            if (!constKnown)
                x.PatchRel32(toTaken, x.Position);
            if (IsLinkBranch(ref op))
                EmitBranchLink(x, p, ref op);
            if (IsDirectJal(ref jump))
                EmitBranchLink(x, p, ref jump);
            X86BlockEmitter.EmitRetireCount(x, p, 2);
            if ((uint)jump.iTarget >= (uint)cache.Count)
            {
                X86BlockEmitter.EmitExceptionStateBlock(x, p, branchIndex);
                x.MovEaxImm32(EXC_AddressError_LoadFetch);
                x.JmpToNegativeReturnRel32Placeholder();
                return;
            }
            X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, jump.iTarget);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitNativeBranch(X64Emitter x, X64RegPlan p, X86InstructionSet set, DecodedOps cache, ReadOnlySpan<int> indices, ArrayIndexSet retained, ArrayIndexSet consumedDelays, ArrayIndexSet inlineFooterTargets, ArrayIndexSet flatIndices, int startIndex, int branchPos, X86BlockShape shape, BranchPatchBuffer patches, bool fallthroughFollows = false)
        {
            int branchIndex = indices[branchPos];
            int delayIndex = branchIndex + 1;
            int fallthroughIndex = branchIndex + 2;
            ref R5900.ICacheEntry op = ref cache[branchIndex];
            ref R5900.ICacheEntry delay = ref cache[delayIndex];
            int target = GetBranchTargetIndexForBlock(ref op, branchIndex);

            // A retained index only has an emission label when it is not a delay slot
            // consumed by paired control emission. A footer's label is for its CALL only.
            bool targetRetained = retained.Contains(target) && !consumedDelays.Contains(target) && !inlineFooterTargets.Contains(target);
            bool fallthroughRetained = retained.Contains(fallthroughIndex) && !consumedDelays.Contains(fallthroughIndex) &&
                !inlineFooterTargets.Contains(fallthroughIndex);
            // Into or out of an inlined JAL body only its CALL and RET lead.
            if (p.CompileMode == X86CompileMode.Chain)
            {
                bool flat = flatIndices.Contains(branchIndex);
                targetRetained &= flatIndices.Contains(target) == flat;
                fallthroughRetained &= flatIndices.Contains(fallthroughIndex) == flat;
            }

            // Up-Branch Two-Stage rule: when the block head IS the up-branch and the
            // scanner inlined the taken body, the taken edge jumps into that body and
            // the body-end vertical exit returns with isBranching=4.  All other inline
            // up/self branch taken edges stay terminal.
            bool verticalHeadTakenEdge =
                shape != null &&
                shape.IsVerticalBranchBlock &&
                branchIndex == shape.VerticalBranchIndex &&
                target == shape.VerticalTargetIndex &&
                targetRetained &&
                target != startIndex;

            // Inline up/self branches are terminal taken edges.  Forward targets that the
            // scanner retained patch to native labels.  Forward targets not retained are
            // terminal taken exits.  Fallthrough that is not retained exits normally after
            // the branch/delay path so the dispatcher executes the next non-native opcode.
            // A taken up-branch to a label in this block (chain mode) jumps to it directly
            // while the invocation budget lasts, and exits terminally at the budget, through
            // EmitUpBranchInBlock -- hard loops stop taking the chain link every pass. The
            // landing rule stands: never land on an instruction that is itself an up-branch.
            // Both ends must be caller-level (flatIndices): never into or out of an inlined
            // JAL body, whose CALL/RET pairing the jump would break.
            // A block may begin in the middle of a loop: a target emitted before the branch that
            // leads back to it counts as above it, whatever its address.
            bool above = target <= branchIndex || targetRetained && p.CompileMode == X86CompileMode.Chain &&
                indices.Slice(0, branchPos).Contains(target) && LeadsBack(cache, shape, retained, consumedDelays, startIndex, target, branchIndex);
            bool inBlockUpBranch = p.CompileMode == X86CompileMode.Chain && !verticalHeadTakenEdge &&
                targetRetained && above && !IsUpBranchInstruction(cache, target) &&
                flatIndices.Contains(branchIndex) && flatIndices.Contains(target);
            bool terminalTaken = !verticalHeadTakenEdge && !inBlockUpBranch &&
                (!targetRetained || above || IsUpBranchInstruction(cache, target));

            // Never patch an intra-block jump back to the block head: that path would
            // loop natively without returning to RunBlocks (no interrupts, no cycle
            // accounting).  Exit normally instead so the dispatcher re-enters the head.
            bool terminalFallthrough = !fallthroughRetained || fallthroughIndex == startIndex ||
                !fallthroughFollows && p.CompileMode == X86CompileMode.Chain && indices.Slice(0, branchPos).Contains(fallthroughIndex) &&
                LeadsBack(cache, shape, retained, consumedDelays, startIndex, fallthroughIndex, branchIndex);

            bool likely = IsLikely(ref op);
            bool constKnown;
            bool constTaken;
            bool targetOutOfRange = (uint)target >= (uint)cache.Count;

            if (p.CompileMode == X86CompileMode.Chain && !IsLinkBranch(ref op) &&
                (likely ? !terminalFallthrough : DelaySlotLeavesCondition(ref op, ref delay)) &&
                !(inBlockUpBranch && delay.u32 == 0 &&
                  (IsCountdownLoop(cache, target, branchIndex, out _) || IsConditionPollLoop(cache, target, branchIndex, out _))))
            {
                // The branch retires first on either side. The delay slot of an ordinary branch runs
                // on both, so it runs once, ahead of a compare whose inputs it leaves alone; a
                // branch-likely's runs only on the taken side, after the compare.
                bool cacheStands = p.GprCacheProducer >= 0 && p.GprCacheProducer == branchIndex - 1;
                bool slotFirst = !likely;
                if (slotFirst && delay.u32 == 0)
                    X86BlockEmitter.EmitRetireCount(x, p, 2);
                else
                    X86BlockEmitter.EmitRetireCount(x, p, 1);
                if (slotFirst && delay.u32 != 0)
                {
                    // Nothing was emitted since the instruction before the branch: the slot reads
                    // the register cache it left.
                    if (cacheStands)
                        p.GprCacheProducer = branchIndex;
                    if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool slotTerminated) || slotTerminated)
                        return false;
                    cacheStands = p.GprCacheProducer == delayIndex;
                    x.LastRetireStart = x.LastRetireEnd = -1;
                }
                if (!cacheStands)
                    GprCache.Clear(p);
                if (slotFirst)
                    x.LastRetireStart = x.LastRetireEnd = -1;
                EmitChainInstructionBases(x, p, ref op);
                p.CurrentInstructionIndex = branchIndex;
                int toTaken = EmitBranchConditionToTaken(x, p, ref op, out constKnown, out constTaken);
                cacheStands = true;
                if (!terminalFallthrough)
                {
                    p.GprCarryIndex = fallthroughIndex;
                    p.GprCarry0 = p.GprCacheGuest[0];
                    p.GprCarry1 = p.GprCacheGuest[1];
                }

                bool EmitTakenSide()
                {
                    if (likely)
                    {
                        if (cacheStands)
                            p.GprCacheProducer = branchIndex;
                        if (!EmitDelaySlotInstruction(x, p, set, ref cache[delayIndex], delayIndex, out bool slotTerminated))
                            return false;
                        if (slotTerminated)
                            return true;
                    }
                    if (targetOutOfRange)
                    {
                        // Compile-time known target outside the block's cache: fetching from
                        // there is an address error. Emit the exception exit instead of a
                        // terminal that would publish an index the dispatcher cannot index.
                        X86BlockEmitter.EmitExceptionStateBlock(x, p, branchIndex);
                        x.MovEaxImm32(EXC_AddressError_LoadFetch);
                        x.JmpToNegativeReturnRel32Placeholder();
                    }
                    else if (terminalTaken)
                        X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                    else if (inBlockUpBranch)
                        patches.Add(X86BlockEmitter.EmitUpBranchInBlock(x, p, target), target);
                    else
                        patches.Add(x.JmpRel32Placeholder(), target);
                    return true;
                }
                void EmitNotTakenSide()
                {
                    // Not-taken branch-likely skips the delay slot; the completed-index handoff
                    // is the delay slot's either way.
                    if (terminalFallthrough)
                        X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0);
                    else if (!fallthroughFollows)
                        patches.Add(x.JmpRel32Placeholder(), fallthroughIndex);
                }

                if (constKnown)
                {
                    if (constTaken)
                        return EmitTakenSide();
                    EmitNotTakenSide();
                    return true;
                }
                if (!likely && !targetOutOfRange && !terminalTaken && !inBlockUpBranch)
                {
                    // Nothing left to do on the taken side: the condition jumps to its label.
                    patches.Add(toTaken, target);
                    EmitNotTakenSide();
                    return true;
                }
                if (!terminalFallthrough)
                {
                    // The not-taken side is a label: the opposite condition jumps there.
                    x.InvertJccRel32(toTaken);
                    patches.Add(toTaken, fallthroughIndex);
                    return EmitTakenSide();
                }
                EmitNotTakenSide();
                x.PatchRel32(toTaken, x.Position);
                return EmitTakenSide();
            }
            EmitChainInstructionBases(x, p, ref op);
            // The compare may read the GPR cache only if the instruction just before the
            // branch left it; the delay slot then starts from an empty cache (TryEmit).
            if (p.GprCacheProducer < 0 || p.GprCacheProducer != branchIndex - 1)
                GprCache.Clear(p);
            int takenRel = EmitBranchConditionToTaken(x, p, ref op, out constKnown, out constTaken);


            if (constKnown)
            {
                if (constTaken)
                {
                    if (IsLinkBranch(ref op))
            {
                EmitBranchLink(x, p, ref op);
                InvalidateResolvedMemoryLinkRegister(x, p, 31);
            }
                    // The taken branch body (including any architectural link write)
                    // has completed. Retire exactly this decoded instruction now.
                    X86BlockEmitter.EmitRetireCount(x, p, 1);
                    if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool delayTerminated)) return false;
                    if (!delayTerminated)
                    {
                        if (targetOutOfRange)
                        {
                            // Compile-time known target outside the block's cache: fetching from
                            // there is an address error. Emit the exception exit instead of a
                            // terminal that would publish an index the dispatcher cannot index.
                            X86BlockEmitter.EmitExceptionStateBlock(x, p, branchIndex);
                            x.MovEaxImm32(EXC_AddressError_LoadFetch);
                            x.JmpToNegativeReturnRel32Placeholder();
                        }
                        else if (terminalTaken)
                            X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                        else if (inBlockUpBranch)
                            patches.Add(X86BlockEmitter.EmitUpBranchInBlock(x, p, target), target);
                        else
                        {
                            patches.Add(x.JmpRel32Placeholder(), target);
                        }
                    }
                }
                else
                {
                    // BLTZAL/BGEZAL/BLTZALL/BGEZALL write the link whether or not they branch.
                    if (IsLinkBranch(ref op))
                    {
                        EmitBranchLink(x, p, ref op);
                        InvalidateResolvedMemoryLinkRegister(x, p, 31);
                    }
                    X86BlockEmitter.EmitRetireCount(x, p, 1);
                    if (!likely)
                    {
                        if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool delayTerminated)) return false;
                        if (delayTerminated)
                            return true;
                    }

                    if (terminalFallthrough)
                    {
                        // Not-taken branch-likely skips the delay slot; normal RunBlocks must
                        // advance to branch+2, so the completed-index handoff is delayIndex.
                        int completed = delayIndex;
                        X86BlockEmitter.EmitNormalBlockExitBlock(x, p, completed, 0);
                    }
                    else
                    {
                        // The retained list is not guaranteed to place fallthrough immediately
                        // after this branch section.  Emit an explicit jump to the decoder-owned
                        // fallthrough label instead of relying on physical host-code fallthrough.
                        patches.Add(x.JmpRel32Placeholder(), fallthroughIndex);
                    }
                }
                return true;
            }

            // not-taken path first. This runtime path just executed the branch.
            // Link branches write the link on this path too: the link is unconditional.
            if (IsLinkBranch(ref op))
            {
                EmitBranchLink(x, p, ref op);
                InvalidateResolvedMemoryLinkRegister(x, p, 31);
            }
            X86BlockEmitter.EmitRetireCount(x, p, 1);
            // Branch-likely skips the delay slot when not taken.
            if (!likely)
            {
                if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool delayTerminated)) return false;
                if (delayTerminated)
                {
                    x.PatchRel32(takenRel, x.Position);
                    if (IsLinkBranch(ref op))
            {
                EmitBranchLink(x, p, ref op);
                InvalidateResolvedMemoryLinkRegister(x, p, 31);
            }
                    X86BlockEmitter.EmitRetireCount(x, p, 1);
                    if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out delayTerminated)) return false;
                    if (!delayTerminated)
                    {
                        if (targetOutOfRange)
                        {
                            // Compile-time known target outside the block's cache: fetching from
                            // there is an address error. Emit the exception exit instead of a
                            // terminal that would publish an index the dispatcher cannot index.
                            X86BlockEmitter.EmitExceptionStateBlock(x, p, branchIndex);
                            x.MovEaxImm32(EXC_AddressError_LoadFetch);
                            x.JmpToNegativeReturnRel32Placeholder();
                        }
                        else if (terminalTaken)
                            X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                        else if (inBlockUpBranch)
                            patches.Add(X86BlockEmitter.EmitUpBranchInBlock(x, p, target), target);
                        else
                        {
                            patches.Add(x.JmpRel32Placeholder(), target);
                        }
                    }
                    return true;
                }
            }
            // Where the not-taken path leaves (branch and delay slot retired): a countdown
            // loop's back edge comes here once its count reaches zero.
            int notTakenTail = x.Position;
            if (terminalFallthrough)
                X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0);
            else
            {
                patches.Add(x.JmpRel32Placeholder(), fallthroughIndex);
            }

            x.PatchRel32(takenRel, x.Position);
            if (IsLinkBranch(ref op))
            {
                EmitBranchLink(x, p, ref op);
                InvalidateResolvedMemoryLinkRegister(x, p, 31);
            }
            X86BlockEmitter.EmitRetireCount(x, p, 1);
            if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool takenDelayTerminated)) return false;
            if (!takenDelayTerminated)
            {
                if (targetOutOfRange)
                {
                    X86BlockEmitter.EmitExceptionStateBlock(x, p, branchIndex);
                    x.MovEaxImm32(EXC_AddressError_LoadFetch);
                    x.JmpToNegativeReturnRel32Placeholder();
                }
                else if (terminalTaken)
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                else if (inBlockUpBranch && !likely && IsCountdownLoop(cache, target, branchIndex, out int countReg))
                    X86BlockEmitter.EmitCountdownLoopBackEdge(x, p, target, countReg, branchIndex - target + 2, notTakenTail);
                else if (inBlockUpBranch && !likely && IsConditionPollLoop(cache, target, branchIndex, out int pollReg))
                    patches.Add(X86BlockEmitter.EmitConditionPollLoopBackEdge(x, p, target, pollReg, branchIndex - target + 2), target);
                else if (inBlockUpBranch)
                    patches.Add(X86BlockEmitter.EmitUpBranchInBlock(x, p, target), target);
                else
                {
                    patches.Add(x.JmpRel32Placeholder(), target);
                }
            }
            return true;
        }

        // A countdown delay loop: BNE rs, $zero at branchIndex back to target, a NOP delay
        // slot, and between them exactly one ADDIU rs, rs, -1 and NOPs -- one cycle each, so a
        // pass is (branchIndex - target + 2) cycles and touches nothing but rs.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsCountdownLoop(DecodedOps cache, int target, int branchIndex, out int rs)
        {
            rs = 0;
            if (target < 0 || target >= branchIndex || branchIndex + 1 >= cache.Count || branchIndex - target > 16)
                return false;
            ref R5900.ICacheEntry br = ref cache[branchIndex];
            if (br.Index != R5900.OpIndexes.ASM_BNE || br.Rt != 0 || br.Rs == 0 || cache[branchIndex + 1].u32 != 0)
                return false;
            int adds = 0;
            for (int k = target; k < branchIndex; k++)
            {
                ref R5900.ICacheEntry e = ref cache[k];
                if (e.u32 == 0)
                    continue;
                if (e.Index == R5900.OpIndexes.ASM_ADDIU && e.Rs == br.Rs && e.Rt == br.Rs && e.Imm == -1)
                {
                    adds++;
                    continue;
                }
                return false;
            }
            if (adds != 1)
                return false;
            rs = br.Rs;
            return true;
        }

        // A timed COP0-condition poll: ADDI/ADDIU rs, rs, -1 at target, BLEZ rs out of the
        // loop with a NOP delay slot right after it, NOPs, and BC0F/BC0T at branchIndex back to
        // target with a NOP delay slot -- one cycle each, so a pass is (branchIndex - target
        // + 2) cycles and touches nothing but rs. CPCOND0 is the DMAC's (D_STAT/D_PCR), which
        // only DMAC events and EE stores change: never inside a pass of such a loop.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsConditionPollLoop(DecodedOps cache, int target, int branchIndex, out int rs)
        {
            rs = 0;
            if (target < 0 || target + 3 > branchIndex || branchIndex + 1 >= cache.Count || branchIndex - target > 16)
                return false;
            ref R5900.ICacheEntry br = ref cache[branchIndex];
            if (br.Index is not (R5900.OpIndexes.ASM_BC0F or R5900.OpIndexes.ASM_BC0T) || cache[branchIndex + 1].u32 != 0)
                return false;
            ref R5900.ICacheEntry dec = ref cache[target];
            if (dec.Index is not (R5900.OpIndexes.ASM_ADDI or R5900.OpIndexes.ASM_ADDIU) || dec.Rs == 0 ||
                dec.Rt != dec.Rs || dec.Imm != -1)
                return false;
            ref R5900.ICacheEntry exit = ref cache[target + 1];
            if (exit.Index != R5900.OpIndexes.ASM_BLEZ || exit.Rs != dec.Rs || cache[target + 2].u32 != 0)
                return false;
            // BLEZ's target: past the loop's last delay slot.
            int exitTarget = target + 2 + exit.Imm;
            if (exitTarget <= branchIndex + 1)
                return false;
            for (int k = target + 3; k < branchIndex; k++)
                if (cache[k].u32 != 0)
                    return false;
            rs = dec.Rs;
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitStraightTailClone(X64Emitter x, X64RegPlan p, X86InstructionSet set, DecodedOps cache, ArrayIndexSet retained, int target)
        {
            int cursor = target;
            int emitted = 0;
            int pendingNopCycles = 0;
            // Reached only by a jump: nothing the code emitted just before is known here.
            p.Vu0KnownIdle = false;
            p.Vu0ClampProducer = -1;
            p.Vu0SmartNoteProducer = -1;
            p.Vu0ClampSlotProducer = -1;
            p.Vu0Xmm0Producer = -1;
            p.GprCacheProducer = -1;
            p.AlignProducer = -1;
            p.AlignSnapshotIndex = -1;
            p.FpuNormalizedProducer = -1;
            p.FpuOperandCacheProducer = -1;
            p.FpuOperandCacheWantMask = 0;
            p.FpuOperandCacheRepeatMask = 0;
            while ((uint)cursor < (uint)cache.Count)
            {
                // The clone walks raw cache entries, so it can leave the range the
                // scanner decoded and the register plan analyzed. Emitting from an
                // unanalyzed entry means the prologue may never have established the
                // bases/frame slots that entry's skeleton consumes (SP fast-memory
                // base/mask, TLB pointer, FPR/CPR/HI-LO bases), and an undecoded entry
                // carries a stale opcode entirely. Only clone proven ground.
                if (!retained.Contains(cursor) || !cache.IsCached(cursor))
                    return false;

                ref R5900.ICacheEntry op = ref cache[cursor];
                if (op.Index != R5900.OpIndexes.ASM_NOP)
                    FlushNopCycles(x, p, ref pendingNopCycles);
                if (IsRegisterJump(ref op))
                {
                    if (!(op.Index == R5900.OpIndexes.ASM_JR && (op.Rs & 31) == 31) || (uint)(cursor + 1) >= (uint)cache.Count)
                        return false;
                    Span<int> pair = stackalloc int[2] { cursor, cursor + 1 };
                    return EmitNativeRegisterJump(x, p, set, cache, pair, 0);
                }
                if (IsConditionalBranch(ref op) || IsDirectJal(ref op) || IsImmediateJumpBlockHead(ref op) ||
                    op.Index == R5900.OpIndexes.ASM_SYSCALL || op.Index == R5900.OpIndexes.ASM_BREAK || op.Index == R5900.OpIndexes.ASM_ERET)
                    return false;
                EmitChainInstructionBases(x, p, ref op);
                p.CurrentInstructionIndex = cursor;
                if (!set.TryEmit(x, p, ref op))
                    return false;
                AdvanceDirectMemoryReuseState(ref op, p);
                AdvanceKnownGprConstantState(ref op, p);
                if (op.Index == R5900.OpIndexes.ASM_NOP)
                    pendingNopCycles++;
                else
                    X86BlockEmitter.EmitRetireCount(x, p, 1);
                emitted++;
                cursor++;
            }
            return false;
        }

        // True only for a loop that never tests the budget.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool LeadsBack(DecodedOps cache, X86BlockShape shape, ArrayIndexSet retained, ArrayIndexSet consumedDelays, int startIndex, int target, int control)
        {
            if (target == startIndex)
                return true;
            ArrayIndexSet path = _compileWorkspace.LoopPath;
            path.Reset(int.MinValue, int.MaxValue);
            void Follow(int index)
            {
                if (index != startIndex && retained.Contains(index))
                    path.Add(index);
            }
            void Jump(int index)
            {
                if (!consumedDelays.Contains(index) && !IsUpBranchInstruction(cache, index))
                    Follow(index);
            }
            Follow(target);
            for (int i = 0; i < path.Count; i++)
            {
                int index = path[i];
                if (index == control)
                    return true;
                if (shape != null && shape.TryGetForcedNext(index, out int forcedNext))
                {
                    // A routine's return goes on after its own call, which is followed there.
                    if (index == 0 || cache[index - 1].Index != R5900.OpIndexes.ASM_JR)
                        Jump(forcedNext);
                    if (index > 0 && cache[index - 1].Index == R5900.OpIndexes.ASM_JAL)
                        Follow(index + 1);
                    continue;
                }
                if (shape != null && shape.TryGetTerminalControlTargetAfterDelay(index, out _) ||
                    index > 0 && cache[index - 1].Index is R5900.OpIndexes.ASM_J or R5900.OpIndexes.ASM_JAL or R5900.OpIndexes.ASM_JR or R5900.OpIndexes.ASM_JALR)
                    continue;
                Follow(index + 1);
                if (IsNativeBranch(ref cache[index]))
                {
                    int taken = GetBranchTargetIndexForBlock(ref cache[index], index);
                    if (taken > index || shape != null && shape.IsVerticalBranchBlock && index == shape.VerticalBranchIndex)
                        Jump(taken);
                }
            }
            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitElidedAlwaysTakenControl(X64Emitter x, X64RegPlan p, X86InstructionSet set, DecodedOps cache, ReadOnlySpan<int> indices, ArrayIndexSet retained, ArrayIndexSet consumedDelays, ArrayIndexSet inlineFooterTargets, ArrayIndexSet flatIndices, int startIndex, int controlPos, X86BlockShape shape, BranchPatchBuffer patches)
        {
            int controlIndex = indices[controlPos];
            int delayIndex = controlIndex + 1;
            ref R5900.ICacheEntry op = ref cache[controlIndex];
            ref R5900.ICacheEntry delay = ref cache[delayIndex];

            if (op.Index == R5900.OpIndexes.ASM_JAL || IsLinkBranch(ref op))
            {
                EmitBranchLink(x, p, ref op);
                InvalidateResolvedMemoryLinkRegister(x, p, 31);
            }

            X86BlockEmitter.EmitRetireCount(x, p, 1);
            if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool delayTerminated))
                return false;
            if (delayTerminated)
                return true;

            if (shape != null && shape.TryGetForcedNext(delayIndex, out int forcedNext) &&
                retained.Contains(forcedNext) && !consumedDelays.Contains(forcedNext) && forcedNext != startIndex &&
                !IsUpBranchInstruction(cache, forcedNext))
            {
                bool verticalBlockHeadTakenEdge =
                    shape.IsVerticalBranchBlock &&
                    controlIndex == shape.VerticalBranchIndex &&
                    forcedNext == shape.VerticalTargetIndex;
                bool inlineJrRaReturn = op.Index == R5900.OpIndexes.ASM_JR && (op.Rs & 31) == 31;
                // A scanner-approved direct J/JAL target may be below its caller.
                // The scanner has already rejected real internal loops and retained
                // only a valid target shape, so enter the emitted label instead of
                // bouncing through the dispatcher solely because the address is lower.
                bool inlineDirectImmediateJump =
                    op.Index == R5900.OpIndexes.ASM_J || op.Index == R5900.OpIndexes.ASM_JAL;

                if (op.Index == R5900.OpIndexes.ASM_JAL && inlineFooterTargets.Contains(forcedNext))
                {
                    // The architectural JAL link write and delay slot were emitted above.
                    // Reuse the single retained target body as a native footer.
                    // Its instructions retire directly into COUNT before returning.
                    patches.Add(x.CallRel32Placeholder(), forcedNext, isCall: true);

                    int continuation = controlIndex + 2;
                    // Never JMP onto a footer label: it opens with the POP that balances a
                    // CALL, so a jump entry desyncs RSP and abandons the pushed continuation.
                    if (!inlineFooterTargets.Contains(continuation) && retained.Contains(continuation) && !consumedDelays.Contains(continuation) && continuation != startIndex)
                        patches.Add(x.JmpRel32Placeholder(), continuation);
                    else
                        X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, continuation);
                    return true;
                }

                if (op.Index == R5900.OpIndexes.ASM_JAL && p.CompileMode == X86CompileMode.Chain)
                {
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, forcedNext);
                    return true;
                }

                if (op.Index == R5900.OpIndexes.ASM_J && inlineFooterTargets.Contains(forcedNext))
                {
                    // The J target is already inlined as a JAL footer. That label is
                    // CALL-only (it opens with the POP balancing the pushed continuation),
                    // and a J has no continuation to push. Do not jump into it and do not
                    // duplicate the body: end the block and let the dispatcher enter the
                    // target through its own normal block path.
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, forcedNext);
                    return true;
                }

                if (op.Index == R5900.OpIndexes.ASM_J && flatIndices.Contains(controlIndex) && !flatIndices.Contains(forcedNext))
                {
                    // A caller-level J whose target the scanner also took inside an inlined
                    // JAL body (a tail call into code an inlined callee reached by its own J,
                    // e.g. kernel 0xDAB0 -> 0xE618). That label runs under the body's CALL:
                    // jumping onto it skips the CALL, and the body's JR ra (ADD RSP,8 / RET)
                    // then pops a frame slot -- RET into the stack. End the block; the
                    // dispatcher enters the target as its own block.
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, forcedNext);
                    return true;
                }

                // And the other way: out of an inlined JAL body to the caller's own code. The
                // body's CALL is still on the stack there; the exit takes it off.
                if (!inlineJrRaReturn && !flatIndices.Contains(controlIndex) && flatIndices.Contains(forcedNext))
                {
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, forcedNext);
                    return true;
                }

                if (forcedNext > delayIndex || verticalBlockHeadTakenEdge || inlineJrRaReturn || inlineDirectImmediateJump)
                {
                    // A CALL-only footer entry may never be reached by a jump.
                    if (inlineFooterTargets.Contains(forcedNext))
                    {
                        X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, forcedNext);
                        return true;
                    }
                    // Back to what leads here: the jump closes a loop, which tests the budget.
                    if (p.CompileMode == X86CompileMode.Chain && !inlineJrRaReturn && indices.Slice(0, controlPos).Contains(forcedNext) &&
                        LeadsBack(cache, shape, retained, consumedDelays, startIndex, forcedNext, controlIndex))
                    {
                        if (flatIndices.Contains(controlIndex) && flatIndices.Contains(forcedNext))
                            patches.Add(X86BlockEmitter.EmitUpBranchInBlock(x, p, forcedNext), forcedNext);
                        else
                            X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, forcedNext);
                        return true;
                    }
                    patches.Add(x.JmpRel32Placeholder(), forcedNext);
                    return true;
                }
            }

            int target;
            if (shape == null || !shape.TryGetTerminalControlTargetAfterDelay(delayIndex, out target))
                target = op.Index == R5900.OpIndexes.ASM_J || op.Index == R5900.OpIndexes.ASM_JAL ? op.iTarget : GetBranchTargetIndexForBlock(ref op, controlIndex);

            if ((uint)target >= (uint)cache.Count)
            {
                // J/JAL/always-taken target outside the block's cache is known at compile
                // time: emit the address-error exit here rather than a terminal that would
                // publish an index the dispatcher cannot index.
                X86BlockEmitter.EmitExceptionStateBlock(x, p, controlIndex);
                x.MovEaxImm32(EXC_AddressError_LoadFetch);
                x.JmpToNegativeReturnRel32Placeholder();
                return true;
            }

            X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitInlineReturnDelay(X64Emitter x, X64RegPlan p, X86InstructionSet set, DecodedOps cache, int delayIndex, int delayPos, X86BlockShape shape, BranchPatchBuffer patches, ArrayIndexSet retained, ArrayIndexSet consumedDelays, int startIndex)
        {
            if (shape == null || !shape.TryGetForcedNext(delayIndex, out _))
                return false;

            // The scanner has already proven this is the retained delay slot of an
            // inline JR ra return. The matching CALL's return address is still on the
            // native stack under the footer's alignment adjust, so undo that adjust and
            // RET to it. No return address is relocated or synthesized.
            // The retained JR already retired in the main emission loop.
            if (!EmitDelaySlotInstruction(x, p, set, ref cache[delayIndex], delayIndex, out bool footerDelayTerminated))
                return false;
            if (footerDelayTerminated)
                return true;

            x.AddRspImm8(8);
            x.Ret();
            return true;
        }

        // The register holding RuntimeState through a register jump's target resolution
        // (and its end-of-block ROM0 / expansion RAM selection).
        internal static X64Reg RegisterJumpRunStateReg(X64RegPlan p) =>
            p.CompileMode == X86CompileMode.Chain ? X64Reg.RSI : p.T2;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitNativeRegisterJump(X64Emitter x, X64RegPlan p, X86InstructionSet set, DecodedOps cache, ReadOnlySpan<int> indices, int jumpPos)
        {
            int jumpIndex = indices[jumpPos];
            int delayIndex = jumpIndex + 1;
            ref R5900.ICacheEntry op = ref cache[jumpIndex];
            ref R5900.ICacheEntry delay = ref cache[delayIndex];

            // The delay slot first, where the target's register is the same after it and it
            // cannot change the page map: the target is then looked up and committed in one go.
            int link = op.Index == R5900.OpIndexes.ASM_JALR ? (int)(op.Rd & 31u) : 0;
            uint targetBit = 1u << (op.Rs & 31);
            if (X86BlockEmitter.ShortRegisterJump(p) && (op.Rs & 31) != 0 && link != (op.Rs & 31) &&
                (delay.Index == -2 || (uint)delay.Index < (uint)DelayTerminalKinds.Length && DelayTerminalKinds[delay.Index] == DelayTerminalNone) &&
                MemoryRuns.LeavesTablesAlone(ref delay) && (GetPotentialGprWriteMask(ref delay) & targetBit) == 0)
            {
                x.TestMem8Imm8(p.GPrBase, GprOff(op.Rs & 31), 3);
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    Kind = 8, Entry = x.JnzRel32Placeholder(), OpIndex = jumpIndex
                });
                if (op.Index == R5900.OpIndexes.ASM_JALR)
                {
                    EmitLinkRegister(x, p, link, op.ReturnAddress);
                    InvalidateResolvedMemoryLinkRegister(x, p, link);
                }
                X86BlockEmitter.EmitRetireCount(x, p, 1);
                if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool ended))
                    return false;
                if (ended)
                    return true;
                X86BlockEmitter.EmitShortRegisterJump(x, p, GprOff(op.Rs & 31), c =>
                {
                    EmitResolveRegisterJump(c, p, jumpIndex);
                    c.MovEaxImm32(0);
                    X86BlockEmitter.EmitReturnEaxBlock(c, p, 3);
                });
                return true;
            }

            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rs & 31));
            // A misaligned target raises its address error from the end of the block.
            x.Test32Imm(p.T0, 3);
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = 8, Entry = x.JnzRel32Placeholder(), OpIndex = jumpIndex
            });

            EmitResolveRegisterJump(x, p, jumpIndex);

            if (op.Index == R5900.OpIndexes.ASM_JALR)
            {
                int linkReg = (int)(op.Rd & 31u);
                EmitLinkRegister(x, p, linkReg, op.ReturnAddress);
                InvalidateResolvedMemoryLinkRegister(x, p, linkReg);
            }

            X86BlockEmitter.EmitRetireCount(x, p, 1);
            if (!EmitDelaySlotInstruction(x, p, set, ref delay, delayIndex, out bool delayTerminated))
                return false;
            if (delayTerminated)
                return true;

            X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
            return true;
        }

        // T0 = a register jump's target, word aligned: published in RuntimeState as the next one.
        private static void EmitResolveRegisterJump(X64Emitter x, X64RegPlan p, int jumpIndex)
        {
            // The target resolves exactly as the interpreter's Position does: through the
            // TLB table to its page's vBase, the index from it, and the code cache of the
            // backing it maps (RAM, ROM0, expansion RAM). A page always lies inside its
            // region, so the index always fits that cache. RAM is the common case and runs
            // straight through; ROM0, expansion RAM, and an unmapped or non-code target
            // (address error, as before) are settled at the end of the block.
            // T0 = target, T2 = RuntimeState, R8D = index, R11 = backing (mem32).
            X86BlockEmitter.EmitPageIndex(x, p, X64Reg.R10, p.T0);
            EmitScaleTlbMapIndex(x, X64Reg.R10);
            if (p.CompileMode == X86CompileMode.Chain)
                X86BlockEmitter.EmitAddTlbMapBase(x, X64Reg.R10);
            else
            {
                X86BlockEmitter.LoadTlbMapTablePtr(x, p, X64Reg.R11);
                x.Add64RegReg(X64Reg.R10, X64Reg.R11);
            }
            x.Mov64(X64Reg.R11, X64Reg.R10, TlbMapEntryMem32Offset);
            x.Mov32(p.T1, X64Reg.R10, TlbMapEntryVBaseOffset);
            x.MovReg32Reg32(X64Reg.R8, p.T0);
            x.Sub32RegReg(X64Reg.R8, p.T1);
            x.Shr32Imm(X64Reg.R8, 2);
            // A chain block holds RuntimeState in RSI for its whole run.
            X64Reg runState = RegisterJumpRunStateReg(p);
            if (runState != X64Reg.RSI)
                X86BlockEmitter.LoadRunStatePtr(x, p, runState);
            x.MovMem32(runState, X86BlockEmitter.RunStateNewBaseAddressOffset, p.T1);
            x.MovMem32(runState, X86BlockEmitter.RunStateGlobalNewIndexOffset, X64Reg.R8);
            long eeRam = (long)PX86.PS2Emulator.Memory.RAM.EE;
            if (p.CompileMode == X86CompileMode.Chain && Instructions.Macros.RamPointerCellNear(eeRam, out int ramCell))
                x.Cmp64(X64Reg.R11, X64Reg.RBP, ramCell);
            else
            {
                x.MovReg64Imm64(p.T1, eeRam);
                x.Cmp64RegReg(X64Reg.R11, p.T1);
            }
            int notRam = x.JnzRel32Placeholder();
            x.MovMem8Imm8(runState, X86BlockEmitter.RunStateNewRamOffset, 1);
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = 7, Entry = notRam, Resume = x.Position, OpIndex = jumpIndex
            });
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitDelaySlotInstruction(X64Emitter x, X64RegPlan p, X86InstructionSet set, ref R5900.ICacheEntry delay, int delayIndex, out bool terminated)
        {
            terminated = true;

            byte terminalKind = (uint)delay.Index < (uint)DelayTerminalKinds.Length
                ? DelayTerminalKinds[delay.Index]
                : DelayTerminalNone;

            if (terminalKind != DelayTerminalNone)
            {
                if (terminalKind == DelayTerminalBreak)
                    X86BlockEmitter.EmitBreakTerminalBlock(x, p, delayIndex);
                else if (terminalKind == DelayTerminalSyscall)
                    X86BlockEmitter.EmitSyscallTerminalBlock(x, p, delayIndex, 1);
                else
                    X86BlockEmitter.EmitEretTerminalBlock(x, p, 1);
                return true;
            }

            terminated = false;
            // The controlling branch/jump was already retired before entering the slot,
            // so MFC0 COUNT in the slot observes exactly that prior instruction. A slot
            // whose only COUNT observers are its rare paths (which add the pending cycles
            // themselves) takes the branch's retirement, emitted just before, into its own:
            // one ADD for the pair.
            int carried = 0;
            if (p.CompileMode == X86CompileMode.Chain &&
                x.LastRetireEnd == x.Position && x.LastRetireStart >= 0 && x.LastRetireCycles > 0 &&
                IsCountDeferrable(delay.Index))
            {
                carried = x.LastRetireCycles;
                x.Code.TruncateTo(x.LastRetireStart);
                x.LastRetireStart = x.LastRetireEnd = -1;
            }
            EmitChainInstructionBases(x, p, ref delay);
            p.CurrentInstructionIndex = delayIndex;
            AddressAlignment.EnterDelaySlot(p, delayIndex - 1);
            p.FpuOperandCacheWantMask = 0;
            p.FpuOperandCacheRepeatMask = 0;
            p.DelaySlotBranchIndex = delayIndex - 1;
            p.PendingCountCycles = carried;
            bool emitted = set.TryEmit(x, p, ref delay);
            p.DelaySlotBranchIndex = -1;
            p.PendingCountCycles = 0;
            if (!emitted)
                return false;
            InvalidateResolvedMemoryBasesAfterWrite(x, p, ref delay);
            X86BlockEmitter.EmitRetireCount(x, p, 1 + carried);
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int GetBranchTargetIndexForBlock(ref R5900.ICacheEntry op, int branchIndex)
        {
            return op.bTarget;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsRegimmBranchRaw(uint raw)
        {
            if ((raw >> 26) != 0x01u)
                return false;

            uint rt = (raw >> 16) & 0x1Fu;
            return rt == 0x00u || rt == 0x01u || rt == 0x02u || rt == 0x03u ||
                   rt == 0x10u || rt == 0x11u || rt == 0x12u || rt == 0x13u;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitLinkRegister(X64Emitter x, X64RegPlan p, int linkRegister, int returnAddress)
        {
            // Architectural link writes are independent of host inlining. JAL always
            // selects r31; JALR selects rd. A selected r0 discards the write normally.
            linkRegister &= 31;
            if (linkRegister == 0)
                return;

            x.MovMem64Imm32(p.GPrBase, GprOff(linkRegister), returnAddress);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitBranchLink(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitLinkRegister(x, p, 31, op.ReturnAddress);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        // The branch decides the same after its delay slot as before it: the slot writes neither
        // compared register, nor the FPU condition for BC1. (COP0 and COP2 conditions are left
        // alone: a slot may change what they read.) A slot that ends the block itself stays out.
        private static bool DelaySlotLeavesCondition(ref R5900.ICacheEntry branch, ref R5900.ICacheEntry delay)
        {
            if (delay.u32 == 0)
                return IsPlainGprBranch(branch.Index) || branch.Index is R5900.OpIndexes.ASM_BC1F or R5900.OpIndexes.ASM_BC1T;
            if ((uint)delay.Index < (uint)DelayTerminalKinds.Length && DelayTerminalKinds[delay.Index] != DelayTerminalNone)
                return false;
            if (IsPlainGprBranch(branch.Index))
                return (GetPotentialGprWriteMask(ref delay) & ((1u << (branch.Rs & 31)) | (1u << (branch.Rt & 31))) & ~1u) == 0;
            return branch.Index is R5900.OpIndexes.ASM_BC1F or R5900.OpIndexes.ASM_BC1T &&
                   (IsTlbMemoryOp(delay.Index) || IsCountBatchable(delay.Index));
        }

        private static bool IsPlainGprBranch(int index) =>
            index == R5900.OpIndexes.ASM_BEQ || index == R5900.OpIndexes.ASM_BNE ||
            index == R5900.OpIndexes.ASM_BLEZ || index == R5900.OpIndexes.ASM_BGTZ ||
            index == R5900.OpIndexes.ASM_BLTZ || index == R5900.OpIndexes.ASM_BGEZ;

        private static int EmitBranchConditionToTaken(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            if (op.Index == -2)
            {
                int macroIndex = op.MacroIndex;
                BranchConditionEmitter macroEmitter = (uint)macroIndex < (uint)MacroBranchConditionEmitters.Length
                    ? MacroBranchConditionEmitters[macroIndex]
                    : null;
                if (macroEmitter != null)
                    return macroEmitter(x, p, ref op, out constKnown, out constTaken);
            }
            else
            {
                int index = op.Index;
                BranchConditionEmitter emitter = (uint)index < (uint)BranchConditionEmitters.Length
                    ? BranchConditionEmitters[index]
                    : null;
                if (emitter != null)
                    return emitter(x, p, ref op, out constKnown, out constTaken);
            }

            constKnown = true;
            constTaken = false;
            return -1;
        }

    }
}
}
