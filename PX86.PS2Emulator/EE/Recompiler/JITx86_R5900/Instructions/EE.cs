using PX86;
using System;
using static global::PX86.PS2Emulator.EE.EE;


namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
    public static class EE
    {
        private static int GprOff(int r) => X64RegPlan.GprOffset(r);
        private const int HiloShift = X64RegPlan.Register128Shift;

        private static readonly X86NativeEmitter[] Emitters = BuildEmitters();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static X86NativeEmitter[] BuildEmitters()
        {
            X86NativeEmitter[] table = new X86NativeEmitter[4096];
            table[R5900.OpIndexes.ASM_NOP] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_NOP(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BREAK] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_BREAK(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SYSCALL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TERMINAL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_ERET] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TERMINAL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_J] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_JAL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_JR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_JALR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BEQ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BEQL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BNE] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BNEL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BGTZ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BGTZL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BLEZ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BLEZL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BGEZ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BGEZL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BGEZAL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BGEZALL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BLTZ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BLTZL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BLTZAL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_BLTZALL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CONTROL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_ADD] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_ADD(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_ADDU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_ADDU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_ADDI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_ADDI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_ADDIU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_ADDIU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DADD] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DADD(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DADDU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DADDU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DADDI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DADDI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DADDIU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DADDIU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LUI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LUI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SUB] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SUB(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SUBU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SUBU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSUB] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSUB(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSUBU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSUBU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_AND] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_AND(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_ANDI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_ANDI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_OR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_OR(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_ORI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_ORI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_XOR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_XOR(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_XORI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_XORI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_NOR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_NOR(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SLT] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SLT(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SLTU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SLTU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SLTI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SLTI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SLTIU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SLTIU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SLL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SLL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SRL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SRL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SRA] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SRA(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSLL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSLL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSRL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSRL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSRA] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSRA(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSLL32] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSLL32(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSRL32] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSRL32(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DSRA32] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DSRA32(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SLLV] = Emitx86_SLLV;
            table[R5900.OpIndexes.ASM_SRLV] = Emitx86_SRLV;
            table[R5900.OpIndexes.ASM_SRAV] = Emitx86_SRAV;
            table[R5900.OpIndexes.ASM_DSLLV] = Emitx86_DSLLV;
            table[R5900.OpIndexes.ASM_DSRLV] = Emitx86_DSRLV;
            table[R5900.OpIndexes.ASM_DSRAV] = Emitx86_DSRAV;
            table[R5900.OpIndexes.ASM_MOVN] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MOVN(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MOVZ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MOVZ(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MFHI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MFHI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MFLO] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MFLO(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MTHI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MTHI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MTLO] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MTLO(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MFSA] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MFSA(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MTSA] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MTSA(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MFHI1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MFHI1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MFLO1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MFLO1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MTHI1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MTHI1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MTLO1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MTLO1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MULT] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MULT(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MULTU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MULTU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MADD] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MADD(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MADDU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MADDU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DIV] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DIV(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DIVU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DIVU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MULT1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MULT1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MULTU1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MULTU1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MADD1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MADD1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_MADDU1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_MADDU1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DIV1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DIV1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DIVU1] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DIVU1(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_CACHE] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_CACHE(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SYNC] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SYNC(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SYNC_P] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SYNC_P(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LB] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LB(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LBU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LBU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LH] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LH(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LHU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LHU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LW] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LW(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LWU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LWU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LD] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LD(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LQ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LQ(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LWL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LWL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LWR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LWR(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LDL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LDL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_LDR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_LDR(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SB] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SB(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SH] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SH(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SW] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SW(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SD] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SD(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SQ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SQ(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SWL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SWL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SWR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SWR(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SDL] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SDL(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_SDR] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_SDR(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_DI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_DI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_EI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_EI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TEQ] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TEQ(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TEQI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TEQI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TGE] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TGE(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TGEI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TGEI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TGEIU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TGEIU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TGEU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TGEU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TLT] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TLT(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TLTI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TLTI(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TLTIU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TLTIU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TLTU] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TLTU(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TNE] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TNE(x, p, ref op); return true; };
            table[R5900.OpIndexes.ASM_TNEI] = static (X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => { Emitx86_TNEI(x, p, ref op); return true; };
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emit(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int index = op.Index;
            if ((uint)index >= (uint)Emitters.Length)
                return false;

            X86NativeEmitter emitter = Emitters[index];
            return emitter != null && emitter(x, p, ref op);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_NOP(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_BREAK(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TERMINAL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_CONTROL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_CACHE(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: ignore.
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SYNC(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: treat like nop.
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SYNC_P(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: treat like nop.
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitMemoryCall(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, int bits, bool store)
        {
            if (!store && op.Rt == 0)
                return;
            if (bits > 0 && MemoryRuns.Enter(x, p, op.Rs, op.Imm, bits == 128 ? 0 : MemoryAlignMask(bits)))
            {
                if (store) EmitFastStore(x, p, op.Rt, bits);
                else EmitFastLoad(x, p, op.Rt, bits);
                MemoryRuns.Leave(x, p);
                return;
            }
            if (store && bits > 0 && EmitTableStore(x, p, ref op, bits, cop1: false))
                return;

            // A reused base's range-check path (EmitResolveMapEntryAddressCached's last
            // case: not a direct lineage, a cached base already seen or not straight-line)
            // with a plain access computes the address straight into ECX, where its
            // vAddr - vBase is formed: no RDX copy. Merge accesses read RDX's lane bits.
            uint addrBit = op.Rs == 0 ? 0u : 1u << (op.Rs & 31);
            bool addrInRcx = p.CompileMode == X86CompileMode.Chain && bits >= 0 && op.Rs != 0 &&
                (p.DirectMemoryReuseMask & addrBit) == 0 && (p.MemoryResolveCacheMask & addrBit) != 0 &&
                (!p.MemoryReuseStraightLine || p.MemoryBaseCompileSeen(op.Rs));
            X64Reg addr = addrInRcx ? X64Reg.RCX : X64Reg.RDX;

            if (op.Rs == 0)
                x.MovReg32Imm32(X64Reg.RDX, op.Imm);
            else
            {
                GprCache.ReadAddress32(x, p, addr, op.Rs, op.Imm);
            }

            if (bits == 128)
                x.And32Imm(addr, unchecked((int)0xFFFFFFF0u));

            // Byte accesses (8/9) and merge accesses return a zero mask and emit no
            // alignment machinery at all. Only the width-specific aligned forms below
            // pay an alignment check.
            int alignMask = MemoryAlignMask(bits);
            if (alignMask != 0)
            {
                // With zero as the base register the effective address is compile-time
                // constant. Do not emit a runtime alignment test for an already-known
                // result; emit only the fault path when the constant is misaligned.
                if (op.Rs == 0)
                {
                    if ((op.Imm & alignMask) != 0)
                    {
                        X86BlockEmitter.EmitRetireCount(x, p, p.PendingCountCycles);
                        x.MovEaxImm32(store ? EXC_AddressError_Store : EXC_AddressError_LoadFetch);
                        EmitMemoryExceptionExitShared(x, op.iIndex);
                        return;
                    }
                }
                else if (!AddressAlignment.Proven(p, op.Rs, op.Imm, alignMask))
                {
                    // The address error exits from the end of the block.
                    AddressAlignment.Learn(p, op.Rs, op.Imm, alignMask);
                    x.Test32Imm(addr, alignMask);
                    x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                    {
                    PendingCount = p.PendingCountCycles,
                        Kind = 4, Entry = x.JnzRel32Placeholder(), Store = store, OpIndex = op.iIndex
                    });
                }
            }

            uint directBit = op.Rs == 0 ? 0u : 1u << (op.Rs & 31);
            bool directReuse = (p.DirectMemoryReuseMask & directBit) != 0;
            bool directSeeded = (p.DirectMemorySeedMask & directBit) != 0;
            p.PendingMergeStore = store && bits < 0;
            p.StoreMapEntryInR10 = false;

            if (directReuse && directSeeded)
            {
                // Same straight-line address lineage: reuse the already-resolved MapEntry*
                // directly. No TLB lookup and no cached-entry null/range validation.
                EmitUseResolvedMemoryBase(x, op.Rs, X64Reg.R8);

            }
            else if (directReuse)
            {
                // First access in this register lineage: resolve normally, seed the slot,
                // and let later accesses reuse it until the builder observes a material
                // write to the base GPR.
                EmitResolveMapEntryAddressShared(x, p, store, op.iIndex, X64Reg.R8);
                EmitSeedResolvedMemoryBase(x, op.Rs, X64Reg.R8, true);
                p.DirectMemorySeedMask |= directBit;
            }
            else if (!store && FastLoadTable != null &&
                     (op.Rs == 0 || (p.MemoryResolveCacheMask & directBit) == 0))
            {
                EmitTableLoad(x, p, ref op, bits, cop1: false);
                return;
            }
            int reuseK1 = -1;
            // (the single-use load above has returned)
            if (!directReuse)
                reuseK1 = EmitResolveMapEntryAddressCached(x, p, op.Rs, store, op.iIndex, X64Reg.R8, addrInRcx);
            // The reused base's ramType, for a store's cached/uncached choice (R8 is not
            // loaded on that path).
            int reuseRamTypeSlot = X86BlockEmitter.ResolvedRamTypeSlot(op.Rs);

            if (!store)
            {
                // MapEntry owns the backing. ramType is consulted only to divert
                // special/HW mappings; cached (0) and uncached (-1) both access
                // the resolved backing directly. A reused base inside its extent is
                // plain RAM already (its resolve diverts the rest).
                int specialLoad = 0;
                if (reuseK1 < 0)
                    specialLoad = EmitSpecialRamTypeJump(x, reuseK1, X64Reg.R8);
                int fastLoadAt = x.Position;

                // All MapEntry mem8/mem16/mem32/mem64 fields are typed views of the
                // same backing address. The resolver already left mem32 in R11, and x64
                // operand width selects byte/word/dword/qword/XMM access directly.
                EmitAddFastMemoryAddress(x, bits);
                EmitFastLoad(x, p, op.Rt, bits);

                // The HW access runs at the end of the block and comes back here.
                if (reuseK1 >= 0)
                    PairSpecialWithResolve(x, reuseK1, x.DeferredMemoryPathCount);
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    PendingCount = p.PendingCountCycles,
                    Kind = 2, Entry = specialLoad, ReloadRamType = reuseK1 == FoldedRamType, Resume = x.Position,
                    Reg = op.Rt, Bits = bits, Store = false, OpIndex = op.iIndex,
                    CacheHostPlusOne = GprCache.HostIndexOf(p, op.Rt) + 1,
                    FastAt = InlineEeHwStorage(bits, store: false) ? fastLoadAt : 0,
                    WatchAt = bits > 0 ? fastLoadAt : 0,
                    WatchStopIndex = p.DelaySlotBranchIndex >= 0 ? p.DelaySlotBranchIndex : op.iIndex,
                    WatchStopBack = p.DelaySlotBranchIndex >= 0 ? 1 : 0,
                });
                return;
            }

            // MapEntry owns the backing. Only positive ramType values divert to
            // special/HW stores. Cached and uncached RAM share one direct store body;
            // only cached RAM falls through to code invalidation afterward. A reused base
            // inside its extent is plain RAM: only its cached/uncached choice is read.
            int specialStore = 0;
            if (reuseK1 < 0)
                specialStore = EmitSpecialRamTypeJump(x, reuseK1, X64Reg.R8);
            else
                x.CmpMem32Imm8(X86BlockEmitter.FrameBase, reuseRamTypeSlot, (sbyte)PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
            int fastStoreAt = x.Position;

            // Reuse the resolver's mem32 backing for every access width; x64 operand
            // size, not the C# pointer type, determines the actual load/store width.
            // RCX is the offset into the backing (vAddr - vBase) and is also the
            // invalidation's word offset. Merge stores shift by CL, so they keep it in R10.
            bool mergeStore = bits < 0;
            if (mergeStore)
                x.MovReg32Reg32(X64Reg.R10, X64Reg.RCX);
            EmitAddFastMemoryAddress(x, bits);
            EmitFastStore(x, p, op.Rt, bits);

            // Positive ramType already diverted above, so any non-zero value here is
            // uncached RAM and must skip invalidation. ramType == 0 is cached RAM.
            // A plain store writes no flags, so the ramType test above still stands;
            // a merge store's shifts and masks overwrite them, so it tests again.
            if (mergeStore)
            {
                x.MovReg32Reg32(X64Reg.RCX, X64Reg.R10);
                if (reuseK1 < 0)
                    x.Cmp32Imm(X64Reg.R8, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
                else
                    x.CmpMem32Imm8(X86BlockEmitter.FrameBase, reuseRamTypeSlot, (sbyte)PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
            }
            int doneUncachedStore = x.JnzRel32Placeholder();
            // No code in the written words: straight to the end of the store.
            EmitFastStoreInvalidation(x, p, bits, op.Rs, op.Imm);

            int storeDone = x.Position;
            x.PatchRel32(doneUncachedStore, storeDone);

            // The HW access runs at the end of the block and comes back here.
            if (reuseK1 >= 0)
                PairSpecialWithResolve(x, reuseK1, x.DeferredMemoryPathCount);
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                    PendingCount = p.PendingCountCycles,
                Kind = 2, Entry = specialStore, ReloadRamType = reuseK1 == FoldedRamType, Resume = storeDone,
                Reg = op.Rt, Bits = bits, Store = true, OpIndex = op.iIndex,
                FastAt = InlineEeHwStorage(bits, store: true) ? fastStoreAt : 0,
                WatchAt = bits > 0 ? fastStoreAt : 0,
                WatchStopIndex = p.DelaySlotBranchIndex >= 0 ? p.DelaySlotBranchIndex : op.iIndex,
                WatchStopBack = p.DelaySlotBranchIndex >= 0 ? 1 : 0,
            });
            p.StoreMapEntryInR10 = false;
            p.PendingMergeStore = false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitCop1MemoryCall(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, bool store)
        {
            if (MemoryRuns.Enter(x, p, op.Rs, op.Imm, 3))
            {
                if (store) EmitFastStoreCop1(x, p, op.Ft);
                else EmitFastLoadCop1(x, p, op.Ft);
                MemoryRuns.Leave(x, p);
                return;
            }
            if (store && EmitTableStore(x, p, ref op, 32, cop1: true))
                return;
            if (op.Rs == 0)
                x.MovReg32Imm32(X64Reg.RDX, op.Imm);
            else
            {
                GprCache.ReadAddress32(x, p, X64Reg.RDX, op.Rs, op.Imm);
            }

            if (op.Rs == 0)
            {
                if ((op.Imm & 3) != 0)
                {
                    X86BlockEmitter.EmitRetireCount(x, p, p.PendingCountCycles);
                    x.MovEaxImm32(store ? EXC_AddressError_Store : EXC_AddressError_LoadFetch);
                    EmitMemoryExceptionExitShared(x, op.iIndex);
                    return;
                }
            }
            else if (!AddressAlignment.Proven(p, op.Rs, op.Imm, 3))
            {
                // The address error exits from the end of the block.
                AddressAlignment.Learn(p, op.Rs, op.Imm, 3);
                x.Test32Imm(X64Reg.RDX, 3);
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    PendingCount = p.PendingCountCycles,
                    Kind = 4, Entry = x.JnzRel32Placeholder(), Store = store, OpIndex = op.iIndex
                });
            }

            uint directBit = op.Rs == 0 ? 0u : 1u << (op.Rs & 31);
            bool directReuse = (p.DirectMemoryReuseMask & directBit) != 0;
            bool directSeeded = (p.DirectMemorySeedMask & directBit) != 0;
            p.PendingMergeStore = false;
            p.StoreMapEntryInR10 = false;

            if (!directReuse && !store && FastLoadTable != null &&
                (op.Rs == 0 || (p.MemoryResolveCacheMask & directBit) == 0))
            {
                EmitTableLoad(x, p, ref op, 32, cop1: true);
                return;
            }
            if (directReuse && directSeeded)
            {
                EmitUseResolvedMemoryBase(x, op.Rs, X64Reg.R9);
            }
            else if (directReuse)
            {
                EmitResolveMapEntryAddressShared(x, p, store, op.iIndex, X64Reg.R9);
                EmitSeedResolvedMemoryBase(x, op.Rs, X64Reg.R9, true);
                p.DirectMemorySeedMask |= directBit;
            }
            int reuseK1 = -1;
            if (!directReuse)
                reuseK1 = EmitResolveMapEntryAddressCached(x, p, op.Rs, store, op.iIndex, X64Reg.R9);

            if (!store)
            {
                int specialLoad = 0;
                if (reuseK1 < 0)
                    specialLoad = EmitSpecialRamTypeJump(x, reuseK1, X64Reg.R9);

                // Resolver already left mem32 in R11.
                EmitAddFastMemoryAddress(x, 32);
                EmitFastLoadCop1(x, p, op.Ft);

                if (reuseK1 >= 0)
                    PairSpecialWithResolve(x, reuseK1, x.DeferredMemoryPathCount);
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    PendingCount = p.PendingCountCycles,
                    Kind = 3, Entry = specialLoad, ReloadRamType = reuseK1 == FoldedRamType, Resume = x.Position,
                    Reg = op.Ft, Bits = 32, Store = false, OpIndex = op.iIndex,
                    WatchStopIndex = p.DelaySlotBranchIndex >= 0 ? p.DelaySlotBranchIndex : op.iIndex,
                    WatchStopBack = p.DelaySlotBranchIndex >= 0 ? 1 : 0
                });
                return;
            }

            int specialStore = 0;
            if (reuseK1 < 0)
                specialStore = EmitSpecialRamTypeJump(x, reuseK1, X64Reg.R9);
            else
                x.CmpMem32Imm8(X86BlockEmitter.FrameBase, X86BlockEmitter.ResolvedRamTypeSlot(op.Rs), (sbyte)PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);

            EmitAddFastMemoryAddress(x, 32);
            EmitFastStoreCop1(x, p, op.Ft);

            // Positive ramType already diverted above. Only cached RAM (0) invalidates;
            // uncached RAM shares the same direct SWC1 body and exits here. The SWC1 body
            // writes no flags, so the ramType test above still decides.
            int doneUncachedStore = x.JnzRel32Placeholder();
            EmitFastStoreInvalidation(x, p, 32, op.Rs, op.Imm);

            int storeDone = x.Position;
            x.PatchRel32(doneUncachedStore, storeDone);

            if (reuseK1 >= 0)
                PairSpecialWithResolve(x, reuseK1, x.DeferredMemoryPathCount);
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                    PendingCount = p.PendingCountCycles,
                Kind = 3, Entry = specialStore, ReloadRamType = reuseK1 == FoldedRamType, Resume = storeDone,
                Reg = op.Ft, Bits = 32, Store = true, OpIndex = op.iIndex,
                WatchStopIndex = p.DelaySlotBranchIndex >= 0 ? p.DelaySlotBranchIndex : op.iIndex,
                WatchStopBack = p.DelaySlotBranchIndex >= 0 ? 1 : 0
            });
            p.StoreMapEntryInR10 = false;
        }

        // NOTE: the compile-time "known memory" classifier that used to live here
        // (KnownMemoryKind / ClassifyKnownMemory / EmitKnownMemoryCall) is gone.
        // The MapEntry lookup is the single authority on backing and RAMTYPE; a
        // second hand-rolled classifier could and did disagree with it.

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitUseResolvedMemoryBase(X64Emitter x, int baseReg, X64Reg ramTypeReg)
        {
            // mem32 itself is the runtime seed sentinel because every valid resolved
            // MapEntry guarantees mem32 != null. Reuse consumes only frame-local
            // resolved state and never dereferences MapEntry.
            X86BlockEmitter.LoadResolvedMem32(x, baseReg, X64Reg.R11);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.Sub32(X64Reg.RCX, X86BlockEmitter.FrameBase,
                X86BlockEmitter.LocalResolvedVBaseBaseRsp + ((baseReg & 31) * X86BlockEmitter.LocalResolvedVBaseStride));
            X86BlockEmitter.LoadResolvedRamType(x, baseReg, ramTypeReg);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSeedResolvedMemoryBase(X64Emitter x, int baseReg, X64Reg ramTypeReg, bool needsICache)
        {
            // Full resolution leaves R10=MapEntry*, R11=mem32, RCX=pAddr and the
            // requested ramType register live. Cache those authoritative resolved fields
            // so later accesses through this base lineage do not touch MapEntry again.
            X86BlockEmitter.StoreResolvedMem32(x, baseReg, X64Reg.R11);
            x.Mov32(X64Reg.RAX, X64Reg.R10, TlbMapEntryVBaseOffset);
            X86BlockEmitter.StoreResolvedVBase(x, baseReg, X64Reg.RAX);
            // The extent the reuse range check reads: zero for a page the plain path does
            // not take (ramType > CACHED: hardware, unmapped), so every access through the
            // base goes to the resolver, which sends it on to the special path. A reused
            // base inside its extent is then plain RAM without testing ramType.
            x.Mov32(X64Reg.RAX, X64Reg.R10, TlbMapEntrySizeOffset);
            x.Cmp32Imm(ramTypeReg, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
            int plainPage = x.JleRel32Placeholder();
            x.MovReg32Imm32(X64Reg.RAX, 0);
            x.PatchRel32(plainPage, x.Position);
            x.MovMem32(X86BlockEmitter.FrameBase,
                X86BlockEmitter.LocalResolvedSizeBaseRsp + ((baseReg & 31) * X86BlockEmitter.LocalResolvedSizeStride), X64Reg.RAX);
            X86BlockEmitter.StoreResolvedRamType(x, baseReg, ramTypeReg);

            // Loads that are never followed by a store through this base do not
            // need the separate code-cache backing selector or its frame write.
            if (needsICache)
                EmitSeedResolvedICacheBase(x, baseReg);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSeedResolvedICacheBase(X64Emitter x, int baseReg)
        {
            // The code cache of this backing, for the stores through this lineage, once per
            // lineage: the MapEntry carries it (BindCodeCachedRams filled every entry with
            // the code cache of its backing, main RAM's where no other one matches -- the
            // same choice the backing comparison made here). R10 is still the MapEntry*.
            // Only ramType 0 stores ever read the slot.
            if (CodeCachedRamCount == 0)
                BindCodeCachedRams(_ee);
            x.Mov64(X64Reg.RAX, X64Reg.R10, TlbMapEntryICacheOffset);
            x.MovMem64(X86BlockEmitter.FrameBase,
                X86BlockEmitter.LocalResolvedICacheBaseRsp + ((baseReg & 31) * X86BlockEmitter.LocalResolvedICacheStride),
                X64Reg.RAX);
        }

        // The EE's code-cached RAMs: each backing's host address and the ICache that
        // covers it. Filled when the JIT binds to the EE (main RAM, then expansion RAM);
        // a further RAM with its own code cache is one more entry here.
        internal static readonly long[] CodeCachedRamBacking = new long[4];
        internal static readonly long[] CodeCachedRamICache = new long[4];
        internal static int CodeCachedRamCount;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void BindCodeCachedRams(global::PX86.PS2Emulator.EE.EE ee)
        {
            CodeCachedRamCount = 0;
            CodeCachedRamBacking[CodeCachedRamCount] = (long)PX86.PS2Emulator.Memory.RAM.EE;
            CodeCachedRamICache[CodeCachedRamCount++] = (long)ee.EE_RAM_JitCache;
            CodeCachedRamBacking[CodeCachedRamCount] = (long)PX86.PS2Emulator.Memory.RAM.EE_EXPANSION_RAM;
            CodeCachedRamICache[CodeCachedRamCount++] = (long)ee.EE_EXPANSION_JitCache;


            // Each page's code cache into its MapEntry, chosen exactly as the store's own
            // backing comparison chose it: the first code-cached RAM by default, a further
            // one when it is that page's backing.
            PX86.PS2Emulator.Memory.TLB.MapEntry[] table = ee.tlb?.table;
            if (table != null)
            {
                for (int page = 0; page < table.Length; page++)
                {
                    long icache = CodeCachedRamICache[0];
                    for (int i = 1; i < CodeCachedRamCount; i++)
                        if ((long)table[page].mem32 == CodeCachedRamBacking[i])
                            icache = CodeCachedRamICache[i];
                    table[page].icache = (byte*)icache;
                }
                // The loads' one-lookup table: per 4 KB page, the backing's host address
                // minus the page's region base -- host = entry + vAddr -- for a page the plain
                // load path takes (mapped, ramType <= 0: cached or uncached RAM); 0 for any
                // other, which goes the whole MapEntry way.
                // In the range of VU0's register file, so a chain block (RBP = that base)
                // reads it with no 64-bit address load.
                if (FastLoadTable == null)
                    FastLoadTable = (long*)PX86.PS2Emulator.Memory.Vu0NearMemory.Alloc((nuint)table.Length * 8);
                for (int page = 0; page < table.Length; page++)
                    FastLoadTable[page] = FastLoadEntryFor(table, page);
                BuildFastStoreTable(table);
            }
        }
        // Process lifetime; the EE MapEntry table is only ever built at start-up.
        internal static long* FastLoadTable;

        // The stores' one-lookup table, the loads' twin: host = entry + vAddr for a page a
        // plain store may write with nothing else to do -- uncached RAM (no code cache: the
        // MapEntry path never tests one there), or cached RAM whose code page
        // (JITx86.CodePageTable's index, (vAddr - vBase) >> 12) no code was ever compiled in.
        // Any other page -- hardware, VU memory, unmapped, a code page -- is 0 and takes the
        // whole MapEntry path with its invalidation test. A page that gets code loses its
        // entries for good (ClearStorePagesForCode, from MarkCodePage) before any block it
        // holds runs; marks are never cleared, so neither are those zeros.
        internal static long* FastStoreTable;
        // Per code page: the cached-RAM virtual pages whose store entry it governs (CSR).
        private static int[] storePagesByCodePageStart;
        private static int[] storePagesByCodePage;
        private static readonly bool[] storeCodePageCleared = new bool[CodePageCount];

        private static void BuildFastStoreTable(PX86.PS2Emulator.Memory.TLB.MapEntry[] table)
        {
            if (FastStoreTable == null)
                FastStoreTable = (long*)PX86.PS2Emulator.Memory.Vu0NearMemory.Alloc((nuint)table.Length * 8);
            if (FastStoreTable == null)
                return;
            // The marks pages already carry (the same union EnsureCodePageTable seeds).
            bool[] marked = new bool[CodePageCount];
            if (CodePageTable != null)
                for (int i = 0; i < CodePageCount; i++)
                    marked[i] = CodePageTable[i] != 0;
            if (_ee != null && _ee.EE_RAM_JitCache != null)
                for (int w = 0; w < (int)(PX86.PS2Emulator.Memory.RAM.SIZE_EE / 4); w += 1024)
                    if (_ee.EE_RAM_JitCache[w].pageMayHoldCode) marked[(w >> 10) & (CodePageCount - 1)] = true;
            if (_ee != null && _ee.EE_EXPANSION_JitCache != null)
                for (int w = 0; w < (int)(PX86.PS2Emulator.Memory.RAM.SIZE_EE_EXPANSION_RAM / 4); w += 1024)
                    if (_ee.EE_EXPANSION_JitCache[w].pageMayHoldCode) marked[(w >> 10) & (CodePageCount - 1)] = true;

            int[] start = new int[CodePageCount + 1];
            for (int page = 0; page < table.Length; page++)
                if (table[page].mem32 != null && table[page].ramType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED)
                    start[StoreCodePageOf(table, page) + 1]++;
            for (int i = 0; i < CodePageCount; i++)
                start[i + 1] += start[i];
            int[] pages = new int[start[CodePageCount]];
            int[] fill = (int[])start.Clone();
            for (int page = 0; page < table.Length; page++)
            {
                long entry = 0;
                if (table[page].mem32 != null && table[page].ramType <= 0)
                    entry = (long)table[page].mem32 - table[page].vBase;
                if (table[page].mem32 != null && table[page].ramType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED)
                {
                    int code = StoreCodePageOf(table, page);
                    pages[fill[code]++] = page;
                    if (marked[code])
                        entry = 0;
                }
                FastStoreTable[page] = entry;
            }
            for (int i = 0; i < CodePageCount; i++)
                storeCodePageCleared[i] = marked[i];
            // The line marks, near the register base too; a page marked already has every
            // line marked (the lines its words were marked in are not known).
            if (CodeLineTable == null)
            {
                byte* lines = (byte*)PX86.PS2Emulator.Memory.Vu0NearMemory.Alloc((nuint)CodeLineCount);
                if (lines != null)
                {
                    for (int i = 0; i < CodePageCount; i++)
                        if (marked[i])
                            new Span<byte>(lines + i * 64, 64).Fill(1);
                    CodeLineTable = lines;
                }
            }
            storePagesByCodePageStart = start;
            storePagesByCodePage = pages;
        }

        // A page's load and store table entries as BuildFastStoreTable makes them (the debugger
        // restores a page it stops watching with these).
        internal static long FastLoadEntryFor(PX86.PS2Emulator.Memory.TLB.MapEntry[] table, int page) =>
            table[page].mem32 != null && table[page].ramType <= 0 ? (long)table[page].mem32 - table[page].vBase : 0;

        internal static long FastStoreEntryFor(PX86.PS2Emulator.Memory.TLB.MapEntry[] table, int page)
        {
            long entry = FastLoadEntryFor(table, page);
            if (entry != 0 && table[page].ramType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED &&
                storeCodePageCleared[StoreCodePageOf(table, page)])
                entry = 0;
            return entry;
        }

        private static int StoreCodePageOf(PX86.PS2Emulator.Memory.TLB.MapEntry[] table, int page) =>
            (int)((((uint)page << 12) - table[page].vBase) >> 12) & (CodePageCount - 1);

        // Code was compiled in this code page: its cached-RAM stores take the invalidating path.
        internal static void ClearStorePagesForCode(uint codePage)
        {
            if (FastStoreTable == null || storePagesByCodePage == null || storeCodePageCleared[codePage])
                return;
            storeCodePageCleared[codePage] = true;
            for (int i = storePagesByCodePageStart[codePage], end = storePagesByCodePageStart[codePage + 1]; i < end; i++)
                FastStoreTable[storePagesByCodePage[i]] = 0;
        }

        // Both tables off a chain block's RBP: what a memory run needs.
        internal static bool PointerTablesNear(out int loadDisp, out int storeDisp)
        {
            if (CodeCachedRamCount == 0)
                BindCodeCachedRams(_ee);
            storeDisp = 0;
            return FastLoadTableNear(out loadDisp) && FastStoreTableNear(out storeDisp);
        }

        private static bool FastStoreTableNear(out int disp)
        {
            long d = (long)FastStoreTable - (long)NativeVu0Registers;
            if (FastStoreTable != null && NativeVu0Registers != 0 && InNearReach(d))
            {
                disp = (int)d;
                return true;
            }
            disp = 0;
            return false;
        }

        // A single-use load (RDX = the address, checked): one table read gives the host
        // address. A page with no entry (hardware, unmapped) takes the MapEntry walk at the
        // end of the block, which comes back to the same direct load or goes on to the
        // special load.
        private static void EmitTableLoad(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, int bits, bool cop1)
        {
            // A merge load forms its aligned word address and lane shift in R11 and RCX; every
            // other load addresses the page as RCX + RDX.
            bool hostInRcx = bits > 0;
            X64Reg host = hostInRcx ? X64Reg.RCX : X64Reg.R11;
            X64Reg page = hostInRcx ? X64Reg.RCX : X64Reg.R10;
            X86BlockEmitter.EmitPageIndex(x, p, page, X64Reg.RDX);
            if (p.CompileMode == X86CompileMode.Chain && FastLoadTableNear(out int fastLoadDisp))
                x.Mov64BaseIndexScale8Disp32(host, X64Reg.RBP, page, fastLoadDisp);
            else
            {
                x.MovReg64Imm64(X64Reg.R11, (long)FastLoadTable);
                x.Mov64BaseIndexScale8(host, X64Reg.R11, page);
            }
            x.Test64RegReg(host, host);
            int walk = x.JzRel32Placeholder();
            if (!hostInRcx)
                x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);      // R11 + RCX = the host address
            int directLoadAt = x.Position;
            if (hostInRcx)
            {
                p.MemoryHostBase = X64Reg.RCX;
                p.MemoryHostOffset = X64Reg.RDX;
            }
            EmitAddFastMemoryAddress(x, bits);
            if (cop1) EmitFastLoadCop1(x, p, op.Ft);
            else EmitFastLoad(x, p, op.Rt, bits);
            p.MemoryHostBase = X64Reg.R11;
            p.MemoryHostOffset = X64Reg.RCX;
            int special = x.DeferredMemoryPathCount + 1;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                PendingCount = p.PendingCountCycles,
                Kind = 9, Entry = walk, Resume = directLoadAt, Reg = special, HostInRcx = hostInRcx,
                RamTypeReg = cop1 ? X64Reg.R9 : X64Reg.R8,
                Store = false, OpIndex = op.iIndex
            });
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                PendingCount = p.PendingCountCycles,
                Kind = (byte)(cop1 ? 3 : 2), Entry = 0, Resume = x.Position, HostInRcx = hostInRcx,
                Reg = cop1 ? op.Ft : op.Rt, Bits = bits, Store = false, OpIndex = op.iIndex,
                CacheHostPlusOne = cop1 ? 0 : GprCache.HostIndexOf(p, op.Rt) + 1,
                FastAt = !cop1 && InlineEeHwStorage(bits, store: false) ? directLoadAt : 0,
                WatchAt = !cop1 && bits > 0 ? directLoadAt : 0,
                WatchStopIndex = p.DelaySlotBranchIndex >= 0 ? p.DelaySlotBranchIndex : op.iIndex,
                WatchStopBack = p.DelaySlotBranchIndex >= 0 ? 1 : 0,
            });
        }

        // The rare path's R11 + RCX, where a table load's direct body expects it. No flags.
        private static void EmitHostForDirectLoad(X64Emitter x, bool hostInRcx)
        {
            if (!hostInRcx)
                return;
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.MovReg64Reg64(X64Reg.RCX, X64Reg.R11);
        }

        // A plain store (not a merge store), table first: a page with an entry is the store
        // and nothing else; one without takes the single-use MapEntry path exactly as before
        // (special store for hardware, invalidation test for cached RAM). Touches no base
        // lineage: later accesses through the same base resolve and seed it themselves.
        private static bool EmitTableStore(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, int bits, bool cop1)
        {
            if (CodeCachedRamCount == 0)
                BindCodeCachedRams(_ee);
            if (FastStoreTable == null)
                return false;
            
            if (op.Rs == 0)
                x.MovReg32Imm32(X64Reg.RDX, op.Imm);
            else
                GprCache.ReadAddress32(x, p, X64Reg.RDX, op.Rs, op.Imm);
            if (bits == 128)
                x.And32Imm(X64Reg.RDX, unchecked((int)0xFFFFFFF0u));
            int alignMask = cop1 ? 3 : MemoryAlignMask(bits);
            if (alignMask != 0)
            {
                if (op.Rs == 0)
                {
                    if ((op.Imm & alignMask) != 0)
                    {
                        X86BlockEmitter.EmitRetireCount(x, p, p.PendingCountCycles);
                        x.MovEaxImm32(EXC_AddressError_Store);
                        EmitMemoryExceptionExitShared(x, op.iIndex);
                        return true;
                    }
                }
                else if (!AddressAlignment.Proven(p, op.Rs, op.Imm, alignMask))
                {
                    AddressAlignment.Learn(p, op.Rs, op.Imm, alignMask);
                    x.Test32Imm(X64Reg.RDX, alignMask);
                    x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                    {
                        PendingCount = p.PendingCountCycles,
                        Kind = 4, Entry = x.JnzRel32Placeholder(), Store = true, OpIndex = op.iIndex
                    });
                }
            }

            // Ahead of the first path that leaves: they come back past the store.
            if (!cop1 && bits > 0 && bits <= 64)
                GprCache.KeepRead(x, p, op.Rt);
            X86BlockEmitter.EmitPageIndex(x, p, X64Reg.RCX, X64Reg.RDX);
            if (p.CompileMode == X86CompileMode.Chain && FastStoreTableNear(out int fastStoreDisp))
                x.Mov64BaseIndexScale8Disp32(X64Reg.RCX, X64Reg.RBP, X64Reg.RCX, fastStoreDisp);
            else
            {
                x.MovReg64Imm64(X64Reg.R11, (long)FastStoreTable);
                x.Mov64BaseIndexScale8(X64Reg.RCX, X64Reg.R11, X64Reg.RCX);
            }
            x.Test64RegReg(X64Reg.RCX, X64Reg.RCX);
            int walk = x.JzRel32Placeholder();
            p.MemoryHostBase = X64Reg.RCX;                    // RCX + RDX = the host address
            p.MemoryHostOffset = X64Reg.RDX;
            if (cop1) EmitFastStoreCop1(x, p, op.Ft);
            else EmitFastStore(x, p, op.Rt, bits);
            p.MemoryHostBase = X64Reg.R11;
            p.MemoryHostOffset = X64Reg.RCX;
            int resume = x.Position;
            int rs = op.Rs, rt = op.Rt, ft = op.Ft, opIndex = op.iIndex;
            short imm = op.Imm;
            int pendingCount = p.PendingCountCycles;
            int stopIndex = p.DelaySlotBranchIndex >= 0 ? p.DelaySlotBranchIndex : opIndex;
            byte stopBack = (byte)(p.DelaySlotBranchIndex >= 0 ? 1 : 0);
            // The page has no entry: the MapEntry store, after the block body.
            x.AddColdPath(walk, _ => EmitTableStoreMiss(x, p, rs, rt, ft, imm, bits, cop1, opIndex,
                pendingCount, stopIndex, stopBack, resume));
            p.StoreMapEntryInR10 = false;
            p.PendingMergeStore = false;
            return true;
        }

        // EmitTableStore's miss: the single-use MapEntry store, then back to resume. Emitted
        // once the block body is done, so nothing here may use the register cache as it
        // stands by then: the value comes from the GPR bank, which every write reaches.
        private static void EmitTableStoreMiss(X64Emitter x, X64RegPlan p, int rs, int rt, int ft, short imm, int bits,
            bool cop1, int opIndex, int pendingCount, int stopIndex, byte stopBack, int resume)
        {
            int savedPendingCount = p.PendingCountCycles;
            p.PendingCountCycles = pendingCount;
            GprCache.Clear(p);
            p.PendingMergeStore = false;
            p.StoreMapEntryInR10 = false;
            X64Reg ramTypeReg = cop1 ? X64Reg.R9 : X64Reg.R8;
            EmitResolveMapEntryAddressShared(x, p, true, opIndex, ramTypeReg, loadRamType: false);
            if (rs != 0)
                p.StoreMapEntryInR10 = true;
            int specialStore = EmitSpecialRamTypeJump(x, FoldedRamType, ramTypeReg);
            int fastStoreAt = x.Position;
            EmitAddFastMemoryAddress(x, bits);
            if (cop1) EmitFastStoreCop1(x, p, ft);
            else EmitFastStore(x, p, rt, bits);
            // Cached RAM (0) invalidates; uncached RAM (-1) does not. The store writes no flags.
            x.PatchRel32(x.JnzRel32Placeholder(), resume);
            EmitFastStoreInvalidation(x, p, bits, rs, imm);
            x.PatchRel32(x.JmpRel32Placeholder(), resume);
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                PendingCount = pendingCount,
                Kind = (byte)(cop1 ? 3 : 2), Entry = specialStore, ReloadRamType = true, Resume = resume,
                Reg = cop1 ? ft : rt, Bits = bits, Store = true, OpIndex = opIndex,
                FastAt = !cop1 && InlineEeHwStorage(bits, store: true) ? fastStoreAt : 0,
                WatchAt = !cop1 && bits > 0 ? fastStoreAt : 0,
                WatchStopIndex = stopIndex,
                WatchStopBack = stopBack,
            });
            p.StoreMapEntryInR10 = false;
            p.PendingCountCycles = savedPendingCount;
        }

        // The table's displacement from VU0's register base (a chain block's RBP), when
        // every entry is within disp32 reach of it.
        internal static bool FastLoadTableNear(out int disp)
        {
            long d = (long)FastLoadTable - (long)NativeVu0Registers;
            if (FastLoadTable != null && NativeVu0Registers != 0 && InNearReach(d))
            {
                disp = (int)d;
                return true;
            }
            disp = 0;
            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        // Returns the index of the reuse path's Kind 1 record when the op's common path
        // came through a reused base's range check: ramTypeReg is then NOT loaded (inside
        // the extent the page is plain RAM, cached or uncached), and the caller pairs its
        // special path with that record. -1: ramTypeReg holds the ramType as before.
        private static int EmitResolveMapEntryAddressCached(X64Emitter x, X64RegPlan p, int baseReg, bool store, int opIndex, X64Reg ramTypeReg, bool addrInRcx = false)
        {
            uint cacheBit = baseReg == 0 ? 0u : 1u << (baseReg & 31);
            // The caller predicted the range-check path; any other path takes RDX as before.
            bool rangePath = (p.MemoryResolveCacheMask & cacheBit) != 0 &&
                             (!p.MemoryReuseStraightLine || p.MemoryBaseCompileSeen(baseReg));
            if (addrInRcx && !rangePath)
            {
                x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                addrInRcx = false;
            }
            if ((p.MemoryResolveCacheMask & cacheBit) == 0)
            {
                // A plain (not merge) access tests ramType in the MapEntry: its register is
                // loaded only on the special path (Kind 2/3 ReloadRamType). Merge stores
                // re-test it after their shifts take R10.
                bool fold = !p.PendingMergeStore;
                EmitResolveMapEntryAddressShared(x, p, store, opIndex, ramTypeReg, loadRamType: !fold);
                // A single-use store reads its ICache backing straight from the MapEntry,
                // still in R10 when the invalidation test runs (plain stores only: a merge
                // store's shifts take R10). Merge stores seed the slot as before.
                if (store && baseReg != 0)
                {
                    if (p.PendingMergeStore)
                        EmitSeedResolvedICacheBase(x, baseReg);
                    else
                        p.StoreMapEntryInR10 = true;
                }
                return fold ? FoldedRamType : -1;
            }

            bool previouslyResolved = p.NoteMemoryBaseCompileAccess(baseReg);
            if (previouslyResolved)
                MemoryBaseReuseCompileCount++;

            // A linear block has one entry and executes its first access through this
            // lineage unconditionally. Seed directly on that access: the ordinary
            // cached path would always miss the freshly zeroed slot and jump to a
            // footer. Later accesses still perform the authoritative range check.
            if (p.MemoryReuseStraightLine && !previouslyResolved)
            {
                EmitResolveMapEntryAddressShared(x, p, store, opIndex, ramTypeReg);
                EmitSeedResolvedMemoryBase(x, baseReg, ramTypeReg, (p.MemoryStoreBaseMask & cacheBit) != 0);
                return -1;
            }

            // Try resolved frame-local state first. A zero extent means this runtime CFG
            // path has not seeded the base yet: no offset is below it, so the one range
            // check below sends an unseeded base to the resolver too. Architectural base
            // replacement clears the extent; self immediate pointer walks preserve it.
            X86BlockEmitter.LoadResolvedMem32(x, baseReg, X64Reg.R11);
            if (!addrInRcx)
                x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.Sub32(X64Reg.RCX, X86BlockEmitter.FrameBase,
                X86BlockEmitter.LocalResolvedVBaseBaseRsp + ((baseReg & 31) * X86BlockEmitter.LocalResolvedVBaseStride));
            // Unsigned (vAddr - vBase) must still be inside the resolved MapEntry.
            // Across a RAM/MMIO or alias boundary resolve the new authoritative entry.
            x.Cmp32(X64Reg.RCX, X86BlockEmitter.FrameBase,
                X86BlockEmitter.LocalResolvedSizeBaseRsp + ((baseReg & 31) * X86BlockEmitter.LocalResolvedSizeStride));
            int outOfRange = x.JaeRel32Placeholder();

            // First use on this runtime path (or a page the plain path does not take):
            // resolve and seed at the end of the block, then come back here with the same
            // registers the seeded path leaves, or go on to the op's special path.
            int k1 = x.DeferredMemoryPathCount;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                    PendingCount = p.PendingCountCycles,
                Kind = 1, Entry = outOfRange, Resume = x.Position,
                Reg = baseReg, RamTypeReg = ramTypeReg, Store = store, OpIndex = opIndex,
                AddrInRcx = addrInRcx
            });
            return k1;
        }

        // The op's special path (just recorded, at index special) is entered from the
        // Kind 1 resolve at k1 rather than from an inline ramType test.
        private static void PairSpecialWithResolve(X64Emitter x, int k1, int special)
        {
            X64Emitter.DeferredMemoryPath d = x.DeferredMemoryPaths[k1];
            d.SpecialPlusOne = special + 1;
            x.DeferredMemoryPaths[k1] = d;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitResolveMapEntryAddressShared(X64Emitter x, X64RegPlan p, bool store, int opIndex, X64Reg ramTypeReg, bool loadRamType = true)
        {
            // Hot TLB resolve is emitted inline.  Successful mapped accesses fall straight
            // through into the load/store with:
            //   R10 = MapEntry*
            //   R11 = mem32
            //   RCX = pAddr
            // Only the exceptional branches leave the hot path and use the one shared
            // block-local exception footer.  This removes CALL/RET + success-status
            // materialization/testing from every normal TLB-backed access.
            X86BlockEmitter.EmitPageIndex(x, p, X64Reg.R10, X64Reg.RDX);
            EmitScaleTlbMapIndex(x, X64Reg.R10);
            // Host TLB table storage is a mandatory JIT invariant. Native EE code is
            // emitted only for a fully initialized machine, so never null-test the table
            // base in the guest hot path. Chain mode already pins it permanently in R13.
            if (p.CompileMode == X86CompileMode.Chain)
                X86BlockEmitter.EmitAddTlbMapBase(x, X64Reg.R10);
            else
            {
                X86BlockEmitter.LoadTlbMapTablePtr(x, p, X64Reg.R11);
                x.Add64RegReg(X64Reg.R10, X64Reg.R11);
            }
            x.Mov64(X64Reg.R11, X64Reg.R10, TlbMapEntryMem32Offset);
            if (!UnmappedTyped)
            {
                x.Test64RegReg(X64Reg.R11, X64Reg.R11);
                // Unmapped page: the bus error exits from the end of the block.
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                        PendingCount = p.PendingCountCycles,
                    Kind = 6, Entry = x.JzRel32Placeholder(), Store = store, OpIndex = opIndex
                });
            }
            // Otherwise an unmapped page carries RAM_TYPE_UNMAPPED: the caller's ramType test
            // sends it to the rare path, which raises the same bus error (EmitUnmappedBusError).

            // A populated fast-map entry is authoritative. mem32 == null is the only
            // failed-translation sentinel; once mapped, pAddr is simply vAddr - vBase.
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.Sub32(X64Reg.RCX, X64Reg.R10, TlbMapEntryVBaseOffset);
            if (loadRamType)
                x.Mov32(ramTypeReg, X64Reg.R10, TlbMapEntryRamTypeOffset);
        }

        // EmitResolveMapEntryAddressCached's result for a single-use access whose caller
        // tests ramType straight in the MapEntry (R10): the register is not loaded.
        private const int FoldedRamType = -2;

        // The op's jump to its special (hardware) path: ramType in its register, or for a
        // folded single-use resolve compared in the MapEntry itself (one instruction).
        private static int EmitSpecialRamTypeJump(X64Emitter x, int reuse, X64Reg ramTypeReg)
        {
            if (reuse == FoldedRamType)
                x.CmpMem32Imm8(X64Reg.R10, TlbMapEntryRamTypeOffset, (sbyte)PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
            else
                x.Cmp32Imm(ramTypeReg, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
            return x.JgRel32Placeholder();
        }

        // The rarely-run memory paths recorded by this block's ops, each generated with
        // the values its op recorded and ending in a jump back to where that op's common
        // path continues. Placed after the block's exits, where nothing falls into them.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitDeferredMemoryPaths(X64Emitter x, X64RegPlan p)
        {
            // COUNT: a memory op's common path leaves its own and the earlier pending
            // cycles in the batch. Each rare path adds exactly the cycles pending at the op
            // (d.PendingCount) before anything that observes COUNT -- a hardware handler,
            // the invalidation call, an exception exit -- so the observer sees the value it
            // would see with every earlier instruction retired one by one, and takes them
            // back off where it rejoins the common path.
            int savedPendingCount = p.PendingCountCycles;
            for (int i = 0; i < x.DeferredMemoryPathCount; i++)
            {
                X64Emitter.DeferredMemoryPath d = x.DeferredMemoryPaths[i];
                if (d.Kind == 9)
                {
                    // A fast load's page had no table entry: the MapEntry walk, then the direct
                    // load (cached / uncached RAM) or the special load that follows this path.
                    x.PatchRel32(d.Entry, x.Position);
                    p.PendingCountCycles = d.PendingCount;
                    EmitResolveMapEntryAddressShared(x, p, false, d.OpIndex, d.RamTypeReg);
                    x.Cmp32Imm(d.RamTypeReg, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
                    int special = x.JgRel32Placeholder();
                    EmitHostForDirectLoad(x, d.HostInRcx);
                    x.PatchRel32(x.JmpRel32Placeholder(), d.Resume);
                    // The paired special load (index d.Reg) is emitted right after this one.
                    X64Emitter.DeferredMemoryPath k2 = x.DeferredMemoryPaths[d.Reg];
                    k2.Entry = special;
                    x.DeferredMemoryPaths[d.Reg] = k2;
                    continue;
                }
                x.PatchRel32(d.Entry, x.Position);
                if (d.Kind == 1 && d.Entry1 != 0)
                    x.PatchRel32(d.Entry1, x.Position);
                p.PendingCountCycles = d.PendingCount;
                if (d.Kind == 4)
                {
                    X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
                    x.MovEaxImm32(d.Store ? EXC_AddressError_Store : EXC_AddressError_LoadFetch);
                    EmitMemoryExceptionExitShared(x, d.OpIndex);
                    continue;
                }
                if (d.Kind == 11)
                {
                    EmitCop2WatchPath(x, p, d);
                    continue;
                }
                if (d.Kind == 6)
                {
                    X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
                    x.MovMem32(p.GPrBase, X64RegPlan.CprBankOffset + (8 * 4), X64Reg.RDX);
                    x.MovEaxImm32(EXC_BusError_Data);
                    EmitMemoryExceptionExitShared(x, d.OpIndex);
                    continue;
                }
                if (d.Kind == 7)
                {
                    // Register-jump target not in main RAM (R11 = its backing, RuntimeState
                    // in RegisterJumpRunStateReg): ROM0 or expansion RAM selects that cache,
                    // as the interpreter's Position does; anything else is the address
                    // error the jump always raised.
                    X64Reg runState = X86BlockBuilder.RegisterJumpRunStateReg(p);
                    x.MovReg64Imm64(p.T1, (long)PX86.PS2Emulator.Memory.RAM.ROM0);
                    x.Cmp64RegReg(X64Reg.R11, p.T1);
                    int notRom = x.JnzRel32Placeholder();
                    x.MovMem8Imm8(runState, X86BlockEmitter.RunStateNewRamOffset, 0);
                    int romBack = x.JmpRel32Placeholder();
                    x.PatchRel32(romBack, d.Resume);
                    x.PatchRel32(notRom, x.Position);
                    x.MovReg64Imm64(p.T1, (long)PX86.PS2Emulator.Memory.RAM.EE_EXPANSION_RAM);
                    x.Cmp64RegReg(X64Reg.R11, p.T1);
                    int notExpansion = x.JnzRel32Placeholder();
                    x.MovMem8Imm8(runState, X86BlockEmitter.RunStateNewRamOffset, 2);
                    int expansionBack = x.JmpRel32Placeholder();
                    x.PatchRel32(expansionBack, d.Resume);
                    x.PatchRel32(notExpansion, x.Position);
                    X86BlockEmitter.EmitExceptionStateBlock(x, p, d.OpIndex);
                    x.MovEaxImm32(EXC_AddressError_LoadFetch);
                    X86BlockEmitter.EmitReturnEaxBlock(x, p);
                    continue;
                }
                if (d.Kind == 8)
                {
                    // Register-jump target not word aligned: the address error it always raised.
                    X86BlockEmitter.EmitExceptionStateBlock(x, p, d.OpIndex);
                    x.MovEaxImm32(EXC_AddressError_LoadFetch);
                    X86BlockEmitter.EmitReturnEaxBlock(x, p);
                    continue;
                }
                if (d.Kind == 1)
                {
                    if (d.AddrInRcx)
                    {
                        x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                        x.Add32(X64Reg.RDX, X86BlockEmitter.FrameBase,
                            X86BlockEmitter.LocalResolvedVBaseBaseRsp + ((d.Reg & 31) * X86BlockEmitter.LocalResolvedVBaseStride));
                    }
                    EmitResolveMapEntryAddressShared(x, p, d.Store, d.OpIndex, d.RamTypeReg);
                    EmitSeedResolvedMemoryBase(x, d.Reg, d.RamTypeReg, (p.MemoryStoreBaseMask & (1u << d.Reg)) != 0);
                    if (d.SpecialPlusOne != 0)
                    {
                        // The op's common path no longer tests ramType: a page it does not
                        // take goes on to its special path from here (emitted after this one).
                        x.Cmp32Imm(d.RamTypeReg, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
                        X64Emitter.DeferredMemoryPath sp = x.DeferredMemoryPaths[d.SpecialPlusOne - 1];
                        sp.Entry = x.JgRel32Placeholder();
                        x.DeferredMemoryPaths[d.SpecialPlusOne - 1] = sp;
                    }
                }
                else if (d.Kind == 2)
                {
                    if (d.ReloadRamType)
                        x.Mov32(X64Reg.R8, X64Reg.R10, TlbMapEntryRamTypeOffset);
                    EmitUnmappedBusError(x, p, X64Reg.R8, d);
                    if (d.WatchAt != 0)
                        EmitWatchShortcut(x, p, d);
                    EmitWatchedAddressForFooter(x, X64Reg.R8);
                    if (d.FastAt != 0)
                        EmitEeHwStorageShortcut(x, d.FastAt, d.Store, d.HostInRcx);
                    X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
                    EmitSlowMemoryCallShared(x, p, d.Reg, d.Bits, d.Store, d.OpIndex, d);
                    MemoryRuns.EmitDropPointers(x, d.LivePointers);
                    X86BlockEmitter.EmitRetireCount(x, p, -d.PendingCount);
                    // The handler wrote Rt to the bank only; the host register the fast
                    // path filled for it is brought level before rejoining.
                    if (d.CacheHostPlusOne != 0)
                        x.Mov64(GprCache.Hosts[d.CacheHostPlusOne - 1], p.GPrBase, GprOff(d.Reg));
                }
                else if (d.Kind == 3)
                {
                    if (d.ReloadRamType)
                        x.Mov32(X64Reg.R9, X64Reg.R10, TlbMapEntryRamTypeOffset);
                    EmitUnmappedBusError(x, p, X64Reg.R9, d);
                    EmitWatchedAddressForFooter(x, X64Reg.R9);
                    X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
                    EmitSlowCop1MemoryCallShared(x, p, d.Reg, d.Store, d.OpIndex, d);
                    MemoryRuns.EmitDropPointers(x, d.LivePointers);
                    X86BlockEmitter.EmitRetireCount(x, p, -d.PendingCount);
                }
                else
                {
                    // Kind 5: every written word's cacheValid test lands here.
                    if (d.Entry1 != 0) x.PatchRel32(d.Entry1, x.Position);
                    if (d.Entry2 != 0) x.PatchRel32(d.Entry2, x.Position);
                    if (d.Entry3 != 0) x.PatchRel32(d.Entry3, x.Position);
                    X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
                    for (int w = 0; w < d.Bits; w++)
                    {
                        X86BlockEmitter.EmitNativeInvalidationCall(x);
                        if (w + 1 < d.Bits)
                            x.Add32Imm(X64Reg.RCX, 1);
                    }
                    X86BlockEmitter.EmitRetireCount(x, p, -d.PendingCount);
                }
                int back = x.JmpRel32Placeholder();
                x.PatchRel32(back, d.Resume);
            }
            x.DeferredMemoryPathCount = 0;
            p.PendingCountCycles = savedPendingCount;
        }

        // The EE table types unmapped pages (TLB.RAM_TYPE_UNMAPPED); read from the bound EE's table.
        private static bool UnmappedTyped => _ee != null && _ee.tlb != null;

        // In a rare path entered on ramType > CACHED: an unmapped page raises exactly what the
        // resolver's own null test raised (Kind 6). RDX is still the virtual address.
        private static void EmitUnmappedBusError(X64Emitter x, X64RegPlan p, X64Reg ramTypeReg, X64Emitter.DeferredMemoryPath d)
        {
            if (!UnmappedTyped)
                return;
            x.Cmp32Imm(ramTypeReg, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_UNMAPPED);
            int mapped = x.JnzRel32Placeholder();
            X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
            x.MovMem32(p.GPrBase, X64RegPlan.CprBankOffset + (8 * 4), X64Reg.RDX);
            x.MovEaxImm32(EXC_BusError_Data);
            EmitMemoryExceptionExitShared(x, d.OpIndex);
            x.PatchRel32(mapped, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitSharedMemoryFooters(X64Emitter x, X64RegPlan p)
        {
            EmitSharedResolverFooter(x, p, false);
            EmitSharedResolverFooter(x, p, true);
            EmitSharedSlowMemoryWidthFooters(x, p, false);
            EmitSharedSlowMemoryWidthFooters(x, p, true);
            EmitSharedSlowCop1Footer(x, p, false);
            EmitSharedSlowCop1Footer(x, p, true);
            EmitSharedMemoryExceptionFooter(x, p);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitMemoryExceptionExitShared(X64Emitter x, int opIndex)
        {
            // EAX already contains the negative EE exception code. Pass only the
            // instruction-specific state needed by the one shared block-local footer.
            x.MovReg32Imm32(X64Reg.R8, opIndex);
            int patch = x.JmpRel32Placeholder();
            x.MemoryExceptionJumpPatches.Add(patch);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSharedMemoryExceptionFooter(X64Emitter x, X64RegPlan p)
        {
            if (x.MemoryExceptionJumpPatches.Count == 0)
                return;

            PatchCallsToHere(x, x.MemoryExceptionJumpPatches);

            // R8D = faulting instruction index, EAX = negative EE exception code.
            X86BlockEmitter.LoadRunStatePtr(x, p, X64Reg.R10);
            if (p.CompileMode == X86CompileMode.Chain)
                x.MovMem32(X64Reg.R10, RunStateGlobalIndexOffset, X64Reg.R8);
            else
                x.MovMem32(X64Reg.R10, RunStateNextPcIndexOffset, X64Reg.R8);
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RAX);
            X86BlockEmitter.EmitCommitCycles(x, p);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
            X86BlockEmitter.EmitReturnEaxBlock(x, p);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void PatchCallsToHere(X64Emitter x, X64Emitter.IntPatchBuffer patches)
        {
            if (patches.Count == 0)
                return;
            int label = x.Position;
            for (int i = 0; i < patches.Count; i++)
                x.PatchRel32(patches[i], label);
            patches.Clear();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSharedResolverFooter(X64Emitter x, X64RegPlan p, bool store)
        {
            X64Emitter.IntPatchBuffer patches =
                store ? x.MemoryResolveStoreCallPatches : x.MemoryResolveLoadCallPatches;
            if (patches.Count == 0)
                return;

            PatchCallsToHere(x, patches);

            // RDX is the original vAddr. Return:
            //   EAX = 0 on success, negative EE exception code on failure
            //   R10 = MapEntry*
            //   R11 = mem32
            //   RCX = pAddr
            X86BlockEmitter.EmitPageIndex(x, p, X64Reg.R10, X64Reg.RDX);
            EmitScaleTlbMapIndex(x, X64Reg.R10);
            // Same mandatory host-table invariant as the inline resolver: only the
            // resolved guest MapEntry can represent an unmapped access.
            if (p.CompileMode == X86CompileMode.Chain)
                X86BlockEmitter.EmitAddTlbMapBase(x, X64Reg.R10);
            else
            {
                X86BlockEmitter.LoadTlbMapTablePtrFromFooter(x, p, X64Reg.R11);
                x.Add64RegReg(X64Reg.R10, X64Reg.R11);
            }

            x.Mov64(X64Reg.R11, X64Reg.R10, TlbMapEntryMem32Offset);
            x.Test64RegReg(X64Reg.R11, X64Reg.R11);
            int mapped = x.JnzRel32Placeholder();
            // Unmapped page -- the actual "bus error" case. Same BadVAddr publish.
            x.MovMem32(p.GPrBase, X64RegPlan.CprBankOffset + (8 * 4), X64Reg.RDX);
            x.MovEaxImm32(EXC_BusError_Data);
            x.Ret();
            x.PatchRel32(mapped, x.Position);

            // A populated fast-map entry is authoritative. mem32 == null is the only
            // failed-translation sentinel; once mapped, pAddr is simply vAddr - vBase.
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.Sub32(X64Reg.RCX, X64Reg.R10, TlbMapEntryVBaseOffset);

            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            x.Ret();
        }

        private readonly struct SpecialMemoryTarget
        {
            internal readonly int Bits;
            internal readonly long Pointer;
            internal SpecialMemoryTarget(int bits, IntPtr pointer) { Bits = bits; Pointer = pointer.ToInt64(); }
        }

        private readonly struct SpecialMemoryRegion
        {
            internal readonly int RamType;
            internal readonly SpecialMemoryTarget[] Targets;
            internal SpecialMemoryRegion(int ramType, params SpecialMemoryTarget[] targets) { RamType = ramType; Targets = targets; }
        }

        private static readonly SpecialMemoryRegion[] StoreSpecialMemoryRegions =
        {
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_EE_HW,
                new SpecialMemoryTarget(8, NativeEeHwStore8Ptr), new SpecialMemoryTarget(16, NativeEeHwStore16Ptr),
                new SpecialMemoryTarget(32, NativeEeHwStore32Ptr), new SpecialMemoryTarget(64, NativeEeHwStore64Ptr),
                new SpecialMemoryTarget(128, NativeEeHwStore128Ptr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW,
                new SpecialMemoryTarget(8, NativeIopHwStore8Ptr), new SpecialMemoryTarget(16, NativeIopHwStore16Ptr),
                new SpecialMemoryTarget(32, NativeIopHwStore32Ptr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CDVD,
                new SpecialMemoryTarget(8, NativeCdvdStore8Ptr), new SpecialMemoryTarget(16, NativeCdvdStore16Ptr),
                new SpecialMemoryTarget(32, NativeCdvdStore32Ptr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_GS,
                new SpecialMemoryTarget(8, IntPtr.Zero), new SpecialMemoryTarget(16, IntPtr.Zero),
                new SpecialMemoryTarget(32, NativeGsStore32Ptr), new SpecialMemoryTarget(64, NativeGsStore64Ptr),
                new SpecialMemoryTarget(128, NativeGsStore128Ptr), new SpecialMemoryTarget(-32, IntPtr.Zero),
                new SpecialMemoryTarget(-33, IntPtr.Zero), new SpecialMemoryTarget(-64, IntPtr.Zero),
                new SpecialMemoryTarget(-65, IntPtr.Zero)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_HLE,
                new SpecialMemoryTarget(8, NativeHleStorePtr), new SpecialMemoryTarget(16, NativeHleStorePtr),
                new SpecialMemoryTarget(32, NativeHleStorePtr), new SpecialMemoryTarget(64, NativeHleStorePtr),
                new SpecialMemoryTarget(128, NativeHleStorePtr), new SpecialMemoryTarget(-32, NativeHleStorePtr),
                new SpecialMemoryTarget(-33, NativeHleStorePtr), new SpecialMemoryTarget(-64, NativeHleStorePtr),
                new SpecialMemoryTarget(-65, NativeHleStorePtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_CODE,
                new SpecialMemoryTarget(8, NativeVu0CodeStorePtr), new SpecialMemoryTarget(16, NativeVu0CodeStorePtr),
                new SpecialMemoryTarget(32, NativeVu0CodeStorePtr), new SpecialMemoryTarget(64, NativeVu0CodeStorePtr),
                new SpecialMemoryTarget(128, NativeVu0CodeStorePtr), new SpecialMemoryTarget(-32, NativeVu0CodeStorePtr),
                new SpecialMemoryTarget(-33, NativeVu0CodeStorePtr), new SpecialMemoryTarget(-64, NativeVu0CodeStorePtr),
                new SpecialMemoryTarget(-65, NativeVu0CodeStorePtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU1_CODE,
                new SpecialMemoryTarget(8, NativeVu1CodeStorePtr), new SpecialMemoryTarget(16, NativeVu1CodeStorePtr),
                new SpecialMemoryTarget(32, NativeVu1CodeStorePtr), new SpecialMemoryTarget(64, NativeVu1CodeStorePtr),
                new SpecialMemoryTarget(128, NativeVu1CodeStorePtr), new SpecialMemoryTarget(-32, NativeVu1CodeStorePtr),
                new SpecialMemoryTarget(-33, NativeVu1CodeStorePtr), new SpecialMemoryTarget(-64, NativeVu1CodeStorePtr),
                new SpecialMemoryTarget(-65, NativeVu1CodeStorePtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_DATA,
                new SpecialMemoryTarget(8, NativeVu0DataStorePtr), new SpecialMemoryTarget(16, NativeVu0DataStorePtr),
                new SpecialMemoryTarget(32, NativeVu0DataStorePtr), new SpecialMemoryTarget(64, NativeVu0DataStorePtr),
                new SpecialMemoryTarget(128, NativeVu0DataStorePtr), new SpecialMemoryTarget(-32, NativeVu0DataStorePtr),
                new SpecialMemoryTarget(-33, NativeVu0DataStorePtr), new SpecialMemoryTarget(-64, NativeVu0DataStorePtr),
                new SpecialMemoryTarget(-65, NativeVu0DataStorePtr))
        };

        private static readonly SpecialMemoryRegion[] LoadSpecialMemoryRegions =
        {
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_EE_HW,
                new SpecialMemoryTarget(8, NativeEeHwLoad8SPtr), new SpecialMemoryTarget(9, NativeEeHwLoad8UPtr),
                new SpecialMemoryTarget(16, NativeEeHwLoad16SPtr), new SpecialMemoryTarget(17, NativeEeHwLoad16UPtr),
                new SpecialMemoryTarget(32, NativeEeHwLoad32SPtr), new SpecialMemoryTarget(33, NativeEeHwLoad32UPtr),
                new SpecialMemoryTarget(-32, NativeEeHwLoadLwlPtr), new SpecialMemoryTarget(-33, NativeEeHwLoadLwrPtr),
                new SpecialMemoryTarget(64, NativeEeHwLoad64Ptr), new SpecialMemoryTarget(-64, NativeEeHwLoadLdlPtr),
                new SpecialMemoryTarget(-65, NativeEeHwLoadLdrPtr), new SpecialMemoryTarget(128, NativeEeHwLoad128Ptr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW,
                new SpecialMemoryTarget(8, NativeIopHwLoad8SPtr), new SpecialMemoryTarget(9, NativeIopHwLoad8UPtr),
                new SpecialMemoryTarget(16, NativeIopHwLoad16SPtr), new SpecialMemoryTarget(17, NativeIopHwLoad16UPtr),
                new SpecialMemoryTarget(32, NativeIopHwLoad32SPtr), new SpecialMemoryTarget(33, NativeIopHwLoad32UPtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CDVD,
                new SpecialMemoryTarget(8, NativeCdvdLoad8SPtr), new SpecialMemoryTarget(9, NativeCdvdLoad8UPtr),
                new SpecialMemoryTarget(16, NativeCdvdLoad16SPtr), new SpecialMemoryTarget(17, NativeCdvdLoad16UPtr),
                new SpecialMemoryTarget(32, NativeCdvdLoad32SPtr), new SpecialMemoryTarget(33, NativeCdvdLoad32UPtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_GS,
                new SpecialMemoryTarget(8, NativeGsLoad8SPtr), new SpecialMemoryTarget(9, NativeGsLoad8UPtr),
                new SpecialMemoryTarget(16, NativeGsLoad16SPtr), new SpecialMemoryTarget(17, NativeGsLoad16UPtr),
                new SpecialMemoryTarget(32, NativeGsLoad32SPtr), new SpecialMemoryTarget(33, NativeGsLoad32UPtr),
                new SpecialMemoryTarget(-32, NativeGsLoadLwlPtr), new SpecialMemoryTarget(-33, NativeGsLoadLwrPtr),
                new SpecialMemoryTarget(64, NativeGsLoad64Ptr), new SpecialMemoryTarget(-64, NativeGsLoadLdlPtr),
                new SpecialMemoryTarget(-65, NativeGsLoadLdrPtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_HLE,
                new SpecialMemoryTarget(8, NativeHleLoadPtr), new SpecialMemoryTarget(9, NativeHleLoadPtr),
                new SpecialMemoryTarget(16, NativeHleLoadPtr), new SpecialMemoryTarget(17, NativeHleLoadPtr),
                new SpecialMemoryTarget(32, NativeHleLoadPtr), new SpecialMemoryTarget(33, NativeHleLoadPtr),
                new SpecialMemoryTarget(-32, NativeHleLoadPtr), new SpecialMemoryTarget(-33, NativeHleLoadPtr),
                new SpecialMemoryTarget(64, NativeHleLoadPtr), new SpecialMemoryTarget(-64, NativeHleLoadPtr),
                new SpecialMemoryTarget(-65, NativeHleLoadPtr), new SpecialMemoryTarget(128, NativeHleLoadPtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_CODE,
                new SpecialMemoryTarget(8, NativeVu0CodeLoadPtr), new SpecialMemoryTarget(9, NativeVu0CodeLoadPtr),
                new SpecialMemoryTarget(16, NativeVu0CodeLoadPtr), new SpecialMemoryTarget(17, NativeVu0CodeLoadPtr),
                new SpecialMemoryTarget(32, NativeVu0CodeLoadPtr), new SpecialMemoryTarget(33, NativeVu0CodeLoadPtr),
                new SpecialMemoryTarget(-32, NativeVu0CodeLoadPtr), new SpecialMemoryTarget(-33, NativeVu0CodeLoadPtr),
                new SpecialMemoryTarget(64, NativeVu0CodeLoadPtr), new SpecialMemoryTarget(-64, NativeVu0CodeLoadPtr),
                new SpecialMemoryTarget(-65, NativeVu0CodeLoadPtr), new SpecialMemoryTarget(128, NativeVu0CodeLoadPtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU1_CODE,
                new SpecialMemoryTarget(8, NativeVu1CodeLoadPtr), new SpecialMemoryTarget(9, NativeVu1CodeLoadPtr),
                new SpecialMemoryTarget(16, NativeVu1CodeLoadPtr), new SpecialMemoryTarget(17, NativeVu1CodeLoadPtr),
                new SpecialMemoryTarget(32, NativeVu1CodeLoadPtr), new SpecialMemoryTarget(33, NativeVu1CodeLoadPtr),
                new SpecialMemoryTarget(-32, NativeVu1CodeLoadPtr), new SpecialMemoryTarget(-33, NativeVu1CodeLoadPtr),
                new SpecialMemoryTarget(64, NativeVu1CodeLoadPtr), new SpecialMemoryTarget(-64, NativeVu1CodeLoadPtr),
                new SpecialMemoryTarget(-65, NativeVu1CodeLoadPtr), new SpecialMemoryTarget(128, NativeVu1CodeLoadPtr)),
            new SpecialMemoryRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_DATA,
                new SpecialMemoryTarget(8, NativeVu0DataLoadPtr), new SpecialMemoryTarget(9, NativeVu0DataLoadPtr),
                new SpecialMemoryTarget(16, NativeVu0DataLoadPtr), new SpecialMemoryTarget(17, NativeVu0DataLoadPtr),
                new SpecialMemoryTarget(32, NativeVu0DataLoadPtr), new SpecialMemoryTarget(33, NativeVu0DataLoadPtr),
                new SpecialMemoryTarget(-32, NativeVu0DataLoadPtr), new SpecialMemoryTarget(-33, NativeVu0DataLoadPtr),
                new SpecialMemoryTarget(64, NativeVu0DataLoadPtr), new SpecialMemoryTarget(-64, NativeVu0DataLoadPtr),
                new SpecialMemoryTarget(-65, NativeVu0DataLoadPtr), new SpecialMemoryTarget(128, NativeVu0DataLoadPtr))
        };

        // The regions plus the watched types, whose target re-translates the virtual address it
        // is given (EmitWatchedAddressForFooter). Last, so they cost the others nothing.
        private static SpecialMemoryRegion WatchRegion(int ramType, IntPtr target, int[] widths) =>
            new(ramType, widths.Select(bits => new SpecialMemoryTarget(bits, target)).ToArray());
        private static readonly int[] WatchLoadWidths = [8, 9, 16, 17, 32, 33, 64, 128, -32, -33, -64, -65];
        private static readonly int[] WatchStoreWidths = [8, 16, 32, 64, 128, -32, -33, -64, -65];
        private static readonly SpecialMemoryRegion[] StoreWatchMemoryRegions = [.. StoreSpecialMemoryRegions,
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED, NativeWatchStorePtr, WatchStoreWidths),
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_UNCACHED, NativeWatchStorePtr, WatchStoreWidths),
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_SPECIAL, NativeWatchStorePtr, WatchStoreWidths),
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_DOWNLOAD, NativeWatchStorePtr, WatchStoreWidths)];
        private static readonly SpecialMemoryRegion[] LoadWatchMemoryRegions = [.. LoadSpecialMemoryRegions,
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED, NativeWatchLoadPtr, WatchLoadWidths),
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_UNCACHED, NativeWatchLoadPtr, WatchLoadWidths),
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_SPECIAL, NativeWatchLoadPtr, WatchLoadWidths),
            WatchRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_DOWNLOAD, NativeWatchLoadPtr, WatchLoadWidths)];


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitDirectHardwareTarget(X64Emitter x, X64RegPlan p, long pointer)
        {
            if (pointer == 0)
            {
                // Architecturally ignored store: return success directly from native x86.
                x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                x.Ret();
                return;
            }

            // This is a normal block footer: the guest load/store site CALLs here,
            // this footer CALLs the managed hardware target, then RET returns to the
            // guest continuation. Do not remove, relocate, or synthesize either return
            // address. Reserve the Win64 32-byte home area plus 8 bytes to restore
            // 16-byte call-site alignment while the footer's own return address remains
            // on the native stack.
            if (p.CompileMode == X86CompileMode.Chain)
                X86BlockEmitter.EmitPublishChainCount(x, p);
            x.SubRspImm32(40);
            x.MovReg64Imm64(X64Reg.RAX, pointer);
            x.CallReg(X64Reg.RAX);
            // .NET code may return with the upper vector halves in use (X64Emitter.Vzeroupper).
            x.Vzeroupper();
            x.AddRspImm32(40);
            if (p.CompileMode == X86CompileMode.Chain)
                X86BlockEmitter.EmitReloadChainCount(x, p);
            x.Ret();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSpecialMemoryRegion(X64Emitter x, X64RegPlan p, SpecialMemoryRegion region, bool store)
        {
            Span<int> widthPatches = stackalloc int[region.Targets.Length];
            for (int i = 0; i < region.Targets.Length; i++)
            {
                x.Cmp32Imm(X64Reg.R9, region.Targets[i].Bits);
                widthPatches[i] = x.JeRel32Placeholder();
            }
            x.MovEaxImm32(EXC_BusError_Data);
            x.Ret();
            for (int i = 0; i < region.Targets.Length; i++)
            {
                x.PatchRel32(widthPatches[i], x.Position);

                // Direct native emission, or the managed thunk. Read while compiling:
                // x86Mode off, or a module with no native entry yet, emits exactly what
                // this footer has always emitted.
                if (region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_EE_HW &&
                    _ee != null && _ee.tlb != null && _ee.tlb.x86Mode)
                {
                    long direct = store
                        ? (long)_ee.tlb.HWx86_Write_EE
                        : (long)_ee.tlb.HWx86_Read_EE;
                    if (direct != 0)
                    {
                        // Native TLB handler uses the same footer ABI and RETs directly
                        // to the guest continuation already on the stack. In chain mode
                        // R15D is the authoritative EE COUNT while CPr[9] is only a
                        // snapshot. The native EE-HW dispatcher can route this access into
                        // live VIF/GIF/DMAC/IPU/SIF/timer code, and VIF launches/syncs VUs
                        // from ee.CPr[9]. Publish the live COUNT before crossing that
                        // hardware boundary exactly like the managed hardware footer does.
                        if (p.CompileMode == X86CompileMode.Chain)
                            X86BlockEmitter.EmitPublishChainCount(x, p);
                        x.MovReg64Imm64(X64Reg.RAX, direct);
                        x.JmpReg(X64Reg.RAX);
                        continue;
                    }
                }

                EmitDirectHardwareTarget(x, p, region.Targets[i].Pointer);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static long GetSpecialMemoryTargetPointer(SpecialMemoryRegion region, int bits)
        {
            for (int i = 0; i < region.Targets.Length; i++)
            {
                if (region.Targets[i].Bits == bits)
                    return region.Targets[i].Pointer;
            }
            return long.MinValue;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSharedManagedHardwareCallTrampoline(X64Emitter x, X64RegPlan p, X64Emitter.IntPatchBuffer jumpPatches)
        {
            if (jumpPatches.Count == 0)
                return;

            PatchCallsToHere(x, jumpPatches);
            // RAX = exact managed/native thunk target selected by the width-specific
            // region dispatcher. RCX/RDX/R8/R9 already satisfy the target ABI.
            if (p.CompileMode == X86CompileMode.Chain)
                X86BlockEmitter.EmitPublishChainCount(x, p);
            x.SubRspImm32(40);
            x.CallReg(X64Reg.RAX);
            x.AddRspImm32(40);
            if (p.CompileMode == X86CompileMode.Chain)
                X86BlockEmitter.EmitReloadChainCount(x, p);
            x.Ret();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitWidthSpecialRegionTarget(
            X64Emitter x,
            X64RegPlan p,
            SpecialMemoryRegion region,
            bool store,
            int bits,
            X64Emitter.IntPatchBuffer managedCallJumps)
        {
            long pointer = GetSpecialMemoryTargetPointer(region, bits);
            if (pointer == long.MinValue)
            {
                x.MovEaxImm32(EXC_BusError_Data);
                x.Ret();
                return;
            }

            if (region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_EE_HW &&
                _ee != null && _ee.tlb != null && _ee.tlb.x86Mode)
            {
                long direct = store
                    ? (long)_ee.tlb.HWx86_Write_EE
                    : (long)_ee.tlb.HWx86_Read_EE;
                if (direct != 0)
                {
                    // The direct EE-HW dispatcher consumes width in R9D and RETs
                    // directly to the original guest continuation. Publish the chain's
                    // live COUNT before entering it: the dispatcher can route this access
                    // into live VIF/GIF/DMAC/IPU/SIF/timer code whose managed side reads
                    // ee.CPr[9], including VIF microprogram start/sync state.
                    if (p.CompileMode == X86CompileMode.Chain)
                        X86BlockEmitter.EmitPublishChainCount(x, p);
                    x.MovReg64Imm32(X64Reg.R9, bits);
                    x.MovReg64Imm64(X64Reg.RAX, direct);
                    x.JmpReg(X64Reg.RAX);
                    return;
                }
            }

            if (pointer == 0)
            {
                // Architecturally ignored store.
                x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                x.Ret();
                return;
            }

            // HLE and VU micro memory use one thunk per direction and therefore still
            // consume width.
            if (region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_HLE ||
                region.RamType >= PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED ||
                region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_CODE ||
                region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU1_CODE ||
                region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_DATA)
                x.MovReg64Imm32(X64Reg.R9, bits);

            x.MovReg64Imm64(X64Reg.RAX, pointer);
            int toManagedCall = x.JmpRel32Placeholder();
            managedCallJumps.Add(toManagedCall);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSharedSlowMemoryWidthFooters(X64Emitter x, X64RegPlan p, bool store)
        {
            X64Emitter.IntPatchBuffer[] table = store
                ? x.SlowMemoryStoreWidthCallPatches
                : x.SlowMemoryLoadWidthCallPatches;
            SpecialMemoryRegion[] regions = store ? StoreWatchMemoryRegions : LoadWatchMemoryRegions;
            // The emitter's own reused list: this ran twice per compile and created a 16 KB
            // patch array each time.
            X64Emitter.IntPatchBuffer managedCallJumps = x.SlowMemoryManagedCallJumps;
            managedCallJumps.Clear();

            for (int index = 0; index < table.Length; index++)
            {
                X64Emitter.IntPatchBuffer patches = table[index];
                if (patches == null || patches.Count == 0)
                    continue;

                int bits = index - 65;
                PatchCallsToHere(x, patches);

                // Exact site ABI: RDX=pAddr, R8D=Rt, R11D=ramType.
                // Width is compile-time state and is never redispatched at runtime.
                x.MovReg64Reg64(X64Reg.RCX, p.GPrBase);

                Span<int> regionPatches = stackalloc int[regions.Length];
                for (int i = 0; i < regions.Length; i++)
                {
                    x.Cmp32Imm(X64Reg.R11, regions[i].RamType);
                    regionPatches[i] = x.JeRel32Placeholder();
                }
                x.MovEaxImm32(EXC_BusError_Data);
                x.Ret();

                for (int i = 0; i < regions.Length; i++)
                {
                    x.PatchRel32(regionPatches[i], x.Position);
                    EmitWidthSpecialRegionTarget(x, p, regions[i], store, bits, managedCallJumps);
                }
            }

            // All managed width-specific targets share one Win64 call wrapper instead of
            // duplicating the wrapper once per region/width.
            EmitSharedManagedHardwareCallTrampoline(x, p, managedCallJumps);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSharedSlowMemoryFooter(X64Emitter x, X64RegPlan p, bool store)
        {
            X64Emitter.IntPatchBuffer patches =
                store ? x.SlowMemoryStoreCallPatches : x.SlowMemoryLoadCallPatches;
            if (patches.Count == 0)
                return;

            PatchCallsToHere(x, patches);

            // Exact target ABI: RCX=GPR base, RDX=pAddr, R8D=Rt. R9D and
            // R11D remain available to the native footer for width/region dispatch.
            x.MovReg64Reg64(X64Reg.RCX, p.GPrBase);

            SpecialMemoryRegion[] regions = store ? StoreWatchMemoryRegions : LoadWatchMemoryRegions;

            Span<int> regionPatches = stackalloc int[regions.Length];
            for (int i = 0; i < regions.Length; i++)
            {
                x.Cmp32Imm(X64Reg.R11, regions[i].RamType);
                regionPatches[i] = x.JeRel32Placeholder();
            }
            x.MovEaxImm32(EXC_BusError_Data);
            x.Ret();
            for (int i = 0; i < regions.Length; i++)
            {
                x.PatchRel32(regionPatches[i], x.Position);
                EmitSpecialMemoryRegion(x, p, regions[i], store);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSharedSlowCop1Footer(X64Emitter x, X64RegPlan p, bool store)
        {
            X64Emitter.IntPatchBuffer patches =
                store ? x.SlowCop1StoreCallPatches : x.SlowCop1LoadCallPatches;
            if (patches.Count == 0)
                return;

            PatchCallsToHere(x, patches);

            // Native footer selects the exact COP1 region target. No managed ramType switch.
            // Exact target ABI: RCX=FPR base, RDX=pAddr, R8D=Ft.
            x.Lea64(X64Reg.RCX, p.FPrBase, p.FprOffsetFromBase(0));

            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_EE_HW);
            int eeHw = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_GS);
            int gs = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW);
            int iopHw = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CDVD);
            int cdvd = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_HLE);
            int hle = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_CODE);
            int vu0Code = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU1_CODE);
            int vu1Code = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_VU0_DATA);
            int vu0Data = x.JeRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED);
            int watched = x.JgeRel32Placeholder();
            x.MovEaxImm32(EXC_BusError_Data);
            x.Ret();
            x.PatchRel32(watched, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1WatchStorePtr : NativeCop1WatchLoadPtr).ToInt64());

            x.PatchRel32(eeHw, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1EeHwStore32Ptr : NativeCop1EeHwLoad32Ptr).ToInt64());
            x.PatchRel32(gs, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1GsStore32Ptr : NativeCop1GsLoad32Ptr).ToInt64());
            x.PatchRel32(iopHw, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1IopHwStore32Ptr : NativeCop1IopHwLoad32Ptr).ToInt64());
            x.PatchRel32(cdvd, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1CdvdStore32Ptr : NativeCop1CdvdLoad32Ptr).ToInt64());
            x.PatchRel32(hle, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1HleStore32Ptr : NativeCop1HleLoad32Ptr).ToInt64());
            x.PatchRel32(vu0Code, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1Vu0CodeStore32Ptr : NativeCop1Vu0CodeLoad32Ptr).ToInt64());
            x.PatchRel32(vu1Code, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1Vu1CodeStore32Ptr : NativeCop1Vu1CodeLoad32Ptr).ToInt64());
            x.PatchRel32(vu0Data, x.Position);
            EmitDirectHardwareTarget(x, p, (store ? NativeCop1Vu0DataStore32Ptr : NativeCop1Vu0DataLoad32Ptr).ToInt64());
        }

        private const int MemoryBitsTableBias = 65;
        private const int MemoryBitsTableLength = 194;
        private static readonly byte[] MemoryAlignMasks = BuildMemoryAlignMasks();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte[] BuildMemoryAlignMasks()
        {
            byte[] table = new byte[MemoryBitsTableLength];
            table[16 + MemoryBitsTableBias] = 1;
            table[17 + MemoryBitsTableBias] = 1;
            table[32 + MemoryBitsTableBias] = 3;
            table[33 + MemoryBitsTableBias] = 3;
            table[64 + MemoryBitsTableBias] = 7;
            return table;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static int MemoryAlignMask(int bits)
        {
            int index = bits + MemoryBitsTableBias;
            return (uint)index < (uint)MemoryAlignMasks.Length ? MemoryAlignMasks[index] : 0;
        }



        // An EE hardware access to a register slot the native handler classes as plain
        // storage (class 0: DMA MADR/TADR/QWC reads, CHCR polls and the like) is exactly a
        // direct access of RAM.HW_REGS -- the map entry's own backing -- at the access's
        // width: the handler's storage arm does nothing else. The common path already holds
        // that access, so serve it there instead of calling the handler. Only the widths
        // whose storage arm is a single direct access: every positive load width; byte,
        // half and word stores (wider stores and merge accesses stay with the handler).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool InlineEeHwStorage(int bits, bool store)
        {
            if (_ee == null || _ee.tlb == null || !_ee.tlb.x86Mode)
                return false;
            if (store)
                return (bits == 8 || bits == 16 || bits == 32) &&
                       _ee.tlb.HWx86_Write_EE != null && PX86.PS2Emulator.Memory.TLB.EeWriteClassTable != null;
            return bits > 0 && _ee.tlb.HWx86_Read_EE != null && PX86.PS2Emulator.Memory.TLB.EeReadClassTable != null;
        }

        // In the rare path, with the common path's registers: R8 = ramType, RCX = offset in
        // the backing (the hardware window offset here), R11 = backing. Storage-class EE
        // hardware slots go back to the direct access; anything else falls through to the
        // handler call. The flags are put back as the common path's ramType test left them
        // (a store's invalidation skip reads them).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitEeHwStorageShortcut(X64Emitter x, int fastAt, bool store, bool hostInRcx)
        {
            x.Cmp32Imm(X64Reg.R8, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_EE_HW);
            int notHw = x.JnzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.Shr32Imm(X64Reg.RAX, 2);
            x.MovReg64Imm64(X64Reg.R10, (long)(store
                ? PX86.PS2Emulator.Memory.TLB.EeWriteClassTable
                : PX86.PS2Emulator.Memory.TLB.EeReadClassTable));
            x.Movzx32FromMem8BaseIndex(X64Reg.RAX, X64Reg.R10, X64Reg.RAX);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int notStorage = x.JnzRel32Placeholder();
            EmitHostForDirectLoad(x, hostInRcx);
            x.Cmp32Imm(X64Reg.R8, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED);
            int back = x.JmpRel32Placeholder();
            x.PatchRel32(back, fastAt);
            x.PatchRel32(notHw, x.Position);
            x.PatchRel32(notStorage, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSlowMemoryCallShared(X64Emitter x, X64RegPlan p, int rt, int bits, bool store, int opIndex, X64Emitter.DeferredMemoryPath d)
        {
            // Width-specialized footer ABI:
            //   RDX  = pAddr
            //   R8D  = guest Rt
            //   R11D = resolved ramType
            // Width is carried by the selected shared footer, not R9D.
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.MovReg32Reg32(X64Reg.R11, X64Reg.R8);
            x.MovReg64Imm32(X64Reg.R8, rt);
            int patch = x.CallRel32Placeholder();
            x.GetSlowMemoryWidthCallPatches(store, bits).Add(patch);

            x.Test32Imm(X64Reg.RAX, -1);
            int ok = x.JgeRel32Placeholder();
            EmitWatchStopFromCall(x, p, d);
            EmitMemoryExceptionExitShared(x, opIndex);
            x.PatchRel32(ok, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSlowCop1MemoryCallShared(X64Emitter x, X64RegPlan p, int ft, bool store, int opIndex, X64Emitter.DeferredMemoryPath d)
        {
            // Footer ABI:
            //   RDX  = pAddr
            //   R8D  = guest Ft
            //   R11D = resolved ramType
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.MovReg32Reg32(X64Reg.R11, X64Reg.R9);
            x.MovReg64Imm32(X64Reg.R8, ft);
            int patch = x.CallRel32Placeholder();
            (store ? x.SlowCop1StoreCallPatches : x.SlowCop1LoadCallPatches).Add(patch);

            x.Test32Imm(X64Reg.RAX, -1);
            int ok = x.JgeRel32Placeholder();
            EmitWatchStopFromCall(x, p, d);
            EmitMemoryExceptionExitShared(x, opIndex);
            x.PatchRel32(ok, x.Position);
        }

        // ---- Debugger memory watches (Debugger.MemoryWatches) ---------------------------------
        // Pool header and slot layout: Debugger.MemoryWatches.

        // The pool's displacement from the chain's RBP (VU0's register base).
        private static int WatchPoolDisp
        {
            get
            {
                long disp = (long)PX86.PS2Emulator.Debugger.MemoryWatches.Pool - (long)NativeVu0Registers;
                if (PX86.PS2Emulator.Debugger.MemoryWatches.Pool == null || disp < int.MinValue / 2 || disp > int.MaxValue / 2)
                    throw new InvalidOperationException("The memory-watch pool is not within reach of the VU0 register base.");
                return (int)disp;
            }
        }

        // A watched page, or one a queued GS download has yet to fill, in the rare path (R8 =
        // ramType, R10 = MapEntry, R11 = backing, RCX = offset in it): MemoryWatches' access test
        // decides. RAM the access may go on to goes back to the op's direct access with the RAM
        // type and flags its store's invalidation test reads; any other page goes on down the
        // rare path as its own type. A watch hit stops before the access (the resume token lets
        // it through once on the way back).
        private static void EmitWatchShortcut(X64Emitter x, X64RegPlan p, X64Emitter.DeferredMemoryPath d)
        {
            const int Watched = PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED;
            int width = PX86.PS2Emulator.Debugger.MemoryWatches.AccessBytes(d.Bits);
            int widthIndex = System.Numerics.BitOperations.Log2((uint)width);
            x.Cmp32Imm(X64Reg.R8, Watched);
            int notWatched = x.JlRel32Placeholder();
            x.MovEaxImm32(widthIndex | (d.Store ? 8 : 0));
            x.U8(0xFF); x.U8(0x95);                              // call [rbp + disp32]
            x.I32(WatchPoolDisp + PX86.PS2Emulator.Debugger.MemoryWatches.AccessTestOffset);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            int stop = x.JlRel32Placeholder();
            int special = x.JnzRel32Placeholder();
            EmitHostForDirectLoad(x, d.HostInRcx);
            x.Test32RegReg(X64Reg.R8, X64Reg.R8);                  // ZF: cached RAM, invalidation runs
            x.PatchRel32(x.JmpRel32Placeholder(), d.WatchAt);

            x.PatchRel32(stop, x.Position);
            X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount - d.WatchStopBack);
            x.MovEaxImm32(BreakPointOperation);
            EmitMemoryExceptionExitShared(x, d.WatchStopIndex);

            x.PatchRel32(notWatched, x.Position);
            x.PatchRel32(special, x.Position);
        }

        // LQC2/SQC2 (Macros.EmitCop2Address): a page the load table has no entry for
        // runs here. The access goes through NativeCop2WatchAccess (the watch test, then the COP2
        // region access the inline code makes) with the 16 bytes in the pool's scratch, and comes
        // back where the inline access left them: LQC2 after its load (XMM0), SQC2 after its store.
        internal static void AddCop2WatchPath(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, int entry, bool store)
        {
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                PendingCount = p.PendingCountCycles, Kind = 11, Entry = entry, Resume = x.Position,
                Reg = op.Ft, Store = store, OpIndex = op.iIndex,
                WatchStopIndex = p.DelaySlotBranchIndex >= 0 ? p.DelaySlotBranchIndex : op.iIndex,
                WatchStopBack = p.DelaySlotBranchIndex >= 0 ? 1 : 0
            });
        }

        private static void EmitCop2WatchPath(X64Emitter x, X64RegPlan p, X64Emitter.DeferredMemoryPath d)
        {
            int scratch = WatchPoolDisp + PX86.PS2Emulator.Debugger.MemoryWatches.ScratchOffset;
            X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
            if (d.Store)
            {
                x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + (d.Reg << 4));
                x.MovdquStore(X64Reg.RBP, scratch, 0);
            }
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.MovReg32Imm32(X64Reg.RDX, d.Store ? 1 : 0);
            x.Lea64(X64Reg.R8, X64Reg.RBP, scratch);
            x.MovReg64Imm64(X64Reg.RAX, (long)NativeCop2WatchAccessPtr);
            x.SubRspImm32(32);
            x.CallReg(X64Reg.RAX);
            x.AddRspImm32(32);
            x.Test32Imm(X64Reg.RAX, -1);
            int failed = x.JlRel32Placeholder();
            X86BlockEmitter.EmitRetireCount(x, p, -d.PendingCount);
            MemoryRuns.EmitDropPointers(x, d.LivePointers);
            if (!d.Store)
                x.MovdquLoad(0, X64Reg.RBP, scratch);
            x.PatchRel32(x.JmpRel32Placeholder(), d.Resume);
            x.PatchRel32(failed, x.Position);
            x.Cmp32Imm(X64Reg.RAX, BreakPointOperation);
            int exception = x.JnzRel32Placeholder();
            if (d.WatchStopBack != 0)
                X86BlockEmitter.EmitRetireCount(x, p, -d.WatchStopBack);
            EmitMemoryExceptionExitShared(x, d.WatchStopIndex);
            x.PatchRel32(exception, x.Position);
            EmitMemoryExceptionExitShared(x, d.OpIndex);
        }

        // A watched page the shortcut did not take (merge widths, COP1) goes to the footer's
        // watch target, which re-translates: it gets the virtual address (RDX) where the other
        // targets get the backing offset.
        private static void EmitWatchedAddressForFooter(X64Emitter x, X64Reg ramTypeReg)
        {
            x.Cmp32Imm(ramTypeReg, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED);
            int notWatched = x.JlRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.PatchRel32(notWatched, x.Position);
        }

        // A managed accessor's watch stop (EAX = BreakPointOperation): the stop instruction,
        // the branch's retired cycle taken back when it is a delay slot (the pending cycles were
        // retired before the call).
        private static void EmitWatchStopFromCall(X64Emitter x, X64RegPlan p, X64Emitter.DeferredMemoryPath d)
        {
            if (d.WatchStopIndex == d.OpIndex && d.WatchStopBack == 0)
                return;
            x.Cmp32Imm(X64Reg.RAX, BreakPointOperation);
            int other = x.JnzRel32Placeholder();
            if (d.WatchStopBack != 0)
                X86BlockEmitter.EmitRetireCount(x, p, -d.WatchStopBack);
            x.MovEaxImm32(BreakPointOperation);
            EmitMemoryExceptionExitShared(x, d.WatchStopIndex);
            x.PatchRel32(other, x.Position);
        }

        
        private delegate void FastMemoryBodyEmitter(X64Emitter x, X64RegPlan p, int rt);
        private delegate void FastMemoryAddressEmitter(X64Emitter x);

        private const int FastMemoryKindBias = 65;
        private const int FastMemoryKindCount = 194;

        private static readonly FastMemoryBodyEmitter[] FastLoadEmitters = BuildFastLoadEmitters();
        private static readonly FastMemoryBodyEmitter[] FastStoreEmitters = BuildFastStoreEmitters();
        private static readonly FastMemoryAddressEmitter[] FastAddressEmitters = BuildFastAddressEmitters();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static FastMemoryBodyEmitter[] BuildFastLoadEmitters()
        {
            FastMemoryBodyEmitter[] table = new FastMemoryBodyEmitter[FastMemoryKindCount];
            table[73] = EmitFastLoad_8;
            table[74] = EmitFastLoad_9;
            table[81] = EmitFastLoad_16;
            table[82] = EmitFastLoad_17;
            table[97] = EmitFastLoad_32;
            table[98] = EmitFastLoad_33;
            table[129] = EmitFastLoad_64;
            table[193] = EmitFastLoad_128;
            table[33] = EmitFastLoad_N32;
            table[32] = EmitFastLoad_N33;
            table[1] = EmitFastLoad_N64;
            table[0] = EmitFastLoad_N65;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static FastMemoryBodyEmitter[] BuildFastStoreEmitters()
        {
            FastMemoryBodyEmitter[] table = new FastMemoryBodyEmitter[FastMemoryKindCount];
            table[73] = EmitFastStore_8;
            table[81] = EmitFastStore_16;
            table[97] = EmitFastStore_32;
            table[129] = EmitFastStore_64;
            table[193] = EmitFastStore_128;
            table[33] = EmitFastStore_N32;
            table[32] = EmitFastStore_N33;
            table[1] = EmitFastStore_N64;
            table[0] = EmitFastStore_N65;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static FastMemoryAddressEmitter[] BuildFastAddressEmitters()
        {
            FastMemoryAddressEmitter[] table = new FastMemoryAddressEmitter[FastMemoryKindCount];
            table[33] = EmitFastAddress_N32;
            table[32] = EmitFastAddress_N32;
            table[1] = EmitFastAddress_N64;
            table[0] = EmitFastAddress_N64;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static FastMemoryBodyEmitter GetFastMemoryBodyEmitter(FastMemoryBodyEmitter[] table, int bits)
        {
            int index = bits + FastMemoryKindBias;
            return (uint)index < (uint)table.Length ? table[index] : null;
        }

private static void EmitFastLoad(X64Emitter x, X64RegPlan p, int rt, int bits)
        {
            if (rt == 0)
                return;

            GetFastMemoryBodyEmitter(FastLoadEmitters, bits)?.Invoke(x, p, rt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore(X64Emitter x, X64RegPlan p, int rt, int bits)
        {
            GetFastMemoryBodyEmitter(FastStoreEmitters, bits)?.Invoke(x, p, rt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoadCop1(X64Emitter x, X64RegPlan p, int ft)
        {
            x.Mov32BaseIndex(X64Reg.RAX, p.MemoryHostBase, p.MemoryHostOffset);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(ft << X64RegPlan.RegisterFloatShift), X64Reg.RAX);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStoreCop1(X64Emitter x, X64RegPlan p, int ft)
        {
            x.Mov32(X64Reg.RAX, p.FPrBase, p.FprOffsetFromBase(ft << X64RegPlan.RegisterFloatShift));
            x.MovMem32BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, X64Reg.RAX);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitAddFastMemoryAddress(X64Emitter x, int bits)
        {
            int index = bits + FastMemoryKindBias;
            FastMemoryAddressEmitter emitter = (uint)index < (uint)FastAddressEmitters.Length
                ? FastAddressEmitters[index]
                : null;
            // Plain widths address the backing as [R11+RCX] in the access itself.
            // Merge widths still form their aligned containing-word address in R11.
            if (emitter != null)
                emitter(x);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_8(X64Emitter x, X64RegPlan p, int rt)
        {
            X64Reg dst = GprCache.TargetFor(p, rt);
            x.Movsx64FromMem8BaseIndex(dst, p.MemoryHostBase, p.MemoryHostOffset);
            GprCache.Write64(x, p, rt, dst);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_9(X64Emitter x, X64RegPlan p, int rt)
        {
            X64Reg dst = GprCache.TargetFor(p, rt);
            x.Movzx32FromMem8BaseIndex(dst, p.MemoryHostBase, p.MemoryHostOffset);
            GprCache.Write64(x, p, rt, dst);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_16(X64Emitter x, X64RegPlan p, int rt)
        {
            X64Reg dst = GprCache.TargetFor(p, rt);
            x.Movsx64FromMem16BaseIndex(dst, p.MemoryHostBase, p.MemoryHostOffset);
            GprCache.Write64(x, p, rt, dst);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_17(X64Emitter x, X64RegPlan p, int rt)
        {
            X64Reg dst = GprCache.TargetFor(p, rt);
            x.Movzx32FromMem16BaseIndex(dst, p.MemoryHostBase, p.MemoryHostOffset);
            GprCache.Write64(x, p, rt, dst);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_32(X64Emitter x, X64RegPlan p, int rt)
        {
            X64Reg dst = GprCache.TargetFor(p, rt);
            x.Movsxd64FromMem32BaseIndex(dst, p.MemoryHostBase, p.MemoryHostOffset);
            GprCache.Write64(x, p, rt, dst);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_33(X64Emitter x, X64RegPlan p, int rt)
        {
            X64Reg dst = GprCache.TargetFor(p, rt);
            x.Mov32BaseIndex(dst, p.MemoryHostBase, p.MemoryHostOffset);
            GprCache.Write64(x, p, rt, dst);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_64(X64Emitter x, X64RegPlan p, int rt)
        {
            X64Reg dst = GprCache.TargetFor(p, rt);
            x.Mov64BaseIndex(dst, p.MemoryHostBase, p.MemoryHostOffset);
            GprCache.Write64(x, p, rt, dst);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_128(X64Emitter x, X64RegPlan p, int rt)
        {
            x.MovdquLoadBaseIndex(0, p.MemoryHostBase, p.MemoryHostOffset);
            x.MovdquStore(p.GPrBase, GprOff(rt), 0);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_N32(X64Emitter x, X64RegPlan p, int rt)
        {
            // Merge loads operate on the containing aligned word. This must be
            // enforced here because SP/known-address fast paths bypass the generic
            // EmitAddFastMemoryAddress merge alignment. RDX keeps the original
            // effective address for lane/shift selection.
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFFCu));
            x.Mov32(X64Reg.RAX, X64Reg.R11, 0);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 3);
            x.Xor32Imm(X64Reg.RCX, 3);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg32Imm32(X64Reg.R10, -1);
            x.Shl32Cl(X64Reg.RAX);
            x.Shl32Cl(X64Reg.R10);
            x.Not32(X64Reg.R10);
            x.And32(X64Reg.R10, p.GPrBase, GprOff(rt));
            x.Or32RegReg(X64Reg.RAX, X64Reg.R10);
            // LWL always writes the whole doubleword: the merged word, sign-extended.
            x.SignExtend32To64(X64Reg.RAX);
            x.MovMem64(p.GPrBase, GprOff(rt), X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_N33(X64Emitter x, X64RegPlan p, int rt)
        {
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFFCu));
            x.Mov32(X64Reg.RAX, X64Reg.R11, 0);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 3);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg32Imm32(X64Reg.R10, -1);
            x.Shr32Cl(X64Reg.RAX);
            x.Shr32Cl(X64Reg.R10);
            x.Not32(X64Reg.R10);
            x.And32(X64Reg.R10, p.GPrBase, GprOff(rt));
            x.Or32RegReg(X64Reg.RAX, X64Reg.R10);
            // LWR at byte 0 loads the whole word and sign-extends it into the doubleword;
            // any other offset only replaces the low word and keeps the upper 32 bits.
            x.Cmp32Imm(X64Reg.RCX, 0);
            int lwrPartial = x.JnzRel32Placeholder();
            x.SignExtend32To64(X64Reg.RAX);
            x.MovMem64(p.GPrBase, GprOff(rt), X64Reg.RAX);
            int lwrDone = x.JmpRel32Placeholder();
            x.PatchRel32(lwrPartial, x.Position);
            x.MovMem32(p.GPrBase, GprOff(rt), X64Reg.RAX);
            x.PatchRel32(lwrDone, x.Position);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_N64(X64Emitter x, X64RegPlan p, int rt)
        {
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFF8u));
            x.Mov64(X64Reg.RAX, X64Reg.R11, 0);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 7);
            x.Xor32Imm(X64Reg.RCX, 7);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R10, -1);
            x.Shl64Cl(X64Reg.RAX);
            x.Shl64Cl(X64Reg.R10);
            x.Not64(X64Reg.R10);
            x.And64(X64Reg.R10, p.GPrBase, GprOff(rt));
            x.Or64RegReg(X64Reg.RAX, X64Reg.R10);
            x.MovMem64(p.GPrBase, GprOff(rt), X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastLoad_N65(X64Emitter x, X64RegPlan p, int rt)
        {
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFF8u));
            x.Mov64(X64Reg.RAX, X64Reg.R11, 0);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 7);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R10, -1);
            x.Shr64Cl(X64Reg.RAX);
            x.Shr64Cl(X64Reg.R10);
            x.Not64(X64Reg.R10);
            x.And64(X64Reg.R10, p.GPrBase, GprOff(rt));
            x.Or64RegReg(X64Reg.RAX, X64Reg.R10);
            x.MovMem64(p.GPrBase, GprOff(rt), X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_8(X64Emitter x, X64RegPlan p, int rt)
        {
            if (rt == 0)
                x.MovMem8Imm8BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, 0);
            else
            {
                x.MovMem8FromReg8BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, GprCache.Source64(x, p, rt, wide: false));
            }
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_16(X64Emitter x, X64RegPlan p, int rt)
        {
            // mov, not xor: the store path's flags must survive to its uncached exit.
            X64Reg source = X64Reg.RAX;
            if (rt == 0)
                x.MovReg32Imm32(X64Reg.RAX, 0);
            else
                source = GprCache.Source64(x, p, rt, wide: false);
            x.MovMem16FromReg16BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, source);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_32(X64Emitter x, X64RegPlan p, int rt)
        {
            if (rt == 0)
                x.MovMem32Imm32BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, 0);
            else
                x.MovMem32BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, GprCache.Source64(x, p, rt, wide: false));
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_64(X64Emitter x, X64RegPlan p, int rt)
        {
            if (rt == 0)
                x.MovMem64Imm32BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, 0);
            else
                x.MovMem64BaseIndex(p.MemoryHostBase, p.MemoryHostOffset, GprCache.Source64(x, p, rt, wide: true));
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_128(X64Emitter x, X64RegPlan p, int rt)
        {
            if (rt == 0)
                x.PxorXmm(0, 0);
            else
                x.MovdquLoad(0, p.GPrBase, GprOff(rt));
            x.MovdquStoreBaseIndex(p.MemoryHostBase, p.MemoryHostOffset, 0);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_N32(X64Emitter x, X64RegPlan p, int rt)
        {
            // Merge stores operate on the containing aligned word. The dedicated
            // SP fast path reaches this function with R11 still at the unaligned
            // effective byte address, so align here before the RMW.
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFFCu));
            if (rt == 0)
                x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            else
                x.Mov32(X64Reg.RAX, p.GPrBase, GprOff(rt));
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 3);
            x.Xor32Imm(X64Reg.RCX, 3);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg32Imm32(X64Reg.R9, -1);
            x.Shr32Cl(X64Reg.RAX);
            x.Shr32Cl(X64Reg.R9);
            x.Not32(X64Reg.R9);
            x.And32(X64Reg.R9, X64Reg.R11, 0);
            x.Or32RegReg(X64Reg.RAX, X64Reg.R9);
            x.MovMem32(X64Reg.R11, 0, X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_N33(X64Emitter x, X64RegPlan p, int rt)
        {
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFFCu));
            if (rt == 0)
                x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            else
                x.Mov32(X64Reg.RAX, p.GPrBase, GprOff(rt));
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 3);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg32Imm32(X64Reg.R9, -1);
            x.Shl32Cl(X64Reg.RAX);
            x.Shl32Cl(X64Reg.R9);
            x.Not32(X64Reg.R9);
            x.And32(X64Reg.R9, X64Reg.R11, 0);
            x.Or32RegReg(X64Reg.RAX, X64Reg.R9);
            x.MovMem32(X64Reg.R11, 0, X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_N64(X64Emitter x, X64RegPlan p, int rt)
        {
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFF8u));
            if (rt == 0)
                x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            else
                x.Mov64(X64Reg.RAX, p.GPrBase, GprOff(rt));
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 7);
            x.Xor32Imm(X64Reg.RCX, 7);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R9, -1);
            x.Shr64Cl(X64Reg.RAX);
            x.Shr64Cl(X64Reg.R9);
            x.Not64(X64Reg.R9);
            x.And64(X64Reg.R9, X64Reg.R11, 0);
            x.Or64RegReg(X64Reg.RAX, X64Reg.R9);
            x.MovMem64(X64Reg.R11, 0, X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStore_N65(X64Emitter x, X64RegPlan p, int rt)
        {
            x.And64Imm(X64Reg.R11, unchecked((int)0xFFFFFFF8u));
            if (rt == 0)
                x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            else
                x.Mov64(X64Reg.RAX, p.GPrBase, GprOff(rt));
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, 7);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R9, -1);
            x.Shl64Cl(X64Reg.RAX);
            x.Shl64Cl(X64Reg.R9);
            x.Not64(X64Reg.R9);
            x.And64(X64Reg.R9, X64Reg.R11, 0);
            x.Or64RegReg(X64Reg.RAX, X64Reg.R9);
            x.MovMem64(X64Reg.R11, 0, X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastAddress_N32(X64Emitter x)
        {
            // Keep the full guest address in RDX for destination-cache selection.
            // Page-aligned mappings give it the same merge lane bits as pAddr.
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.And32Imm(X64Reg.RAX, unchecked((int)0xFFFFFFFCu));
            x.Add64RegReg(X64Reg.R11, X64Reg.RAX);
            return;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastAddress_N64(X64Emitter x)
        {
            // As above, RDX must retain the full guest address through the store.
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.And32Imm(X64Reg.RAX, unchecked((int)0xFFFFFFF8u));
            x.Add64RegReg(X64Reg.R11, X64Reg.RAX);
            return;
        }



        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFastStoreInvalidation(X64Emitter x, X64RegPlan p, int bits, int baseReg, short imm)
        {
            if (CodeCachedRamCount == 0)
                BindCodeCachedRams(_ee);

            // RCX already holds the offset into the written backing (vAddr - vBase from
            // the table or its resolved slot), which is exactly the word offset into that
            // backing's ICache. The ICache base comes from the base register's resolved
            // slot, filled when the lineage was seeded. A $zero base is a compile-time
            // address: its backing, and so its ICache, is known now.
            // Chain blocks test the dense page marks first: they index by the backing
            // offset's page alone, so a store to a page no code was ever in loads no
            // ICache base and scales no word index.
            int codePageDisp = 0;
            bool pageMarksFirst = p.CompileMode == X86CompileMode.Chain && CodePageTableNear(out codePageDisp);
            int noCodeInPage = 0, noCodeInLine = 0;
            if (pageMarksFirst)
            {
                X86BlockEmitter.EmitPageIndex(x, p, X64Reg.R11, X64Reg.RCX);
                x.TestMem8Imm8BaseIndex(X64Reg.RBP, X64Reg.R11, codePageDisp, 1);
                noCodeInPage = x.JzRel32Placeholder();
                // The written line (64 bytes: every width here stays inside one) never held
                // code either: no cacheValid word to test.
                long lineDisp = (long)CodeLineTable - (long)NativeVu0Registers;
                if (CodeLineTable != null && InNearReach(lineDisp))
                {
                    x.MovReg32Reg32(X64Reg.R11, X64Reg.RCX);
                    x.Shr32Imm(X64Reg.R11, 6);
                    x.TestMem8Imm8BaseIndex(X64Reg.RBP, X64Reg.R11, (int)lineDisp, 1);
                    noCodeInLine = x.JzRel32Placeholder();
                }
            }

            if (baseReg != 0 && p.StoreMapEntryInR10)
            {
                // R10 is still this store's MapEntry: its ICache backing directly.
                x.Mov64(X64Reg.R10, X64Reg.R10, TlbMapEntryICacheOffset);
            }
            else if (baseReg != 0)
            {
                x.Mov64(X64Reg.R10, X86BlockEmitter.FrameBase,
                    X86BlockEmitter.LocalResolvedICacheBaseRsp + ((baseReg & 31) * X86BlockEmitter.LocalResolvedICacheStride));
            }
            else
            {
                long icache = CodeCachedRamICache[0];
                if (_ee.tlbMapTablePtr != null)
                {
                    PX86.PS2Emulator.Memory.TLB.MapEntry* entry = _ee.tlbMapTablePtr + (((uint)(int)imm) >> 12);
                    for (int i = 1; i < CodeCachedRamCount; i++)
                        if ((long)entry->mem32 == CodeCachedRamBacking[i])
                            icache = CodeCachedRamICache[i];
                }
                x.MovReg64Imm64(X64Reg.R10, icache);
            }

            // Merge stores invalidate the aligned containing word/doubleword.
            if (bits == -32 || bits == -33)
                x.And32Imm(X64Reg.RCX, unchecked((int)0xFFFFFFFCu));
            else if (bits == -64 || bits == -65)
                x.And32Imm(X64Reg.RCX, unchecked((int)0xFFFFFFF8u));

            // ICache is indexed by physical 32-bit EE RAM word.
            x.Shr32Imm(X64Reg.RCX, 2);

            // 8/16/32-bit stores can touch one instruction word, 64-bit stores two,
            // and 128-bit stores four consecutive instruction words.
            int wordCount = bits == 128 ? 4 : (bits == 64 || bits == -64 || bits == -65) ? 2 : 1;

            // Do not enter the invalidator unless at least one touched authoritative
            // EE RAM ICacheEntry is currently valid. This reads cacheValid directly
            // from the pinned EE_RAM_JitCache; there is no shadow/mirrored validity state.
            // Any valid word jumps to the invalidation calls at the end of the block,
            // which come back here; a store over no code falls straight through.
            // R11 = word offset in bytes of ICache; the test addresses [R10+R11] directly.
            // A page no valid entry has ever been in (its first entry's pageMayHoldCode
            // clear) skips the per-word test: a store to data never reads the code cache's
            // entries at all.
            if (!pageMarksFirst)
            {
                x.MovReg32Reg32(X64Reg.R11, X64Reg.RCX);
                x.And32Imm(X64Reg.R11, ~1023);
                x.Imul64RegRegImm32(X64Reg.R11, X64Reg.R11, ICacheEntrySize);
                x.TestMem8Imm8BaseIndex(X64Reg.R10, X64Reg.R11, ICacheOwnersAndFlagsOffset, (byte)global::PX86.PS2Emulator.EE.EE.JitICacheEntry.FlagPageMayHoldCode);
                noCodeInPage = x.JzRel32Placeholder();
            }
            x.Imul64RegRegImm32(X64Reg.R11, X64Reg.RCX, ICacheEntrySize);
            X64Emitter.DeferredMemoryPath calls = new X64Emitter.DeferredMemoryPath { Kind = 5, Bits = wordCount, PendingCount = p.PendingCountCycles };
            for (int i = 0; i < wordCount; i++)
            {
                x.TestMem8Imm8BaseIndex(X64Reg.R10, X64Reg.R11, ICacheCacheValidOffset + (i * ICacheEntrySize), 1);
                int entry = x.JnzRel32Placeholder();
                if (i == 0) calls.Entry = entry;
                else if (i == 1) calls.Entry1 = entry;
                else if (i == 2) calls.Entry2 = entry;
                else calls.Entry3 = entry;
            }
            calls.Resume = x.Position;
            x.PatchRel32(noCodeInPage, x.Position);
            if (noCodeInLine != 0)
                x.PatchRel32(noCodeInLine, x.Position);
            x.AddDeferredMemoryPath(calls);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 8, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LBU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, 9, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 16, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LHU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, 17, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 32, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LWU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, 33, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 64, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LQ(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 128, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LWL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -32, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LWR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -33, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LDL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -64, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LDR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -65, false); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 8, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 16, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 32, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 64, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SQ(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  { EmitMemoryCall(x, p, ref op, 128, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SWL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -32, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SWR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -33, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SDL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -64, true); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SDR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitMemoryCall(x, p, ref op, -65, true); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Optimized condition fold: doIt when EDI|EXL|ERL is set or KSU==kernel.
            int statusOff = 12 << X64RegPlan.CPrShift;
            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(statusOff));

            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, (1 << 17) | (1 << 1) | (1 << 2));
            x.Cmp32Imm(p.T1, 0);
            int doItFromFlags = x.JnzRel32Placeholder();

            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, 0x18);
            x.Cmp32Imm(p.T1, 0);
            int doItFromKernel = x.JzRel32Placeholder();
            int done = x.JmpRel32Placeholder();

            int doIt = x.Position;
            x.PatchRel32(doItFromFlags, doIt);
            x.PatchRel32(doItFromKernel, doIt);
            x.And32Imm(p.T0, unchecked((int)~(1u << 16)));
            x.MovMem32(p.CPrBase, p.CprOffsetFromBase(statusOff), p.T0);
            x.PatchRel32(done, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_EI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Optimized condition fold: doIt when EDI|EXL|ERL is set or KSU==kernel.
            int statusOff = 12 << X64RegPlan.CPrShift;
            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(statusOff));

            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, (1 << 17) | (1 << 1) | (1 << 2));
            x.Cmp32Imm(p.T1, 0);
            int doItFromFlags = x.JnzRel32Placeholder();

            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, 0x18);
            x.Cmp32Imm(p.T1, 0);
            int doItFromKernel = x.JzRel32Placeholder();
            int done = x.JmpRel32Placeholder();

            int doIt = x.Position;
            x.PatchRel32(doItFromFlags, doIt);
            x.PatchRel32(doItFromKernel, doIt);
            x.Or32Imm(p.T0, 1 << 16);
            x.MovMem32(p.CPrBase, p.CprOffsetFromBase(statusOff), p.T0);
            x.PatchRel32(done, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitTrapExit(X64Emitter x, X64RegPlan p, int opIndex)
        {
            X86BlockEmitter.EmitExceptionStateBlock(x, p, opIndex);
            x.MovEaxImm32(EXC_Trap);
            x.JmpToNegativeReturnRel32Placeholder();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitTrapCompareRegs(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, byte noTrapCc)
        {
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Cmp64(p.T0, p.GPrBase, GprOff(op.Rt));
            int noTrap = x.JccRel32Placeholder(noTrapCc);
            EmitTrapExit(x, p, op.iIndex);
            x.PatchRel32(noTrap, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitTrapCompareImm(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, byte noTrapCc)
        {
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Cmp64Imm(p.T0, op.Imm);
            int noTrap = x.JccRel32Placeholder(noTrapCc);
            EmitTrapExit(x, p, op.iIndex);
            x.PatchRel32(noTrap, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TEQ(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == op.Rt) { EmitTrapExit(x, p, op.iIndex); return; }
            EmitTrapCompareRegs(x, p, ref op, 0x85);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TEQI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitTrapCompareImm(x, p, ref op, 0x85); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TNE(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == op.Rt) return;
            EmitTrapCompareRegs(x, p, ref op, 0x84);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TNEI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitTrapCompareImm(x, p, ref op, 0x84); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TGE(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == op.Rt) { EmitTrapExit(x, p, op.iIndex); return; }
            EmitTrapCompareRegs(x, p, ref op, 0x8C);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TGEI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitTrapCompareImm(x, p, ref op, 0x8C); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TLT(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == op.Rt) return;
            EmitTrapCompareRegs(x, p, ref op, 0x8D);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TLTI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitTrapCompareImm(x, p, ref op, 0x8D); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TGEU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == op.Rt) { EmitTrapExit(x, p, op.iIndex); return; }
            EmitTrapCompareRegs(x, p, ref op, 0x82);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TLTU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == op.Rt) return;
            EmitTrapCompareRegs(x, p, ref op, 0x83);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TGEIU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitTrapCompareImm(x, p, ref op, 0x82); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_TLTIU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { EmitTrapCompareImm(x, p, ref op, 0x83); }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_ADD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == 0 && op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0 || op.Rt == 0)
            {
                int src = op.Rs == 0 ? op.Rt : op.Rs;
                GprCache.ReadSx32(x, p, p.T0, src);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read32(x, p, p.T0, op.Rs);
            GprCache.Add32(x, p, p.T0, op.Rt);
            if (p.CheckOverflow) x.JoRel32Placeholder(p.CurrentInstructionIndex, p.PendingCountCycles);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_ADDU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == 0 && op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0 || op.Rt == 0)
            {
                int src = op.Rs == 0 ? op.Rt : op.Rs;
                GprCache.ReadSx32(x, p, p.T0, src);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read32(x, p, p.T0, op.Rs);
            GprCache.Add32(x, p, p.T0, op.Rt);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_ADDI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, op.Imm); return; } if (op.Imm == 0) { GprCache.ReadSx32(x, p, p.T0, op.Rs); GprCache.Write64(x, p, op.Rt, p.T0); return; } GprCache.Read32(x, p, p.T0, op.Rs); x.Add32Imm(p.T0, op.Imm); if (p.CheckOverflow) x.JoRel32Placeholder(p.CurrentInstructionIndex, p.PendingCountCycles); x.SignExtend32To64(p.T0); GprCache.Write64(x, p, op.Rt, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_ADDIU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, op.Imm); return; } GprCache.Read32(x, p, p.T0, op.Rs); if (op.Imm != 0) x.Add32Imm(p.T0, op.Imm); x.SignExtend32To64(p.T0); GprCache.Write64(x, p, op.Rt, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_LUI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rt == 0)
                return;

            GprCache.WriteImm(x, p, op.Rt, unchecked(op.Imm << 16));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DADD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == 0 && op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0 || op.Rt == 0)
            {
                int src = op.Rs == 0 ? op.Rt : op.Rs;
                if (op.Rd == src) return;
                GprCache.Read64(x, p, p.T0, src);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read64(x, p, p.T0, op.Rs);
            GprCache.Add64(x, p, p.T0, op.Rt);
            if (p.CheckOverflow) x.JoRel32Placeholder(p.CurrentInstructionIndex, p.PendingCountCycles);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DADDU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == 0 && op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0 || op.Rt == 0)
            {
                int src = op.Rs == 0 ? op.Rt : op.Rs;
                if (op.Rd == src) return;
                GprCache.Read64(x, p, p.T0, src);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read64(x, p, p.T0, op.Rs);
            GprCache.Add64(x, p, p.T0, op.Rt);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DADDI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, op.Imm); return; } if (op.Imm == 0) { if (op.Rt == op.Rs) return; GprCache.Read64(x, p, p.T0, op.Rs); GprCache.Write64(x, p, op.Rt, p.T0); return; } GprCache.Read64(x, p, p.T0, op.Rs); x.Add64Imm(p.T0, op.Imm); if (p.CheckOverflow) x.JoRel32Placeholder(p.CurrentInstructionIndex, p.PendingCountCycles); GprCache.Write64(x, p, op.Rt, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DADDIU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, op.Imm); return; } if (op.Imm == 0 && op.Rt == op.Rs) return; GprCache.Read64(x, p, p.T0, op.Rs); if (op.Imm != 0) x.Add64Imm(p.T0, op.Imm); GprCache.Write64(x, p, op.Rt, p.T0); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == op.Rt) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rt == 0)
            {
                GprCache.ReadSx32(x, p, p.T0, op.Rs);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read32(x, p, p.T0, op.Rs);
            GprCache.Sub32(x, p, p.T0, op.Rt);
            if (p.CheckOverflow) x.JoRel32Placeholder(p.CurrentInstructionIndex, p.PendingCountCycles);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SUBU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == op.Rt) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rt == 0)
            {
                GprCache.ReadSx32(x, p, p.T0, op.Rs);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read32(x, p, p.T0, op.Rs);
            GprCache.Sub32(x, p, p.T0, op.Rt);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == op.Rt) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rt == 0)
            {
                if (op.Rd == op.Rs) return;
                GprCache.Read64(x, p, p.T0, op.Rs);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read64(x, p, p.T0, op.Rs);
            GprCache.Sub64(x, p, p.T0, op.Rt);
            if (p.CheckOverflow) x.JoRel32Placeholder(p.CurrentInstructionIndex, p.PendingCountCycles);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSUBU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == op.Rt) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rt == 0)
            {
                if (op.Rd == op.Rs) return;
                GprCache.Read64(x, p, p.T0, op.Rs);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read64(x, p, p.T0, op.Rs);
            GprCache.Sub64(x, p, p.T0, op.Rt);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_AND(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == 0 || op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == op.Rt)
            {
                if (op.Rd == op.Rs) return;
                GprCache.Read64(x, p, p.T0, op.Rs);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read64(x, p, p.T0, op.Rs);
            GprCache.And64(x, p, p.T0, op.Rt);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_ANDI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; int imm = unchecked((ushort)op.uImm); if (imm == 0 || op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, 0); return; } GprCache.Read64(x, p, p.T0, op.Rs); if (imm != -1) x.And64Imm(p.T0, imm); GprCache.Write64(x, p, op.Rt, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_OR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == 0 && op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0 || op.Rt == 0 || op.Rs == op.Rt)
            {
                int src = op.Rs == 0 ? op.Rt : op.Rs;
                if (op.Rd == src) return;
                GprCache.Read64(x, p, p.T0, src);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read64(x, p, p.T0, op.Rs);
            GprCache.Or64(x, p, p.T0, op.Rt);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_ORI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; int imm = unchecked((ushort)op.uImm); if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, imm); return; } if (imm == 0 && op.Rt == op.Rs) return; GprCache.Read64(x, p, p.T0, op.Rs); if (imm != 0) x.Or64Imm(p.T0, imm); GprCache.Write64(x, p, op.Rt, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_XOR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == op.Rt) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0 || op.Rt == 0)
            {
                int src = op.Rs == 0 ? op.Rt : op.Rs;
                if (op.Rd == src) return;
                GprCache.Read64(x, p, p.T0, src);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            GprCache.Read64(x, p, p.T0, op.Rs);
            GprCache.Xor64(x, p, p.T0, op.Rt);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_XORI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; int imm = unchecked((ushort)op.uImm); if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, imm); return; } if (imm == 0 && op.Rt == op.Rs) return; GprCache.Read64(x, p, p.T0, op.Rs); if (imm != 0) x.Xor64Imm(p.T0, imm); GprCache.Write64(x, p, op.Rt, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_NOR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; if (op.Rs == 0 && op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, -1); return; } int src = op.Rs == 0 ? op.Rt : op.Rs; if (op.Rt == 0 || op.Rs == 0 || op.Rs == op.Rt) { GprCache.Read64(x, p, p.T0, src); x.Not64(p.T0); GprCache.Write64(x, p, op.Rd, p.T0); return; } GprCache.Read64(x, p, p.T0, op.Rs); GprCache.Or64(x, p, p.T0, op.Rt); x.Not64(p.T0); GprCache.Write64(x, p, op.Rd, p.T0); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SLT(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == op.Rt) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0)
            {
                x.Xor32RegReg(p.T0, p.T0);
                GprCache.CmpZero64(x, p, op.Rt);
                x.SetccReg8(0x9F, p.T0); // signed rt > 0
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            if (op.Rt == 0)
            {
                x.Xor32RegReg(p.T0, p.T0);
                GprCache.CmpZero64(x, p, op.Rs);
                x.SetccReg8(0x9C, p.T0); // signed rs < 0
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            x.Xor32RegReg(p.T0, p.T0);
            GprCache.Cmp64(x, p, GprCache.Operand64(x, p, p.T1, op.Rs), op.Rt);
            x.SetccReg8(0x9C, p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SLTU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rs == op.Rt) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            if (op.Rs == 0)
            {
                x.Xor32RegReg(p.T0, p.T0);
                GprCache.CmpZero64(x, p, op.Rt);
                x.SetccReg8(0x95, p.T0); // unsigned 0 < rt iff rt != 0
                GprCache.Write64(x, p, op.Rd, p.T0);
                return;
            }
            x.Xor32RegReg(p.T0, p.T0);
            GprCache.Cmp64(x, p, GprCache.Operand64(x, p, p.T1, op.Rs), op.Rt);
            x.SetccReg8(0x92, p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SLTI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, op.Imm > 0 ? 1 : 0); return; } x.Xor32RegReg(p.T0, p.T0); if (op.Imm == 0) GprCache.CmpZero64(x, p, op.Rs); else { x.Cmp64Imm(GprCache.Operand64(x, p, p.T1, op.Rs), op.Imm); } x.SetccReg8(0x9C, p.T0); GprCache.Write64(x, p, op.Rt, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SLTIU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rt == 0) return; if (op.Imm == 0) { GprCache.WriteImm(x, p, op.Rt, 0); return; } if (op.Rs == 0) { GprCache.WriteImm(x, p, op.Rt, 1); return; } x.Xor32RegReg(p.T0, p.T0); x.Cmp64Imm(GprCache.Operand64(x, p, p.T1, op.Rs), op.Imm); x.SetccReg8(0x92, p.T0); GprCache.Write64(x, p, op.Rt, p.T0); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SLL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            GprCache.Read32(x, p, p.T0, op.Rt);
            byte shift = (byte)(op.Sa & 0x1F);
            if (shift != 0) x.Shl32Imm(p.T0, shift);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SRL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            GprCache.Read32(x, p, p.T0, op.Rt);
            byte shift = (byte)(op.Sa & 0x1F);
            if (shift != 0) x.Shr32Imm(p.T0, shift);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_SRA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            GprCache.Read32(x, p, p.T0, op.Rt);
            byte shift = (byte)(op.Sa & 0x1F);
            if (shift != 0) x.Sar32Imm(p.T0, shift);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSLL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            byte shift = (byte)(op.Sa & 0x1F);
            if (shift == 0 && op.Rd == op.Rt) return;
            GprCache.Read64(x, p, p.T0, op.Rt);
            if (shift != 0) x.Shl64Imm(p.T0, shift);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSRL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            byte shift = (byte)(op.Sa & 0x1F);
            if (shift == 0 && op.Rd == op.Rt) return;
            GprCache.Read64(x, p, p.T0, op.Rt);
            if (shift != 0) x.Shr64Imm(p.T0, shift);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSRA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return; }
            byte shift = (byte)(op.Sa & 0x1F);
            if (shift == 0 && op.Rd == op.Rt) return;
            GprCache.Read64(x, p, p.T0, op.Rt);
            if (shift != 0) x.Sar64Imm(p.T0, shift);
            GprCache.Write64(x, p, op.Rd, p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSLL32(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; GprCache.Read64(x, p, p.T0, op.Rt); x.Shl64Imm(p.T0, (byte)((op.Sa & 0x1F) + 32)); GprCache.Write64(x, p, op.Rd, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSRL32(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; GprCache.Read64(x, p, p.T0, op.Rt); x.Shr64Imm(p.T0, (byte)((op.Sa & 0x1F) + 32)); GprCache.Write64(x, p, op.Rd, p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DSRA32(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; GprCache.Read64(x, p, p.T0, op.Rt); x.Sar64Imm(p.T0, (byte)((op.Sa & 0x1F) + 32)); GprCache.Write64(x, p, op.Rd, p.T0); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_SLLV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return true; }
            if (op.Rs == 0)
            {
                // A 32-bit zero shift still sign-extends into the EE 64-bit GPR.
                GprCache.ReadSx32(x, p, p.T0, op.Rt);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return true;
            }
            GprCache.Read32(x, p, X64Reg.RCX, op.Rs);
            // x86 32-bit CL shifts already use only CL[4:0];
            // the extra AND mask has no effect on the result or guest state.
            GprCache.Read32(x, p, p.T0, op.Rt);
            x.Shl32Cl(p.T0);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
            return true;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_SRLV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return true; }
            if (op.Rs == 0)
            {
                // A 32-bit zero shift still sign-extends into the EE 64-bit GPR.
                GprCache.ReadSx32(x, p, p.T0, op.Rt);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return true;
            }
            GprCache.Read32(x, p, X64Reg.RCX, op.Rs);
            // x86 32-bit CL shifts already use only CL[4:0];
            // the extra AND mask has no effect on the result or guest state.
            GprCache.Read32(x, p, p.T0, op.Rt);
            x.Shr32Cl(p.T0);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
            return true;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_SRAV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return true; }
            if (op.Rs == 0)
            {
                // A 32-bit zero shift still sign-extends into the EE 64-bit GPR.
                GprCache.ReadSx32(x, p, p.T0, op.Rt);
                GprCache.Write64(x, p, op.Rd, p.T0);
                return true;
            }
            GprCache.Read32(x, p, X64Reg.RCX, op.Rs);
            // x86 32-bit CL shifts already use only CL[4:0];
            // the extra AND mask has no effect on the result or guest state.
            GprCache.Read32(x, p, p.T0, op.Rt);
            x.Sar32Cl(p.T0);
            x.SignExtend32To64(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
            return true;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_DSLLV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return true; }
            if (op.Rs == 0)
            {
                if (op.Rd != op.Rt)
                {
                    GprCache.Read64(x, p, p.T0, op.Rt);
                    GprCache.Write64(x, p, op.Rd, p.T0);
                }
                return true;
            }
            GprCache.Read32(x, p, X64Reg.RCX, op.Rs);
            // x86 64-bit CL shifts already use only CL[5:0];
            // the extra AND mask has no effect on the result or guest state.
            GprCache.Read64(x, p, p.T0, op.Rt);
            x.Shl64Cl(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
            return true;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_DSRLV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return true; }
            if (op.Rs == 0)
            {
                if (op.Rd != op.Rt)
                {
                    GprCache.Read64(x, p, p.T0, op.Rt);
                    GprCache.Write64(x, p, op.Rd, p.T0);
                }
                return true;
            }
            GprCache.Read32(x, p, X64Reg.RCX, op.Rs);
            // x86 64-bit CL shifts already use only CL[5:0];
            // the extra AND mask has no effect on the result or guest state.
            GprCache.Read64(x, p, p.T0, op.Rt);
            x.Shr64Cl(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
            return true;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_DSRAV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            if (op.Rt == 0) { GprCache.WriteImm(x, p, op.Rd, 0); return true; }
            if (op.Rs == 0)
            {
                if (op.Rd != op.Rt)
                {
                    GprCache.Read64(x, p, p.T0, op.Rt);
                    GprCache.Write64(x, p, op.Rd, p.T0);
                }
                return true;
            }
            GprCache.Read32(x, p, X64Reg.RCX, op.Rs);
            // x86 64-bit CL shifts already use only CL[5:0];
            // the extra AND mask has no effect on the result or guest state.
            GprCache.Read64(x, p, p.T0, op.Rt);
            x.Sar64Cl(p.T0);
            GprCache.Write64(x, p, op.Rd, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MOVN(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0 || op.Rt == 0) return;
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rt));
            x.Test64RegReg(p.T0, p.T0);
            int skip = x.JzRel32Placeholder();
            if (op.Rs == 0) x.MovMem64Imm32(p.GPrBase, GprOff(op.Rd), 0);
            else { x.Mov64(p.T1, p.GPrBase, GprOff(op.Rs)); x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1); }
            x.PatchRel32(skip, x.Position);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MOVZ(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return;
            if (op.Rt == 0)
            {
                if (op.Rs == 0) x.MovMem64Imm32(p.GPrBase, GprOff(op.Rd), 0);
                else { x.Mov64(p.T0, p.GPrBase, GprOff(op.Rs)); x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T0); }
                return;
            }
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rt));
            x.Test64RegReg(p.T0, p.T0);
            int skip = x.JnzRel32Placeholder();
            if (op.Rs == 0) x.MovMem64Imm32(p.GPrBase, GprOff(op.Rd), 0);
            else { x.Mov64(p.T1, p.GPrBase, GprOff(op.Rs)); x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1); }
            x.PatchRel32(skip, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MFHI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; x.Mov64(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift)); x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MFLO(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; x.Mov64(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift)); x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MTHI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == 0) { x.MovMem64Imm32(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), 0); return; }
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rs));
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MTLO(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == 0) { x.MovMem64Imm32(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), 0); return; }
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rs));
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MFSA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: GPr[rd].s64_1 = HIloSA1[2].s32_1;
            // SA is a 32-bit field inside the overlapped Register128 slot.
            if (op.Rd == 0) return;
            x.Mov32(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset(2 << HiloShift));
            x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MTSA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: HIloSA1[2].s32_1 = GPr[rs].s32_1 & 0xF (SA is a 4-bit byte shift).
            // Store only the low 32 bits; do not overwrite the upper overlapped slot.
            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.And32Imm(p.T0, 0xF);
            x.MovMem32(p.HIloSA1Base, p.ResolveHiLoSa1Offset(2 << HiloShift), p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MFHI1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; x.Mov64(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift)); x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MFLO1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) { if (op.Rd == 0) return; x.Mov64(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift)); x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T0); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MTHI1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == 0) { x.MovMem64Imm32(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), 0); return; }
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rs));
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), p.T0);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MTLO1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rs == 0) { x.MovMem64Imm32(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), 0); return; }
            x.Mov64(p.T0, p.GPrBase, GprOff(op.Rs));
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreHiloFromProductSignedHigh(X64Emitter x, X64RegPlan p)
        {
            // p.T0 = 64-bit product/accumulator bits.
            // LO = sign-extended low 32 bits.
            // HI = sign-extended high 32 bits.
            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T1);

            x.Sar64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreHiloFromProductUnsignedHigh(X64Emitter x, X64RegPlan p)
        {
            // p.T0 = 64-bit product/accumulator bits.
            // LO = sign-extended low 32 bits.
            // HI = sign-extended uint32 high word.
            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T1);

            x.Shr64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MULT(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter source:
            // prod = (long)GPr[rs].s32_1 * GPr[rt].s32_1;
            // LO = (int)low32; HI = (int)(prod >> 32); optional rd = LO.
            x.Movsxd64FromMem32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Movsxd64FromMem32(p.T1, p.GPrBase, GprOff(op.Rt));
            x.Imul64RegReg(p.T0, p.T1);

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Sar64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MULTU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter source:
            // prod = (ulong)GPr[rs].u32_1 * GPr[rt].u32_1;
            // LO = (int)(uint)prod; HI = (int)(uint)(prod >> 32); optional rd = LO.
            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rs)); // zero-extends to 64
            x.Mov32(p.T1, p.GPrBase, GprOff(op.Rt)); // zero-extends to 64
            x.Imul64RegReg(p.T0, p.T1);                  // low 64 bits match unsigned product

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Shr64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MADD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // acc = (long)(((ulong)HI.u32 << 32) | LO.u32);
            // acc += (long)rs.s32 * rt.s32;
            x.Movsxd64FromMem32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Movsxd64FromMem32(p.T1, p.GPrBase, GprOff(op.Rt));
            x.Imul64RegReg(p.T0, p.T1);

            x.Mov32(p.T2, p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift));
            x.Shl64Imm(p.T2, 32);
            x.Mov32(p.T1, p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift));
            x.Or64RegReg(p.T2, p.T1);
            x.Add64RegReg(p.T0, p.T2);

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Sar64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MADDU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // acc = ((ulong)HI.u32 << 32) | LO.u32;
            // acc += (ulong)rs.u32 * rt.u32;
            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Mov32(p.T1, p.GPrBase, GprOff(op.Rt));
            x.Imul64RegReg(p.T0, p.T1);

            x.Mov32(p.T2, p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift));
            x.Shl64Imm(p.T2, 32);
            x.Mov32(p.T1, p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift));
            x.Or64RegReg(p.T2, p.T1);
            x.Add64RegReg(p.T0, p.T2);

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Shr64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreHiloSignedDivZero(X64Emitter x, X64RegPlan p, X64Reg hiloBase, int hiloBankOffset)
        {
            // EAX contains rs.s32_1.
            x.SignExtend32To64(X64Reg.RAX);
            x.MovMem64(hiloBase, hiloBankOffset + (0 << HiloShift), X64Reg.RAX); // HI = rs

            x.Cmp32Imm(X64Reg.RAX, 0);
            int rsNegative = x.JlRel32Placeholder();

            x.MovReg64Imm32(X64Reg.RDX, -1);                 // LO = -1 when rs >= 0
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), X64Reg.RDX);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(rsNegative, x.Position);
            x.MovReg64Imm32(X64Reg.RDX, 1);                  // LO = 1 when rs < 0
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), X64Reg.RDX);

            x.PatchRel32(done, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void Emitx86_DIV_Core(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, X64Reg hiloBase, int hiloBankOffset)
        {
            // Interpreter source:
            // rs = GPr[Rs].s32_1; rt = GPr[Rt].s32_1;
            // if rt == 0: HI=rs; LO=rs>=0 ? -1 : 1
            // if rs == int.MinValue && rt == -1: HI=0; LO=int.MinValue
            // else: LO=rs/rt; HI=rs%rt
            x.Mov32(X64Reg.RAX, p.GPrBase, GprOff(op.Rs));
            x.Mov32(X64Reg.RCX, p.GPrBase, GprOff(op.Rt));

            x.Cmp32Imm(X64Reg.RCX, 0);
            int rtNonZero = x.JnzRel32Placeholder();

            EmitStoreHiloSignedDivZero(x, p, hiloBase, hiloBankOffset);
            int doneFromZero = x.JmpRel32Placeholder();

            x.PatchRel32(rtNonZero, x.Position);

            x.Cmp32Imm(X64Reg.RAX, int.MinValue);
            int notMin = x.JnzRel32Placeholder();
            x.Cmp32Imm(X64Reg.RCX, -1);
            int normalFromMinusOne = x.JnzRel32Placeholder();

            x.MovReg64Imm32(X64Reg.RDX, 0);
            x.MovMem64(hiloBase, hiloBankOffset + (0 << HiloShift), X64Reg.RDX); // HI = 0
            x.MovReg64Imm32(X64Reg.RDX, int.MinValue);
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), X64Reg.RDX); // LO = int.MinValue
            int doneFromMin = x.JmpRel32Placeholder();

            x.PatchRel32(notMin, x.Position);
            x.PatchRel32(normalFromMinusOne, x.Position);

            x.Cdq();
            x.Idiv32Reg(X64Reg.RCX);

            x.SignExtend32To64(X64Reg.RAX);
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), X64Reg.RAX); // LO = quotient

            x.SignExtend32To64(X64Reg.RDX);
            x.MovMem64(hiloBase, hiloBankOffset + (0 << HiloShift), X64Reg.RDX); // HI = remainder

            x.PatchRel32(doneFromZero, x.Position);
            x.PatchRel32(doneFromMin, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void Emitx86_DIVU_Core(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, X64Reg hiloBase, int hiloBankOffset)
        {
            // Interpreter source:
            // rs = GPr[Rs].u32_1; rt = GPr[Rt].u32_1;
            // if rt == 0: HI=(int)rs; LO=-1
            // else: LO=(int)(rs/rt); HI=(int)(rs%rt)
            x.Mov32(X64Reg.RAX, p.GPrBase, GprOff(op.Rs));
            x.Mov32(X64Reg.RCX, p.GPrBase, GprOff(op.Rt));

            x.Cmp32Imm(X64Reg.RCX, 0);
            int rtNonZero = x.JnzRel32Placeholder();

            x.SignExtend32To64(X64Reg.RAX);
            x.MovMem64(hiloBase, hiloBankOffset + (0 << HiloShift), X64Reg.RAX); // HI = (int)rs
            x.MovReg64Imm32(X64Reg.RDX, -1);
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), X64Reg.RDX); // LO = -1
            int doneFromZero = x.JmpRel32Placeholder();

            x.PatchRel32(rtNonZero, x.Position);

            x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
            x.Div32Reg(X64Reg.RCX);

            x.SignExtend32To64(X64Reg.RAX);
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), X64Reg.RAX); // LO = (int)quotient

            x.SignExtend32To64(X64Reg.RDX);
            x.MovMem64(hiloBase, hiloBankOffset + (0 << HiloShift), X64Reg.RDX); // HI = (int)remainder

            x.PatchRel32(doneFromZero, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DIV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            Emitx86_DIV_Core(x, p, ref op, p.HIloSABase, p.ResolveHiLoSaOffset(0));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DIVU(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            Emitx86_DIVU_Core(x, p, ref op, p.HIloSABase, p.ResolveHiLoSaOffset(0));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DIV1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            Emitx86_DIV_Core(x, p, ref op, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_DIVU1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            Emitx86_DIVU_Core(x, p, ref op, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreHiloFromProductSignedHighToBase(X64Emitter x, X64RegPlan p, X64Reg hiloBase, int hiloBankOffset)
        {
            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), p.T1);

            x.Sar64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + (0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreHiloFromProductUnsignedHighToBase(X64Emitter x, X64RegPlan p, X64Reg hiloBase, int hiloBankOffset)
        {
            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(hiloBase, hiloBankOffset + (1 << HiloShift), p.T1);

            x.Shr64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + (0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MULT1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Movsxd64FromMem32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Movsxd64FromMem32(p.T1, p.GPrBase, GprOff(op.Rt));
            x.Imul64RegReg(p.T0, p.T1);

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Sar64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MULTU1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Mov32(p.T1, p.GPrBase, GprOff(op.Rt));
            x.Imul64RegReg(p.T0, p.T1);

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Shr64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MADD1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Movsxd64FromMem32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Movsxd64FromMem32(p.T1, p.GPrBase, GprOff(op.Rt));
            x.Imul64RegReg(p.T0, p.T1);

            x.Mov32(p.T2, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift));
            x.Shl64Imm(p.T2, 32);
            x.Mov32(p.T1, p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift));
            x.Or64RegReg(p.T2, p.T1);
            x.Add64RegReg(p.T0, p.T2);

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Sar64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void Emitx86_MADDU1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rs));
            x.Mov32(p.T1, p.GPrBase, GprOff(op.Rt));
            x.Imul64RegReg(p.T0, p.T1);

            x.Mov32(p.T2, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift));
            x.Shl64Imm(p.T2, 32);
            x.Mov32(p.T1, p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift));
            x.Or64RegReg(p.T2, p.T1);
            x.Add64RegReg(p.T0, p.T2);

            x.MovReg32Reg32(p.T1, p.T0);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), p.T1);
            if (op.Rd != 0)
                x.MovMem64(p.GPrBase, GprOff(op.Rd), p.T1);

            x.Shr64Imm(p.T0, 32);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), p.T0);
        }


    }
}
    }
}
