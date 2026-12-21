#nullable disable
using ISA = PX86.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // Every opcode but the branches, calls and returns, which X86BlockBuilder emits.
        public static class X86SH4InstructionSet
        {
            public static X86InstructionSet Create()
            {
                X86InstructionSet set = new X86InstructionSet("SH7750");
                set.Set(ISA.OpIndexes.ASM_NOP, Instructions.SH4.Emitx86_NOP);
                set.Set(ISA.OpIndexes.ASM_OCBI, Instructions.SH4.Emitx86_NOP);
                set.Set(ISA.OpIndexes.ASM_OCBP, Instructions.SH4.Emitx86_NOP);
                set.Set(ISA.OpIndexes.ASM_OCBWB, Instructions.SH4.Emitx86_NOP);
                set.Set(ISA.OpIndexes.ASM_MOV, Instructions.SH4.Emitx86_MOV);
                set.Set(ISA.OpIndexes.ASM_MOVA, Instructions.SH4.Emitx86_MOVA);
                set.Set(ISA.OpIndexes.ASM_MOVT, Instructions.SH4.Emitx86_MOVT);
                set.Set(ISA.OpIndexes.ASM_SWAP_B, Instructions.SH4.Emitx86_SWAP_B);
                set.Set(ISA.OpIndexes.ASM_SWAP_W, Instructions.SH4.Emitx86_SWAP_W);
                set.Set(ISA.OpIndexes.ASM_XTRCT, Instructions.SH4.Emitx86_XTRCT);
                set.Set(ISA.OpIndexes.ASM_EXTS_B, Instructions.SH4.Emitx86_EXTS_B);
                set.Set(ISA.OpIndexes.ASM_EXTS_W, Instructions.SH4.Emitx86_EXTS_W);
                set.Set(ISA.OpIndexes.ASM_EXTU_B, Instructions.SH4.Emitx86_EXTU_B);
                set.Set(ISA.OpIndexes.ASM_EXTU_W, Instructions.SH4.Emitx86_EXTU_W);
                set.Set(ISA.OpIndexes.ASM_ADD, Instructions.SH4.Emitx86_ADD);
                set.Set(ISA.OpIndexes.ASM_ADDC, Instructions.SH4.Emitx86_ADDC);
                set.Set(ISA.OpIndexes.ASM_ADDV, Instructions.SH4.Emitx86_ADDV);
                set.Set(ISA.OpIndexes.ASM_SUB, Instructions.SH4.Emitx86_SUB);
                set.Set(ISA.OpIndexes.ASM_SUBC, Instructions.SH4.Emitx86_SUBC);
                set.Set(ISA.OpIndexes.ASM_SUBV, Instructions.SH4.Emitx86_SUBV);
                set.Set(ISA.OpIndexes.ASM_NEG, Instructions.SH4.Emitx86_NEG);
                set.Set(ISA.OpIndexes.ASM_NEGC, Instructions.SH4.Emitx86_NEGC);
                set.Set(ISA.OpIndexes.ASM_NOT, Instructions.SH4.Emitx86_NOT);
                set.Set(ISA.OpIndexes.ASM_AND, Instructions.SH4.Emitx86_AND);
                set.Set(ISA.OpIndexes.ASM_OR, Instructions.SH4.Emitx86_OR);
                set.Set(ISA.OpIndexes.ASM_XOR, Instructions.SH4.Emitx86_XOR);
                set.Set(ISA.OpIndexes.ASM_TST, Instructions.SH4.Emitx86_TST);
                set.Set(ISA.OpIndexes.ASM_DT, Instructions.SH4.Emitx86_DT);
                set.Set(ISA.OpIndexes.ASM_CMP_EQ, Instructions.SH4.Emitx86_CMP_EQ);
                set.Set(ISA.OpIndexes.ASM_CMP_GE, Instructions.SH4.Emitx86_CMP_GE);
                set.Set(ISA.OpIndexes.ASM_CMP_GT, Instructions.SH4.Emitx86_CMP_GT);
                set.Set(ISA.OpIndexes.ASM_CMP_HI, Instructions.SH4.Emitx86_CMP_HI);
                set.Set(ISA.OpIndexes.ASM_CMP_HS, Instructions.SH4.Emitx86_CMP_HS);
                set.Set(ISA.OpIndexes.ASM_CMP_PL, Instructions.SH4.Emitx86_CMP_PL);
                set.Set(ISA.OpIndexes.ASM_CMP_PZ, Instructions.SH4.Emitx86_CMP_PZ);
                set.Set(ISA.OpIndexes.ASM_CMP_STR, Instructions.SH4.Emitx86_CMP_STR);
                set.Set(ISA.OpIndexes.ASM_SETT, Instructions.SH4.Emitx86_SETT);
                set.Set(ISA.OpIndexes.ASM_CLRT, Instructions.SH4.Emitx86_CLRT);
                set.Set(ISA.OpIndexes.ASM_ROTL, Instructions.SH4.Emitx86_ROTL);
                set.Set(ISA.OpIndexes.ASM_ROTR, Instructions.SH4.Emitx86_ROTR);
                set.Set(ISA.OpIndexes.ASM_ROTCL, Instructions.SH4.Emitx86_ROTCL);
                set.Set(ISA.OpIndexes.ASM_ROTCR, Instructions.SH4.Emitx86_ROTCR);
                set.Set(ISA.OpIndexes.ASM_SHAL, Instructions.SH4.Emitx86_SHLL);
                set.Set(ISA.OpIndexes.ASM_SHAR, Instructions.SH4.Emitx86_SHAR);
                set.Set(ISA.OpIndexes.ASM_SHLL, Instructions.SH4.Emitx86_SHLL);
                set.Set(ISA.OpIndexes.ASM_SHLR, Instructions.SH4.Emitx86_SHLR);
                set.Set(ISA.OpIndexes.ASM_SHLL2, Instructions.SH4.Emitx86_SHLL2);
                set.Set(ISA.OpIndexes.ASM_SHLL8, Instructions.SH4.Emitx86_SHLL8);
                set.Set(ISA.OpIndexes.ASM_SHLL16, Instructions.SH4.Emitx86_SHLL16);
                set.Set(ISA.OpIndexes.ASM_SHLR2, Instructions.SH4.Emitx86_SHLR2);
                set.Set(ISA.OpIndexes.ASM_SHLR8, Instructions.SH4.Emitx86_SHLR8);
                set.Set(ISA.OpIndexes.ASM_SHLR16, Instructions.SH4.Emitx86_SHLR16);
                set.Set(ISA.OpIndexes.ASM_SHAD, Instructions.SH4.Emitx86_SHAD);
                set.Set(ISA.OpIndexes.ASM_SHLD, Instructions.SH4.Emitx86_SHLD);
                set.Set(ISA.OpIndexes.ASM_MUL_L, Instructions.SH4.Emitx86_MUL_L);
                set.Set(ISA.OpIndexes.ASM_MULS_W, Instructions.SH4.Emitx86_MULS_W);
                set.Set(ISA.OpIndexes.ASM_MULU_W, Instructions.SH4.Emitx86_MULU_W);
                set.Set(ISA.OpIndexes.ASM_DMULS_L, Instructions.SH4.Emitx86_DMULS_L);
                set.Set(ISA.OpIndexes.ASM_DMULU_L, Instructions.SH4.Emitx86_DMULU_L);
                set.Set(ISA.OpIndexes.ASM_CLRMAC, Instructions.SH4.Emitx86_CLRMAC);
                set.Set(ISA.OpIndexes.ASM_DIV0U, Instructions.SH4.Emitx86_DIV0U);
                set.Set(ISA.OpIndexes.ASM_DIV0S, Instructions.SH4.Emitx86_DIV0S);
                set.Set(ISA.OpIndexes.ASM_DIV1, Instructions.SH4.Emitx86_DIV1);

                set.Set(ISA.OpIndexes.ASM_MOV_B, Instructions.SH4.Emitx86_MEMORY);
                set.Set(ISA.OpIndexes.ASM_MOV_W, Instructions.SH4.Emitx86_MEMORY);
                set.Set(ISA.OpIndexes.ASM_MOV_L, Instructions.SH4.Emitx86_MEMORY);
                set.Set(ISA.OpIndexes.ASM_MOVCA_L, Instructions.SH4.Emitx86_MEMORY);
                set.Set(ISA.OpIndexes.ASM_LDS_L, Instructions.Control.Emitx86_LOAD);
                set.Set(ISA.OpIndexes.ASM_STS_L, Instructions.SH4.Emitx86_MEMORY);
                set.Set(ISA.OpIndexes.ASM_LDC_L, Instructions.Control.Emitx86_LOAD);
                set.Set(ISA.OpIndexes.ASM_STC_L, Instructions.SH4.Emitx86_MEMORY);
                set.Set(ISA.OpIndexes.ASM_FMOV_S, Instructions.SH4.Emitx86_MEMORY);
                set.Set(ISA.OpIndexes.ASM_PREF, Instructions.SH4.Emitx86_PREF);

                set.Set(ISA.OpIndexes.ASM_AND_B, Instructions.SH4.Emitx86_AND_B);
                set.Set(ISA.OpIndexes.ASM_OR_B, Instructions.SH4.Emitx86_OR_B);
                set.Set(ISA.OpIndexes.ASM_XOR_B, Instructions.SH4.Emitx86_XOR_B);
                set.Set(ISA.OpIndexes.ASM_TST_B, Instructions.SH4.Emitx86_TST_B);
                set.Set(ISA.OpIndexes.ASM_TAS_B, Instructions.SH4.Emitx86_TAS_B);
                set.Set(ISA.OpIndexes.ASM_MAC_L, Instructions.SH4.Emitx86_MAC_L);
                set.Set(ISA.OpIndexes.ASM_MAC_W, Instructions.SH4.Emitx86_MAC_W);
                set.Set(ISA.OpIndexes.ASM_TRAPA, Instructions.Control.Emitx86_TRAPA);
                set.Set(ISA.OpIndexes.ASM_SLEEP, Instructions.Control.Emitx86_SLEEP);
                set.Set(ISA.OpIndexes.ASM_LDTLB, Instructions.Control.Emitx86_LDTLB);
                set.Set(ISA.OpIndexes.ASM_LDC, Instructions.Control.Emitx86_LDC);
                set.Set(ISA.OpIndexes.ASM_STC, Instructions.Control.Emitx86_STC);
                set.Set(ISA.OpIndexes.ASM_LDS, Instructions.Control.Emitx86_LDS);
                set.Set(ISA.OpIndexes.ASM_STS, Instructions.Control.Emitx86_STS);
                set.Set(ISA.OpIndexes.ASM_SETS, Instructions.Control.Emitx86_SETS);
                set.Set(ISA.OpIndexes.ASM_CLRS, Instructions.Control.Emitx86_CLRS);

                set.Set(ISA.OpIndexes.ASM_FADD, Instructions.FPU.Emitx86_FADD);
                set.Set(ISA.OpIndexes.ASM_FSUB, Instructions.FPU.Emitx86_FSUB);
                set.Set(ISA.OpIndexes.ASM_FMUL, Instructions.FPU.Emitx86_FMUL);
                set.Set(ISA.OpIndexes.ASM_FDIV, Instructions.FPU.Emitx86_FDIV);
                set.Set(ISA.OpIndexes.ASM_FSQRT, Instructions.FPU.Emitx86_FSQRT);
                set.Set(ISA.OpIndexes.ASM_FMAC, Instructions.FPU.Emitx86_FMAC);
                set.Set(ISA.OpIndexes.ASM_FABS, Instructions.FPU.Emitx86_FABS);
                set.Set(ISA.OpIndexes.ASM_FNEG, Instructions.FPU.Emitx86_FNEG);
                set.Set(ISA.OpIndexes.ASM_FCMP_EQ, Instructions.FPU.Emitx86_FCMP_EQ);
                set.Set(ISA.OpIndexes.ASM_FCMP_GT, Instructions.FPU.Emitx86_FCMP_GT);
                set.Set(ISA.OpIndexes.ASM_FLOAT, Instructions.FPU.Emitx86_FLOAT);
                set.Set(ISA.OpIndexes.ASM_FTRC, Instructions.FPU.Emitx86_FTRC);
                set.Set(ISA.OpIndexes.ASM_FCNVSD, Instructions.FPU.Emitx86_FCNVSD);
                set.Set(ISA.OpIndexes.ASM_FCNVDS, Instructions.FPU.Emitx86_FCNVDS);
                set.Set(ISA.OpIndexes.ASM_FIPR, Instructions.FPU.Emitx86_FIPR);
                set.Set(ISA.OpIndexes.ASM_FTRV, Instructions.FPU.Emitx86_FTRV);
                set.Set(ISA.OpIndexes.ASM_FSCA, Instructions.FPU.Emitx86_FSCA);
                set.Set(ISA.OpIndexes.ASM_FSRRA, Instructions.FPU.Emitx86_FSRRA);
                set.Set(ISA.OpIndexes.ASM_FLDI0, Instructions.FPU.Emitx86_FLDI0);
                set.Set(ISA.OpIndexes.ASM_FLDI1, Instructions.FPU.Emitx86_FLDI1);
                set.Set(ISA.OpIndexes.ASM_FLDS, Instructions.FPU.Emitx86_FLDS);
                set.Set(ISA.OpIndexes.ASM_FSTS, Instructions.FPU.Emitx86_FSTS);
                set.Set(ISA.OpIndexes.ASM_FMOV, Instructions.FPU.Emitx86_FMOV);
                set.Set(ISA.OpIndexes.ASM_FRCHG, Instructions.FPU.Emitx86_FRCHG);
                set.Set(ISA.OpIndexes.ASM_FSCHG, Instructions.FPU.Emitx86_FSCHG);
                return set;
            }
        }
    }
}
