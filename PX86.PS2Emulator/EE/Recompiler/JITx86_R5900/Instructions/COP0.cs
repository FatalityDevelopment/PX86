using PX86;
using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
    public static class COP0
    {
        private static int GprOff(int r) => X64RegPlan.GprOffset(r);
        private static int CprOff(int r) => X64RegPlan.CprOffset(r);
        private const int CP0_CAUSE = 13;
        private const int CP0_CAUSE_CPCond0 = 0x00800000; // bit 23

        private delegate bool Cop0RegisterEmitter(X64Emitter x, X64RegPlan p, int rtOff, int rdOff);

        private static readonly Cop0RegisterEmitter[] Mfc0RegisterEmitters = BuildMfc0RegisterEmitters();
        private static readonly Cop0RegisterEmitter[] Mtc0RegisterEmitters = BuildMtc0RegisterEmitters();
        private static readonly X86NativeEmitter[] Emitters = BuildEmitters();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static X86NativeEmitter[] BuildEmitters()
        {
            X86NativeEmitter[] table = new X86NativeEmitter[4096];
            table[R5900.OpIndexes.ASM_MFC0] = Emitx86_MFC0;
            table[R5900.OpIndexes.ASM_MTC0] = Emitx86_MTC0;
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
        private static Cop0RegisterEmitter[] BuildMfc0RegisterEmitters()
        {
            Cop0RegisterEmitter[] table = new Cop0RegisterEmitter[32];
            for (int i = 0; i < table.Length; i++)
                table[i] = EmitMfc0Default;
            table[1] = EmitMfc0Random;
            table[9] = EmitMfc0Count;
            table[12] = EmitMfc0Status;
            table[13] = EmitMfc0Cause;
            table[24] = EmitCop0NoOp;
            table[PCR0] = EmitMfc0Reserved;
            table[PCR0 + 1] = EmitMfc0Reserved;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static Cop0RegisterEmitter[] BuildMtc0RegisterEmitters()
        {
            Cop0RegisterEmitter[] table = new Cop0RegisterEmitter[32];
            for (int i = 0; i < table.Length; i++)
                table[i] = EmitMtc0Default;
            table[9] = EmitMtc0Count;
            table[11] = EmitMtc0Compare;
            table[13] = EmitMtc0Cause;
            table[16] = EmitMtc0Config;
            table[24] = EmitCop0NoOp;
            table[PCR0] = EmitCop0NoOp;
            table[PCR0 + 1] = EmitCop0NoOp;
            return table;
        }

        // mfc0 rt, rd
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MFC0(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;
            if (op.Rd == PCCR)
                return EmitReadPerf(x, p, ref op);
            return Mfc0RegisterEmitters[op.Rd & 31](x, p, GprOff(op.Rt), CprOff(op.Rd));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMfc0Count(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            if (p.CompileMode == X86CompileMode.Chain)
            {
                x.MovReg32Reg32(p.T0, X86BlockEmitter.ChainCountReg);
                x.SignExtend32To64(p.T0);
            }
            else
            {
                x.Movsxd64FromMem32(p.T0, p.CPrBase, p.CprOffsetFromBase(rdOff));
            }
            x.MovMem64(p.GPrBase, rtOff, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMfc0Random(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.CPrBase, p.CprOffsetFromBase(rdOff));
            EmitSub32RegImm8(x, p.T0, 1);
            EmitCmp32RegImm8(x, p.T0, 8);
            int jae = EmitJaeRel32Placeholder(x);
            EmitMov32RegImm32(x, p.T0, 47);
            x.PatchRel32(jae, x.Position);
            EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(rdOff), p.T0);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.GPrBase, rtOff, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMfc0Status(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.CPrBase, p.CprOffsetFromBase(rdOff));
            EmitAnd32RegImm32(x, p.T0, unchecked((int)0xF0C79C1Fu));
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.GPrBase, rtOff, p.T0);
            return true;
        }

        // Cause bit 23 holds the DMAC's CPCOND0 pin for BC0x; it is not a Cause bit.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMfc0Cause(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.CPrBase, p.CprOffsetFromBase(rdOff));
            EmitAnd32RegImm32(x, p.T0, ~CP0_CAUSE_CPCond0);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.GPrBase, rtOff, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMfc0Default(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            x.Movsxd64FromMem32(p.T0, p.CPrBase, p.CprOffsetFromBase(rdOff));
            x.MovMem64(p.GPrBase, rtOff, p.T0);
            return true;
        }

        // mtc0 rt, rd
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MTC0(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == PCCR)
                return EmitWritePerf(x, p, ref op);
            return Mtc0RegisterEmitters[op.Rd & 31](x, p, GprOff(op.Rt), CprOff(op.Rd));
        }

        // Performance counters: PCCR in CPr[25], PCR0/PCR1 in CPr[26]/CPr[27], a counter that
        // runs on processor cycles held as PCR - COUNT (see _MFC0/_MTC0).

        // Falls through when counter n counts cycles; PatchPerfSkip lands the other way out.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static (int, int) EmitPerfCountsCycles(X64Emitter x, X64RegPlan p, int n, X64Reg scratch)
        {
            int pccr = p.CprOffsetFromBase(CprOff(PCCR));
            EmitMov32RegMem(x, scratch, p.CPrBase, pccr);
            EmitAnd32RegImm32(x, scratch, unchecked((int)PerfEventMask(n)));
            x.Cmp32Imm(scratch, unchecked((int)PerfCyclesEvent(n)));
            int notCycles = EmitJnzRel32Placeholder(x);
            EmitTestMem32Imm32(x, p.CPrBase, pccr, (int)PerfModeMask(n));
            int noMode = EmitJzRel32Placeholder(x);
            return (notCycles, noMode);
        }

        private static void PatchPerfSkip(X64Emitter x, (int, int) skip)
        {
            x.PatchRel32(skip.Item1, x.Position);
            x.PatchRel32(skip.Item2, x.Position);
        }

        private static void EmitLoadCount(X64Emitter x, X64RegPlan p, X64Reg dst)
        {
            if (p.CompileMode == X86CompileMode.Chain)
                x.MovReg32Reg32(dst, X86BlockEmitter.ChainCountReg);
            else
                EmitMov32RegMem(x, dst, p.CPrBase, p.CprOffsetFromBase(CprOff(9)));
        }

        // mfps rt, 0 / mfpc rt, n
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitReadPerf(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if ((op.u32 & 1) == 0)
                return EmitMfc0Default(x, p, GprOff(op.Rt), CprOff(PCCR));

            int n = (int)(op.u32 >> 1) & 1;
            EmitMov32RegMem(x, p.T0, p.CPrBase, p.CprOffsetFromBase(CprOff(PCR0 + n)));
            (int, int) skip = EmitPerfCountsCycles(x, p, n, p.T1);
            EmitLoadCount(x, p, p.T1);
            x.Add32RegReg(p.T0, p.T1);
            PatchPerfSkip(x, skip);
            x.SignExtend32To64(p.T0);
            x.MovMem64(p.GPrBase, GprOff(op.Rt), p.T0);
            return true;
        }

        // mtps rt, 0 / mtpc rt, n
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitWritePerf(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if ((op.u32 & 1) != 0)
            {
                int n = (int)(op.u32 >> 1) & 1;
                EmitMov32RegMem(x, p.T0, p.GPrBase, GprOff(op.Rt));
                (int, int) skip = EmitPerfCountsCycles(x, p, n, p.T1);
                EmitLoadCount(x, p, p.T1);
                x.Sub32RegReg(p.T0, p.T1);
                PatchPerfSkip(x, skip);
                EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(CprOff(PCR0 + n)), p.T0);
                return true;
            }

            EmitLoadCount(x, p, p.T1);
            for (int n = 0; n < 2; n++)
            {
                (int, int) skip = EmitPerfCountsCycles(x, p, n, p.T0);
                x.Add32MemReg(p.CPrBase, p.CprOffsetFromBase(CprOff(PCR0 + n)), p.T1);
                PatchPerfSkip(x, skip);
            }
            EmitMov32RegMem(x, p.T0, p.GPrBase, GprOff(op.Rt));
            EmitAnd32RegImm32(x, p.T0, unchecked((int)PCCR_WRITABLE));
            EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(CprOff(PCCR)), p.T0);
            for (int n = 0; n < 2; n++)
            {
                (int, int) skip = EmitPerfCountsCycles(x, p, n, p.T0);
                x.Sub32MemReg(p.CPrBase, p.CprOffsetFromBase(CprOff(PCR0 + n)), p.T1);
                PatchPerfSkip(x, skip);
            }
            return true;
        }

        private static bool EmitMfc0Reserved(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegImm32(x, p.T0, 0);
            x.MovMem64(p.GPrBase, rtOff, p.T0);
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMtc0Count(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.GPrBase, rtOff);

            // Rebase the VU clocks by the same jump, for the reason the interpreter's
            // MTC0 COUNT spells out: they are differences against COUNT, so renumbering
            // COUNT without moving them makes every owed figure meaningless.
            // T1 = newCOUNT - oldCOUNT, added to each unit's clock before COUNT moves.
            // The chain frame below consumes T1 too, so it is always computed.
            x.MovReg32Reg32(p.T1, p.T0);
            if (p.CompileMode == X86CompileMode.Chain)
                x.Sub32RegReg(p.T1, X86BlockEmitter.ChainCountReg);
            else
                x.Sub32(p.T1, p.CPrBase, p.CprOffsetFromBase(rdOff));

            if (NativeVu0Count != 0)
            {
                x.MovReg64Imm64(p.T2, (long)NativeVu0Count);
                x.Add32MemReg(p.T2, 0, p.T1);
            }
            if (NativeVu1Count != 0)
            {
                x.MovReg64Imm64(p.T2, (long)NativeVu1Count);
                x.Add32MemReg(p.T2, 0, p.T1);
            }
            // The EE timers are owed COUNT - LastEECount: the same jump keeps that unchanged.
            x.MovReg64Imm64(p.T2, (long)PX86.PS2Emulator.HWController.EETimers.LastEECountAddress);
            x.Add32MemReg(p.T2, 0, p.T1);
            // Running performance counters are kept against COUNT too.
            for (int n = 0; n < 2; n++)
            {
                (int, int) skip = EmitPerfCountsCycles(x, p, n, p.T2);
                x.Sub32MemReg(p.CPrBase, p.CprOffsetFromBase(CprOff(PCR0 + n)), p.T1);
                PatchPerfSkip(x, skip);
            }

            if (p.CompileMode == X86CompileMode.Chain)
            {
                // RunX86Chain measures successful work as COUNT - invocationStartCOUNT.
                // MTC0 COUNT renumbers the architectural counter; apply the same jump
                // to the private invocation origin so elapsed work does not change.
                // Without this, a BIOS COUNT reset can turn an ordinary successful
                // chain return into a large negative value that aliases the exception ABI.
                x.Add32MemReg(X86BlockEmitter.FrameBase, ChainCountStartRsp, p.T1);
                // The budget is an absolute COUNT too: move it by the same jump so the
                // invocation keeps the same remaining allowance.
                x.Add32MemReg(X86BlockEmitter.FrameBase, ChainCycleLimitRsp, p.T1);
                x.MovReg32Reg32(X86BlockEmitter.ChainCountReg, p.T0);
            }
            else
                EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(rdOff), p.T0);
            return true;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMtc0Compare(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.GPrBase, rtOff);
            EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(rdOff), p.T0);
            EmitAndMem32Imm32(x, p.CPrBase, p.CprOffsetFromBase(CprOff(CP0_CAUSE)), unchecked((int)~0x00008000u));
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMtc0Cause(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.GPrBase, rtOff);
            EmitMov32RegMem(x, p.T1, p.CPrBase, p.CprOffsetFromBase(rdOff));
            EmitAnd32RegImm32(x, p.T1, unchecked((int)~0x00000300u));
            EmitAnd32RegImm32(x, p.T0, 0x00000300);
            EmitOr32RegReg(x, p.T1, p.T0);
            EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(rdOff), p.T1);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMtc0Config(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.GPrBase, rtOff);
            EmitAnd32RegImm32(x, p.T0, unchecked((int)~0x00000FC0u));
            EmitOr32RegImm32(x, p.T0, 0x00000440);
            EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(rdOff), p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitMtc0Default(X64Emitter x, X64RegPlan p, int rtOff, int rdOff)
        {
            EmitMov32RegMem(x, p.T0, p.GPrBase, rtOff);
            EmitMovMem32Reg(x, p.CPrBase, p.CprOffsetFromBase(rdOff), p.T0);
            return true;
        }

        private static bool EmitCop0NoOp(X64Emitter x, X64RegPlan p, int rtOff, int rdOff) => true;

        // COP0 branch instructions are block-control instructions, not raw register ops.
        // The scanner/branch owner must emit branch+delay-slot shaped terminal paths.
        // Do not use generic BranchTaken/BranchNotTaken fields here.
        public static bool Emitx86_BC0F(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  => true;
        public static bool Emitx86_BC0FL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => true;
        public static bool Emitx86_BC0T(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  => true;
        public static bool Emitx86_BC0TL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => true;

        // BIOS-only / helper-heavy for now. Bounce to interpreter until CPU-context/TLB helper call ABI exists.
        public static bool Emitx86_TLBP(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  => false;
        public static bool Emitx86_TLBR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  => false;
        public static bool Emitx86_TLBWI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => false;
        public static bool Emitx86_TLBWR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => false;

        private static byte Low3(X64Reg r) => (byte)((byte)r & 7);
        private static bool High(X64Reg r) => ((byte)r & 8) != 0;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void Rex(X64Emitter x, bool w, X64Reg reg, X64Reg rm)
        {
            byte rex = 0x40;
            if (w) rex |= 0x08;
            if (High(reg)) rex |= 0x04;
            if (High(rm)) rex |= 0x01;
            if (rex != 0x40) x.U8(rex);
        }

        // Shortest [base+disp] form, as X64Emitter.ModRmDisp32.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ModRmDisp32(X64Emitter x, byte regField, X64Reg baseReg, int disp)
        {
            byte b = Low3(baseReg);
            byte reg = (byte)((regField & 7) << 3);
            if (disp == 0 && b != 5)
            {
                x.U8((byte)(reg | b));
                if (b == 4) x.U8(0x24); // rsp/r12 base needs SIB
            }
            else if (disp >= -128 && disp <= 127)
            {
                x.U8((byte)(0x40 | reg | b));
                if (b == 4) x.U8(0x24);
                x.U8((byte)disp);
            }
            else
            {
                x.U8((byte)(0x80 | reg | b));
                if (b == 4) x.U8(0x24);
                x.I32(disp);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ModRmRegReg(X64Emitter x, X64Reg regField, X64Reg rmReg)
        {
            x.U8((byte)(0xC0 | (Low3(regField) << 3) | Low3(rmReg)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitMov32RegMem(X64Emitter x, X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(x, false, dst, baseReg);
            x.U8(0x8B);
            ModRmDisp32(x, Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitMovMem32Reg(X64Emitter x, X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(x, false, src, baseReg);
            x.U8(0x89);
            ModRmDisp32(x, Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitMov32RegImm32(X64Emitter x, X64Reg dst, int imm)
        {
            if (High(dst)) x.U8(0x41);
            x.U8((byte)(0xB8 + Low3(dst)));
            x.I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSub32RegImm8(X64Emitter x, X64Reg dst, byte imm)
        {
            Rex(x, false, (X64Reg)5, dst);
            x.U8(0x83);
            x.U8((byte)(0xE8 | Low3(dst)));
            x.U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitCmp32RegImm8(X64Emitter x, X64Reg dst, byte imm)
        {
            Rex(x, false, (X64Reg)7, dst);
            x.U8(0x83);
            x.U8((byte)(0xF8 | Low3(dst)));
            x.U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitJaeRel32Placeholder(X64Emitter x)
        {
            x.U8(0x0F);
            x.U8(0x83);
            return x.ReserveI32();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitJzRel32Placeholder(X64Emitter x)
        {
            x.U8(0x0F);
            x.U8(0x84);
            return x.ReserveI32();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitJnzRel32Placeholder(X64Emitter x)
        {
            x.U8(0x0F);
            x.U8(0x85);
            return x.ReserveI32();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitAnd32RegImm32(X64Emitter x, X64Reg dst, int imm)
        {
            Rex(x, false, (X64Reg)4, dst);
            x.U8(0x81);
            x.U8((byte)(0xE0 | Low3(dst)));
            x.I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitOr32RegImm32(X64Emitter x, X64Reg dst, int imm)
        {
            Rex(x, false, (X64Reg)1, dst);
            x.U8(0x81);
            x.U8((byte)(0xC8 | Low3(dst)));
            x.I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitOr32RegReg(X64Emitter x, X64Reg dst, X64Reg src)
        {
            Rex(x, false, src, dst);
            x.U8(0x09);
            ModRmRegReg(x, src, dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitAndMem32Imm32(X64Emitter x, X64Reg baseReg, int disp, int imm)
        {
            Rex(x, false, (X64Reg)4, baseReg);
            x.U8(0x81);
            ModRmDisp32(x, 4, baseReg, disp);
            x.I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitTestMem32Imm32(X64Emitter x, X64Reg baseReg, int disp, int imm)
        {
            Rex(x, false, (X64Reg)0, baseReg);
            x.U8(0xF7);                 // TEST r/m32, imm32
            ModRmDisp32(x, 0, baseReg, disp); // /0
            x.I32(imm);
        }
    }
}
    }
}
