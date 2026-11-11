using PX86;
using static global::PX86.PS2Emulator.EE.EE;


namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
    public static class PSet
    {
        private const int GprShift = X64RegPlan.Register128Shift;
        private const int HiloShift = X64RegPlan.Register128Shift;
        private static int GprOff(int r) => X64RegPlan.GprOffset(r);
        private static int GprLaneOff(int r, int laneOffset) => X64RegPlan.GprOffset(r) + laneOffset;
        private static int HiLoSaOff(int slot) => X64RegPlan.HiLoSaOffset(slot);

        private const int LO64 = 0; // u64_1 FieldOffset(0)
        private const int HI64 = 8; // u64_3 FieldOffset(8)

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void StageOneSource128(X64Emitter x, X64RegPlan p, int src)
        {
            x.MovdquLoad(2, p.GPrBase, src);
            x.MovdquStore(X86BlockEmitter.FrameBase, X86BlockEmitter.LocalPackedScratch0Rsp, 2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void StageTwoSources128(X64Emitter x, X64RegPlan p, int rs, int rt)
        {
            x.MovdquLoad(2, p.GPrBase, rs);
            x.MovdquStore(X86BlockEmitter.FrameBase, X86BlockEmitter.LocalPackedScratch0Rsp, 2);
            x.MovdquLoad(2, p.GPrBase, rt);
            x.MovdquStore(X86BlockEmitter.FrameBase, X86BlockEmitter.LocalPackedScratch1Rsp, 2);
        }

        private static readonly X86NativeEmitter[] Emitters = BuildEmitters();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static X86NativeEmitter[] BuildEmitters()
        {
            X86NativeEmitter[] table = new X86NativeEmitter[4096];
            table[R5900.OpIndexes.ASM_PADDB] = Emitx86_PADDB;
            table[R5900.OpIndexes.ASM_PADDH] = Emitx86_PADDH;
            table[R5900.OpIndexes.ASM_PADDSB] = Emitx86_PADDSB;
            table[R5900.OpIndexes.ASM_PADDSH] = Emitx86_PADDSH;
            table[R5900.OpIndexes.ASM_PADDUB] = Emitx86_PADDUB;
            table[R5900.OpIndexes.ASM_PADDUH] = Emitx86_PADDUH;
            table[R5900.OpIndexes.ASM_PSUBB] = Emitx86_PSUBB;
            table[R5900.OpIndexes.ASM_PSUBH] = Emitx86_PSUBH;
            table[R5900.OpIndexes.ASM_PSUBSB] = Emitx86_PSUBSB;
            table[R5900.OpIndexes.ASM_PSUBSH] = Emitx86_PSUBSH;
            table[R5900.OpIndexes.ASM_PSUBUB] = Emitx86_PSUBUB;
            table[R5900.OpIndexes.ASM_PSUBUH] = Emitx86_PSUBUH;
            table[R5900.OpIndexes.ASM_PCEQB] = Emitx86_PCEQB;
            table[R5900.OpIndexes.ASM_PCEQH] = Emitx86_PCEQH;
            table[R5900.OpIndexes.ASM_PCGTB] = Emitx86_PCGTB;
            table[R5900.OpIndexes.ASM_PCGTH] = Emitx86_PCGTH;
            table[R5900.OpIndexes.ASM_PAND] = Emitx86_PAND;
            table[R5900.OpIndexes.ASM_POR] = Emitx86_POR;
            table[R5900.OpIndexes.ASM_PNOR] = Emitx86_PNOR;
            table[R5900.OpIndexes.ASM_PXOR] = Emitx86_PXOR;
            table[R5900.OpIndexes.ASM_PADDW] = Emitx86_PADDW;
            table[R5900.OpIndexes.ASM_PSUBW] = Emitx86_PSUBW;
            table[R5900.OpIndexes.ASM_PCEQW] = Emitx86_PCEQW;
            table[R5900.OpIndexes.ASM_PCGTW] = Emitx86_PCGTW;
            table[R5900.OpIndexes.ASM_PMAXW] = Emitx86_PMAXW;
            table[R5900.OpIndexes.ASM_PMINW] = Emitx86_PMINW;
            table[R5900.OpIndexes.ASM_PABSW] = Emitx86_PABSW;
            table[R5900.OpIndexes.ASM_PMAXH] = Emitx86_PMAXH;
            table[R5900.OpIndexes.ASM_PMINH] = Emitx86_PMINH;
            table[R5900.OpIndexes.ASM_PABSH] = Emitx86_PABSH;
            table[R5900.OpIndexes.ASM_PADDSW] = Emitx86_PADDSW;
            table[R5900.OpIndexes.ASM_PADDUW] = Emitx86_PADDUW;
            table[R5900.OpIndexes.ASM_PSUBSW] = Emitx86_PSUBSW;
            table[R5900.OpIndexes.ASM_PSUBUW] = Emitx86_PSUBUW;
            table[R5900.OpIndexes.ASM_PCPYH] = Emitx86_PCPYH;
            table[R5900.OpIndexes.ASM_PREVH] = Emitx86_PREVH;
            table[R5900.OpIndexes.ASM_PPACH] = Emitx86_PPACH;
            table[R5900.OpIndexes.ASM_PPACB] = Emitx86_PPACB;
            table[R5900.OpIndexes.ASM_PSLLH] = Emitx86_PSLLH;
            table[R5900.OpIndexes.ASM_PSLLW] = Emitx86_PSLLW;
            table[R5900.OpIndexes.ASM_PSRLH] = Emitx86_PSRLH;
            table[R5900.OpIndexes.ASM_PSRLW] = Emitx86_PSRLW;
            table[R5900.OpIndexes.ASM_PSRAH] = Emitx86_PSRAH;
            table[R5900.OpIndexes.ASM_PSRAW] = Emitx86_PSRAW;
            table[R5900.OpIndexes.ASM_PMFHI] = Emitx86_PMFHI;
            table[R5900.OpIndexes.ASM_PMFLO] = Emitx86_PMFLO;
            table[R5900.OpIndexes.ASM_PMTHI] = Emitx86_PMTHI;
            table[R5900.OpIndexes.ASM_PMTLO] = Emitx86_PMTLO;
            table[R5900.OpIndexes.ASM_PCPYLD] = Emitx86_PCPYLD;
            table[R5900.OpIndexes.ASM_PCPYUD] = Emitx86_PCPYUD;
            table[R5900.OpIndexes.ASM_PPACW] = Emitx86_PPACW;
            table[R5900.OpIndexes.ASM_PROT3W] = Emitx86_PROT3W;
            table[R5900.OpIndexes.ASM_MTSAB] = Emitx86_MTSAB;
            table[R5900.OpIndexes.ASM_MTSAH] = Emitx86_MTSAH;
            table[R5900.OpIndexes.ASM_PEXTLB] = Emitx86_PEXTLB;
            table[R5900.OpIndexes.ASM_PEXTLH] = Emitx86_PEXTLH;
            table[R5900.OpIndexes.ASM_PEXTLW] = Emitx86_PEXTLW;
            table[R5900.OpIndexes.ASM_PEXTUB] = Emitx86_PEXTUB;
            table[R5900.OpIndexes.ASM_PEXTUH] = Emitx86_PEXTUH;
            table[R5900.OpIndexes.ASM_PEXTUW] = Emitx86_PEXTUW;
            table[R5900.OpIndexes.ASM_PEXT5] = Emitx86_PEXT5;
            table[R5900.OpIndexes.ASM_PPAC5] = Emitx86_PPAC5;
            table[R5900.OpIndexes.ASM_PMFHL_LW] = Emitx86_PMFHL_LW;
            table[R5900.OpIndexes.ASM_PMFHL_UW] = Emitx86_PMFHL_UW;
            table[R5900.OpIndexes.ASM_PMTHL_LW] = Emitx86_PMTHL_LW;
            table[R5900.OpIndexes.ASM_PLZCW] = Emitx86_PLZCW;
            table[R5900.OpIndexes.ASM_PSLLVW] = Emitx86_PSLLVW;
            table[R5900.OpIndexes.ASM_PSRLVW] = Emitx86_PSRLVW;
            table[R5900.OpIndexes.ASM_PSRAVW] = Emitx86_PSRAVW;
            table[R5900.OpIndexes.ASM_QFSRV] = Emitx86_QFSRV;
            table[R5900.OpIndexes.ASM_PREF] = Emitx86_PREF;
            table[R5900.OpIndexes.ASM_PEXCH] = Emitx86_PEXCH;
            table[R5900.OpIndexes.ASM_PEXCW] = Emitx86_PEXCW;
            table[R5900.OpIndexes.ASM_PEXEH] = Emitx86_PEXEH;
            table[R5900.OpIndexes.ASM_PEXEW] = Emitx86_PEXEW;
            table[R5900.OpIndexes.ASM_PMFHL_LH] = Emitx86_PMFHL_LH;
            table[R5900.OpIndexes.ASM_PMFHL_SH] = Emitx86_PMFHL_SH;
            table[R5900.OpIndexes.ASM_PADSBH] = Emitx86_PADSBH;
            table[R5900.OpIndexes.ASM_PINTEH] = Emitx86_PINTEH;
            table[R5900.OpIndexes.ASM_PINTH] = Emitx86_PINTH;
            table[R5900.OpIndexes.ASM_PMULTH] = Emitx86_PMULTH;
            table[R5900.OpIndexes.ASM_PMULTW] = Emitx86_PMULTW;
            table[R5900.OpIndexes.ASM_PMULTUW] = Emitx86_PMULTUW;
            table[R5900.OpIndexes.ASM_PMADDUW] = Emitx86_PMADDUW;
            table[R5900.OpIndexes.ASM_PMADDW] = Emitx86_PMADDW;
            table[R5900.OpIndexes.ASM_PMADDH] = Emitx86_PMADDH;
            table[R5900.OpIndexes.ASM_PMSUBH] = Emitx86_PMSUBH;
            table[R5900.OpIndexes.ASM_PMSUBW] = Emitx86_PMSUBW;
            table[R5900.OpIndexes.ASM_PHMADH] = Emitx86_PHMADH;
            table[R5900.OpIndexes.ASM_PHMSBH] = Emitx86_PHMSBH;
            table[R5900.OpIndexes.ASM_PMFHL_SLW] = Emitx86_PMFHL_SLW;
            table[R5900.OpIndexes.ASM_PDIVBW] = Emitx86_PDIVBW;
            table[R5900.OpIndexes.ASM_PDIVUW] = Emitx86_PDIVUW;
            table[R5900.OpIndexes.ASM_PDIVW] = Emitx86_PDIVW;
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
        public static bool Emitx86_PAND(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;

            x.Mov64(p.T0, p.GPrBase, rs + LO64);
            x.And64(p.T0, p.GPrBase, rt + LO64);
            x.MovMem64(p.GPrBase, rd + LO64, p.T0);

            x.Mov64(p.T0, p.GPrBase, rs + HI64);
            x.And64(p.T0, p.GPrBase, rt + HI64);
            x.MovMem64(p.GPrBase, rd + HI64, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_POR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;

            x.Mov64(p.T0, p.GPrBase, rs + LO64);
            x.Or64(p.T0, p.GPrBase, rt + LO64);
            x.MovMem64(p.GPrBase, rd + LO64, p.T0);

            x.Mov64(p.T0, p.GPrBase, rs + HI64);
            x.Or64(p.T0, p.GPrBase, rt + HI64);
            x.MovMem64(p.GPrBase, rd + HI64, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PNOR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;

            x.Mov64(p.T0, p.GPrBase, rs + LO64);
            x.Or64(p.T0, p.GPrBase, rt + LO64);
            x.Not64(p.T0);
            x.MovMem64(p.GPrBase, rd + LO64, p.T0);

            x.Mov64(p.T0, p.GPrBase, rs + HI64);
            x.Or64(p.T0, p.GPrBase, rt + HI64);
            x.Not64(p.T0);
            x.MovMem64(p.GPrBase, rd + HI64, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PXOR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;

            x.Mov64(p.T0, p.GPrBase, rs + LO64);
            x.Xor64(p.T0, p.GPrBase, rt + LO64);
            x.MovMem64(p.GPrBase, rd + LO64, p.T0);

            x.Mov64(p.T0, p.GPrBase, rs + HI64);
            x.Xor64(p.T0, p.GPrBase, rt + HI64);
            x.MovMem64(p.GPrBase, rd + HI64, p.T0);
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // paddw rd, rs, rt: four u32 wraparound adds.  SSE2 paddd exactly matches lane wraparound.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Paddd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // psubw rd, rs, rt: four u32 wraparound subtracts.  SSE2 psubd exactly matches lane wraparound.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Psubd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCEQW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pceqw rd, rs, rt: four signed/unsigned-equal u32 masks. SSE2 pcmpeqd emits all-ones/zero masks.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Pcmpeqd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCGTW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pcgtw rd, rs, rt: four signed greater-than u32 masks. SSE2 pcmpgtd matches the interpreter mask result.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Pcmpgtd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitWordAdd(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Add32(p.T0, p.GPrBase, rt + lane);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitWordSub(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Sub32(p.T0, p.GPrBase, rt + lane);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitWordCompareMask(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane, bool equal = false, bool greaterSigned = false)
        {
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Mov32(p.T1, p.GPrBase, rt + lane);
            x.Cmp32RegReg(p.T0, p.T1);
            x.MovReg32Imm32(p.T0, 0);

            int skip;
            if (equal)
                skip = x.JnzRel32Placeholder();   // not equal -> keep 0
            else if (greaterSigned)
                skip = x.JleRel32Placeholder();   // not greater -> keep 0
            else
                skip = x.JmpRel32Placeholder();

            x.MovReg32Imm32(p.T0, -1);
            x.PatchRel32(skip, x.Position);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMAXW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // SSE4.1 PMAXSD compares all four signed dwords at once.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Pmaxsd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMINW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // SSE4.1 PMINSD compares all four signed dwords at once.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Pminsd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PABSW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // PABSD keeps INT_MIN as 0x80000000; unsigned PMINUD clamps that one
            // exceptional magnitude to INT_MAX, as required by the EE.
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.Pabsd(0, 0);
            x.Pcmpeqd(1, 1);
            x.PsrldImm(1, 1);
            x.Pminud(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitWordMinMax(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane, bool wantMax)
        {
            // Branchless scalar dword min/max. SSE2 has no pmaxsd/pminsd, so avoid lane branches with cmov.
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Mov32(p.T1, p.GPrBase, rt + lane);
            x.Cmp32RegReg(p.T0, p.T1);
            if (wantMax) x.Cmovl32RegReg(p.T0, p.T1);
            else         x.Cmovg32RegReg(p.T0, p.T1);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitWordAbsClamp(X64Emitter x, X64RegPlan p, int rt, int rd, int lane)
        {
            // Branchless abs with PS2 clamp: INT_MIN becomes INT_MAX.
            x.Mov32(p.T0, p.GPrBase, rt + lane);
            x.MovReg32Reg32(p.T1, p.T0);
            x.Sar32Imm(p.T1, 31);
            x.Xor32RegReg(p.T0, p.T1);
            x.Sub32RegReg(p.T0, p.T1);
            x.MovReg32Imm32(p.T2, int.MaxValue);
            x.Cmp32Imm(p.T0, unchecked((int)0x80000000u));
            x.Cmove32RegReg(p.T0, p.T2);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitHalfAbsClamp(X64Emitter x, X64RegPlan p, int rt, int rd, int lane)
        {
            // Branch-light signed half abs with PS2 clamp: -32768 -> 32767.
            x.Movsx32FromMem16(p.T0, p.GPrBase, rt + lane);
            x.MovReg32Reg32(p.T1, p.T0);
            x.Sar32Imm(p.T1, 31);
            x.Xor32RegReg(p.T0, p.T1);
            x.Sub32RegReg(p.T0, p.T1);
            x.Cmp32Imm(p.T0, 0x7FFF);
            int inRange = x.JleRel32Placeholder();
            x.MovReg32Imm32(p.T0, 0x7FFF);
            x.PatchRel32(inRange, x.Position);
            x.MovMem16FromReg16(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitDwordSaturatingSignedAdd(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Movsxd64FromMem32(p.T0, p.GPrBase, rs + lane);
            x.Movsxd64FromMem32(p.T1, p.GPrBase, rt + lane);
            x.Add64RegReg(p.T0, p.T1);
            EmitClampSigned64ToSigned32(x, p, p.T0);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitDwordSaturatingSignedSub(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Movsxd64FromMem32(p.T0, p.GPrBase, rs + lane);
            x.Movsxd64FromMem32(p.T1, p.GPrBase, rt + lane);
            x.Sub64RegReg(p.T0, p.T1);
            EmitClampSigned64ToSigned32(x, p, p.T0);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitClampSigned64ToSigned32(X64Emitter x, X64RegPlan p, X64Reg value)
        {
            // Branchless signed 64->signed 32 saturation. This keeps PADDSW/PSUBSW exact while avoiding two emitted jumps per lane.
            x.MovReg64Imm32(p.T2, 0x7FFFFFFF);
            x.Cmp64Imm(value, 0x7FFFFFFF);
            x.Cmovg64RegReg(value, p.T2);
            x.MovReg64Imm32(p.T2, unchecked((int)0x80000000u));
            x.Cmp64Imm(value, unchecked((int)0x80000000u));
            x.Cmovl64RegReg(value, p.T2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitDwordSaturatingUnsignedAdd(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            // Branchless unsigned dword saturating add: result = carry ? 0xffffffff : sum.
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Mov32(p.T1, p.GPrBase, rt + lane);
            x.MovReg32Imm32(p.T2, -1);
            x.Add32RegReg(p.T0, p.T1);
            x.Cmovb32RegReg(p.T0, p.T2);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitDwordSaturatingUnsignedSub(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            // Branchless unsigned dword saturating subtract: result = borrow ? 0 : diff.
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Mov32(p.T1, p.GPrBase, rt + lane);
            x.MovReg32Imm32(p.T2, 0);
            x.Sub32RegReg(p.T0, p.T1);
            x.Cmovb32RegReg(p.T0, p.T2);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMFHI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rd = op.Rd << GprShift;

            x.Mov64(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift));
            x.MovMem64(p.GPrBase, rd + LO64, p.T0);

            x.Mov64(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift));
            x.MovMem64(p.GPrBase, rd + HI64, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMFLO(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rd = op.Rd << GprShift;

            x.Mov64(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift));
            x.MovMem64(p.GPrBase, rd + LO64, p.T0);

            x.Mov64(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift));
            x.MovMem64(p.GPrBase, rd + HI64, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMTHI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift;

            x.Mov64(p.T0, p.GPrBase, rs + LO64);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);

            x.Mov64(p.T0, p.GPrBase, rs + HI64);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMTLO(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift;

            x.Mov64(p.T0, p.GPrBase, rs + LO64);
            x.MovMem64(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T0);

            x.Mov64(p.T0, p.GPrBase, rs + HI64);
            x.MovMem64(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCPYLD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Punpcklqdq(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCPYUD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Punpckhqdq(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PROT3W(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.Pshufd(0, 0, 0xC9); // w1,w2,w0,w3
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MTSAB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, op.Rs << GprShift);
            x.And32Imm(p.T0, 0xF);
            x.Xor32Imm(p.T0, op.Imm & 0xF);
            x.MovMem32(p.HIloSA1Base, p.ResolveHiLoSa1Offset(2 << HiloShift), p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MTSAH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, op.Rs << GprShift);
            x.And32Imm(p.T0, 0x7);
            x.Xor32Imm(p.T0, op.Imm & 0x7);
            x.Shl32Imm(p.T0, 1);
            x.MovMem32(p.HIloSA1Base, p.ResolveHiLoSa1Offset(2 << HiloShift), p.T0);
            return true;
        }

        private delegate void PackedBinaryEmitter(X64Emitter x, byte dst, byte src);
        private delegate void PackedShiftEmitter(X64Emitter x, byte dst, byte shift);

        private static readonly PackedBinaryEmitter[] PackedSaturatingBinaryEmitters =
        {
            static (x, d, s) => x.Paddsb(d, s),
            static (x, d, s) => x.Paddsw(d, s),
            static (x, d, s) => x.Paddusb(d, s),
            static (x, d, s) => x.Paddusw(d, s),
            static (x, d, s) => x.Psubsb(d, s),
            static (x, d, s) => x.Psubsw(d, s),
            static (x, d, s) => x.Psubusb(d, s),
            static (x, d, s) => x.Psubusw(d, s)
        };

        private static readonly PackedBinaryEmitter[] PackedBinaryEmitters =
        {
            static (x, d, s) => x.Paddb(d, s),
            static (x, d, s) => x.Paddw(d, s),
            static (x, d, s) => x.Psubb(d, s),
            static (x, d, s) => x.Psubw(d, s),
            static (x, d, s) => x.Pcmpeqb(d, s),
            static (x, d, s) => x.Pcmpeqw(d, s),
            static (x, d, s) => x.Pcmpgtb(d, s),
            static (x, d, s) => x.Pcmpgtw(d, s)
        };

        private static readonly PackedShiftEmitter[] PackedShiftEmitters =
        {
            static (x, d, sa) => x.PsllwImm(d, sa),
            static (x, d, sa) => x.PslldImm(d, sa),
            static (x, d, sa) => x.PsrlwImm(d, sa),
            static (x, d, sa) => x.PsrldImm(d, sa),
            static (x, d, sa) => x.PsrawImm(d, sa),
            static (x, d, sa) => x.PsradImm(d, sa)
        };

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPackedSaturatingBinary128(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, byte mode)
        {
            if (op.Rd == 0) return;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;

            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);

            PackedSaturatingBinaryEmitters[mode](x, 0, 1);

            x.MovdquStore(p.GPrBase, rd, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDSB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: signed byte saturating add per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDSH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: signed halfword saturating add per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 1);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: unsigned byte saturating add per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 2);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDUH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: unsigned halfword saturating add per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 3);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBSB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: signed byte saturating subtract per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 4);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBSH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: signed halfword saturating subtract per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 5);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: unsigned byte saturating subtract per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 6);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBUH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: unsigned halfword saturating subtract per lane.
            EmitPackedSaturatingBinary128(x, p, ref op, 7);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PPACW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Pshufd(0, 0, 0x88); // low qword = rt.w0, rt.w2
            x.Pshufd(1, 1, 0x88); // low qword = rs.w0, rs.w2
            x.Punpcklqdq(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPackedBinary128(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, byte mode)
        {
            if (op.Rd == 0) return;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;

            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);

            PackedBinaryEmitters[mode](x, 0, 1);

            x.MovdquStore(p.GPrBase, rd, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: each byte lane = (signed byte rs + signed byte rt) & 255.
            EmitPackedBinary128(x, p, ref op, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: each half lane = (signed half rs + signed half rt) & 65535.
            EmitPackedBinary128(x, p, ref op, 1);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: each byte lane = (signed byte rs - signed byte rt) & 255.
            EmitPackedBinary128(x, p, ref op, 2);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: each half lane = (signed half rs - signed half rt) & 65535.
            EmitPackedBinary128(x, p, ref op, 3);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCEQB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: each byte lane = -1 when equal else 0.
            EmitPackedBinary128(x, p, ref op, 4);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCEQH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: each half lane = -1 when equal else 0.
            EmitPackedBinary128(x, p, ref op, 5);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCGTB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: signed byte compare, -1 when rs > rt else 0.
            EmitPackedBinary128(x, p, ref op, 6);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCGTH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter: signed half compare, -1 when rs > rt else 0.
            EmitPackedBinary128(x, p, ref op, 7);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPackedShift128(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, byte mode, byte shiftMask)
        {
            if (op.Rd == 0) return;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            byte sa = (byte)(op.Sa & shiftMask);

            x.MovdquLoad(0, p.GPrBase, rt);

            PackedShiftEmitters[mode](x, 0, sa);

            x.MovdquStore(p.GPrBase, rd, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSLLH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPackedShift128(x, p, ref op, 0, 0x0F);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSLLW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPackedShift128(x, p, ref op, 1, 0x1F);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSRLH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPackedShift128(x, p, ref op, 2, 0x0F);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSRLW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPackedShift128(x, p, ref op, 3, 0x1F);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSRAH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPackedShift128(x, p, ref op, 4, 0x0F);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSRAW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPackedShift128(x, p, ref op, 5, 0x1F);
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXTLW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Punpckldq(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXTUW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Punpckhdq(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPext5Lane(X64Emitter x, X64RegPlan p, int rt, int rd, int lane)
        {
            x.Mov32(p.T0, p.GPrBase, rt + lane);

            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, 0x00008000);
            x.Shl32Imm(p.T1, 16);

            x.MovReg32Reg32(p.T2, p.T0);
            x.And32Imm(p.T2, 0x00007C00);
            x.Shl32Imm(p.T2, 9);
            x.Or32RegReg(p.T1, p.T2);

            x.MovReg32Reg32(p.T2, p.T0);
            x.And32Imm(p.T2, 0x000003E0);
            x.Shl32Imm(p.T2, 6);
            x.Or32RegReg(p.T1, p.T2);

            x.And32Imm(p.T0, 0x0000001F);
            x.Shl32Imm(p.T0, 3);
            x.Or32RegReg(p.T1, p.T0);

            x.MovMem32(p.GPrBase, rd + lane, p.T1);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXT5(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pext5 rd, rt: expand four packed 5:5:5:1 values to native words. Existing scalar lane emitter is exact and avoids helper bounce.
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            EmitPext5Lane(x, p, rt, rd, 0);
            EmitPext5Lane(x, p, rt, rd, 4);
            EmitPext5Lane(x, p, rt, rd, 8);
            EmitPext5Lane(x, p, rt, rd, 12);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMFHL_LW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pmfhl.lw rd
            // rd.u32_1=LO.u32_1; rd.u32_2=HI.u32_1; rd.u32_3=LO1.u32_1; rd.u32_4=HI1.u32_1
            if (op.Rd == 0) return true;
            int rd = op.Rd << GprShift;

            x.Mov32(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift));
            x.MovMem32(p.GPrBase, rd + 0, p.T0);
            x.Mov32(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift));
            x.MovMem32(p.GPrBase, rd + 4, p.T0);
            x.Mov32(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift));
            x.MovMem32(p.GPrBase, rd + 8, p.T0);
            x.Mov32(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift));
            x.MovMem32(p.GPrBase, rd + 12, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMFHL_UW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pmfhl.uw rd
            // rd.u32_1=LO.u32_2; rd.u32_2=HI.u32_2; rd.u32_3=LO1.u32_2; rd.u32_4=HI1.u32_2
            if (op.Rd == 0) return true;
            int rd = op.Rd << GprShift;

            x.Mov32(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset((1 << HiloShift) + 4));
            x.MovMem32(p.GPrBase, rd + 0, p.T0);
            x.Mov32(p.T0, p.HIloSABase, p.ResolveHiLoSaOffset((0 << HiloShift) + 4));
            x.MovMem32(p.GPrBase, rd + 4, p.T0);
            x.Mov32(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset((1 << HiloShift) + 4));
            x.MovMem32(p.GPrBase, rd + 8, p.T0);
            x.Mov32(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset((0 << HiloShift) + 4));
            x.MovMem32(p.GPrBase, rd + 12, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMTHL_LW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pmthl.lw rs
            // LO.u32_1=rs.u32_1; HI.u32_1=rs.u32_2; LO1.u32_1=rs.u32_3; HI1.u32_1=rs.u32_4
            int rs = op.Rs << GprShift;

            x.Mov32(p.T0, p.GPrBase, rs + 0);
            x.MovMem32(p.HIloSABase, p.ResolveHiLoSaOffset(1 << HiloShift), p.T0);
            x.Mov32(p.T0, p.GPrBase, rs + 4);
            x.MovMem32(p.HIloSABase, p.ResolveHiLoSaOffset(0 << HiloShift), p.T0);
            x.Mov32(p.T0, p.GPrBase, rs + 8);
            x.MovMem32(p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift), p.T0);
            x.Mov32(p.T0, p.GPrBase, rs + 12);
            x.MovMem32(p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift), p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMAXH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Pmaxsw(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMINH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.Pminsw(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PABSH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Exact PS2 behavior: signed halfword ABS with 0x8000 clamped to 0x7FFF.
            // SSE2 path: mask=x>>15; abs=(x^mask)-mask; min(abs, 0x7FFF).
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquReg(1, 0);
            x.PsrawImm(1, 15);
            x.PxorXmm(0, 1);
            x.Psubw(0, 1);
            x.Pcmpeqw(1, 1);
            x.PsrlwImm(1, 1);
            x.Pminsw(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPackedSaturatedWords(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, bool subtract, bool unsignedSaturation)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.MovdquReg(2, 0); // original a

            if (unsignedSaturation)
            {
                if (subtract) x.Psubd(0, 1); else x.Paddd(0, 1);
                // XORing the sign bit maps unsigned ordering to signed ordering.
                x.Pcmpeqd(3, 3);
                x.PslldImm(3, 31);
                if (subtract)
                {
                    x.PxorXmm(1, 3);
                    x.PxorXmm(2, 3);
                    x.Pcmpgtd(1, 2); // unsigned b > a: borrow
                    x.PandnXmm(1, 0); // borrowed lanes saturate to zero
                    x.MovdquStore(p.GPrBase, rd, 1);
                }
                else
                {
                    x.PxorXmm(2, 3);
                    x.PxorXmm(3, 0);
                    x.Pcmpgtd(2, 3); // unsigned a > wrapped sum: carry
                    x.PorXmm(0, 2); // carried lanes saturate to 0xffffffff
                    x.MovdquStore(p.GPrBase, rd, 0);
                }
                return;
            }

            // Signed overflow: add => ~(a^b)&(a^sum); sub => (a^b)&(a^diff).
            // Arithmetic right shift turns the overflow sign bit into a full mask.
            x.MovdquReg(3, 0);
            x.MovdquReg(4, 0);
            if (subtract) x.Psubd(0, 1); else x.Paddd(0, 1);
            x.PxorXmm(2, 1);
            if (!subtract)
            {
                x.Pcmpeqd(5, 5);
                x.PxorXmm(2, 5);
            }
            x.PxorXmm(3, 0);
            x.PandXmm(2, 3);
            x.PsradImm(2, 31);
            x.PsradImm(4, 31); // negative a => all ones
            x.Pcmpeqd(5, 5);
            x.PsrldImm(5, 1); // INT_MAX in each lane
            x.PxorXmm(4, 5); // INT_MIN when a negative, INT_MAX otherwise
            x.PandXmm(4, 2);
            x.PandnXmm(2, 0);
            x.PorXmm(2, 4);
            x.MovdquStore(p.GPrBase, rd, 2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDSW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            EmitPackedSaturatedWords(x, p, ref op, false, false);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADDUW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            EmitPackedSaturatedWords(x, p, ref op, false, true);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBSW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            EmitPackedSaturatedWords(x, p, ref op, true, false);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSUBUW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            EmitPackedSaturatedWords(x, p, ref op, true, true);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PCPYH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.Pshuflw(0, 0, 0x00); // repeat h0 in low qword
            x.Pshufhw(0, 0, 0x00); // repeat h4 in high qword
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PREVH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // prevh rd, rt: reverse halfwords inside each qword. Two SSE2 shuffles replace eight scalar half copies.
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.Pshuflw(0, 0, 0x1B);
            x.Pshufhw(0, 0, 0x1B);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PPACH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.PslldImm(0, 16);
            x.PsradImm(0, 16); // sign-extend low halves before signed packing
            x.PslldImm(1, 16);
            x.PsradImm(1, 16);
            x.Packssdw(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PPACB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.PsllwImm(0, 8);
            x.PsrlwImm(0, 8); // unsigned low byte of each halfword
            x.PsllwImm(1, 8);
            x.PsrlwImm(1, 8);
            x.Packuswb(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }



        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSignedWordSatAdd(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Movsxd64FromMem32(p.T0, p.GPrBase, rs + lane);
            x.Movsxd64FromMem32(p.T1, p.GPrBase, rt + lane);
            x.Add64RegReg(p.T0, p.T1);
            EmitClampSignedWordFrom64(x, p, rd + lane);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSignedWordSatSub(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Movsxd64FromMem32(p.T0, p.GPrBase, rs + lane);
            x.Movsxd64FromMem32(p.T1, p.GPrBase, rt + lane);
            x.Sub64RegReg(p.T0, p.T1);
            EmitClampSignedWordFrom64(x, p, rd + lane);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitClampSignedWordFrom64(X64Emitter x, X64RegPlan p, int dst)
        {
            x.Cmp64Imm(p.T0, 0x7FFFFFFF);
            int notHigh = x.JleRel32Placeholder();
            x.MovReg32Imm32(p.T0, 0x7FFFFFFF);
            int doneHigh = x.JmpRel32Placeholder();

            x.PatchRel32(notHigh, x.Position);
            x.Cmp64Imm(p.T0, unchecked((int)0x80000000u));
            int notLow = x.JgeRel32Placeholder();
            x.MovReg32Imm32(p.T0, unchecked((int)0x80000000u));
            x.PatchRel32(notLow, x.Position);

            x.PatchRel32(doneHigh, x.Position);
            x.MovMem32(p.GPrBase, dst, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitUnsignedWordSatAdd(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Add32(p.T0, p.GPrBase, rt + lane);
            int noCarry = x.JaeRel32Placeholder();
            x.MovReg32Imm32(p.T0, unchecked((int)0xFFFFFFFFu));
            x.PatchRel32(noCarry, x.Position);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitUnsignedWordSatSub(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int lane)
        {
            x.Mov32(p.T0, p.GPrBase, rs + lane);
            x.Sub32(p.T0, p.GPrBase, rt + lane);
            int noBorrow = x.JaeRel32Placeholder();
            x.MovReg32Imm32(p.T0, 0);
            x.PatchRel32(noBorrow, x.Position);
            x.MovMem32(p.GPrBase, rd + lane, p.T0);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PLZCW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // plzcw rd, rs
            // Interpreter:
            //   loRes = LeadingZeroCount((lo sign set ? ~lo : lo)) - 1;
            //   hiRes = LeadingZeroCount((hi sign set ? ~hi : hi)) - 1;
            //   writes u32_1 and u32_2 only.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rd = op.Rd << GprShift;
            EmitPlzcwLane(x, p, rs + 0, rd + 0);
            EmitPlzcwLane(x, p, rs + 4, rd + 4);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSLLVW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // psllvw rd, rt, rs
            // Interpreter uses rt.u32_1 shifted by rs.u32_1&31 into rd.s64_1,
            // and rt.u32_3 shifted by rs.u32_3&31 into rd.s64_3.
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            EmitVarWordShiftToS64(x, p, rt + 0, rs + 0, rd + 0, 0);
            EmitVarWordShiftToS64(x, p, rt + 8, rs + 8, rd + 8, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSRLVW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // psrlvw rd, rt, rs
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            EmitVarWordShiftToS64(x, p, rt + 0, rs + 0, rd + 0, 1);
            EmitVarWordShiftToS64(x, p, rt + 8, rs + 8, rd + 8, 1);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PSRAVW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // psravw rd, rt, rs
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            EmitVarWordShiftToS64(x, p, rt + 0, rs + 0, rd + 0, 2);
            EmitVarWordShiftToS64(x, p, rt + 8, rs + 8, rd + 8, 2);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitVarWordShiftToS64(X64Emitter x, X64RegPlan p, int srcWord, int countWord, int dstQword, int mode)
        {
            x.Mov32(p.T0, p.GPrBase, srcWord);
            x.Mov32(p.Count, p.GPrBase, countWord);
            x.And32Imm(p.Count, 31);

            if (mode == 0)
                x.Shl32Cl(p.T0);
            else if (mode == 1)
                x.Shr32Cl(p.T0);
            else
                x.Sar32Cl(p.T0);

            x.SignExtend32To64(p.T0);
            x.MovMem64(p.GPrBase, dstQword, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPlzcwLane(X64Emitter x, X64RegPlan p, int src, int dst)
        {
            // t1 = value or ~value depending on sign bit.
            x.Mov32(p.T1, p.GPrBase, src);
            x.Test32Imm(p.T1, unchecked((int)0x80000000u));
            int positive = x.JzRel32Placeholder();
            x.Not32(p.T1);
            x.PatchRel32(positive, x.Position);

            // if t1 == 0, LeadingZeroCount(0)-1 = 31.
            x.Cmp32Imm(p.T1, 0);
            int nonZero = x.JnzRel32Placeholder();
            x.MovReg32Imm32(p.T0, 31);
            int doneZero = x.JmpRel32Placeholder();

            x.PatchRel32(nonZero, x.Position);
            x.Bsr32RegReg(p.T0, p.T1);
            x.Xor32Imm(p.T0, 31);
            x.Add32Imm(p.T0, -1);

            x.PatchRel32(doneZero, x.Position);
            x.MovMem32(p.GPrBase, dst, p.T0);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXTLB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Punpcklbw(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXTLH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Punpcklwd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXTUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Punpckhbw(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXTUH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Punpckhwd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PPAC5(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // ppac5 rd, rt
            // Interpreter per dword:
            // ((a>>3)&0x1F)|((a>>6)&0x3E0)|((a>>9)&0x7C00)|((a>>16)&0x8000)
            // Extract each five-bit field with packed shifts instead of materializing
            // and broadcasting four separate mask constants.
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;

            x.MovdquLoad(0, p.GPrBase, rt);

            // bits 3..7 -> 0..4
            x.MovdquReg(1, 0);
            x.PsrldImm(1, 3);
            x.PslldImm(1, 27);
            x.PsrldImm(1, 27);

            // bits 11..15 -> 5..9
            x.MovdquReg(2, 0);
            x.PslldImm(2, 16);
            x.PsrldImm(2, 27);
            x.PslldImm(2, 5);
            x.PorXmm(1, 2);

            // bits 19..23 -> 10..14
            x.MovdquReg(2, 0);
            x.PslldImm(2, 8);
            x.PsrldImm(2, 27);
            x.PslldImm(2, 10);
            x.PorXmm(1, 2);

            // bit 31 -> bit 15
            x.PsrldImm(0, 31);
            x.PslldImm(0, 15);
            x.PorXmm(1, 0);

            x.MovdquStore(p.GPrBase, rd, 1);
            return true;
        }




        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_QFSRV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            X64Reg srcBase = p.GPrBase;
            bool staged = op.Rd == op.Rs || op.Rd == op.Rt;
            if (staged)
            {
                StageTwoSources128(x, p, rs, rt);
                srcBase = X86BlockEmitter.FrameBase;
                rs = X86BlockEmitter.LocalPackedScratch0Rsp;
                rt = X86BlockEmitter.LocalPackedScratch1Rsp;
            }

            // shift = (SA & 0xF) << 3; SA is stored in HI1/SA slot 2 by MTSAB/MTSAH.
            x.Mov32(p.T1, p.HIloSA1Base, p.ResolveHiLoSa1Offset(2 << HiloShift)); // RCX/CL = shift
            x.And32Imm(p.T1, 0xF);
            x.Shl32Imm(p.T1, 3);
            x.Cmp32Imm(p.T1, 0);
            int notZero = x.JnzRel32Placeholder();

            x.Mov64(p.T0, srcBase, rt + 0);
            x.Mov64(p.T2, srcBase, rt + 8);
            x.MovMem64(p.GPrBase, rd + 0, p.T0);
            x.MovMem64(p.GPrBase, rd + 8, p.T2);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(notZero, x.Position);
            x.Cmp32Imm(p.T1, 64);
            int less64 = x.JlRel32Placeholder();
            int greater64 = x.JgRel32Placeholder();

            // shift == 64: lo = rt.hi; hi = rs.lo.
            x.Mov64(p.T0, srcBase, rt + 8);
            x.Mov64(p.T2, srcBase, rs + 0);
            x.MovMem64(p.GPrBase, rd + 0, p.T0);
            x.MovMem64(p.GPrBase, rd + 8, p.T2);
            int done64 = x.JmpRel32Placeholder();

            x.PatchRel32(less64, x.Position);
            // shift < 64:
            // lo = (rt.lo >> s) | (rt.hi << (64 - s));
            // hi = (rt.hi >> s) | (rs.lo << (64 - s)).
            x.MovReg32Reg32(X64Reg.R9, p.T1);      // save s
            x.Mov64(p.T0, srcBase, rt + 0);
            x.Shr64Cl(p.T0);
            x.Mov64(X64Reg.R8, srcBase, rt + 8);
            x.MovReg32Imm32(p.T1, 64);
            x.Sub32RegReg(p.T1, X64Reg.R9);
            x.Shl64Cl(X64Reg.R8);
            x.Or64RegReg(p.T0, X64Reg.R8);
            x.MovMem64(p.GPrBase, rd + 0, p.T0);

            x.MovReg32Reg32(p.T1, X64Reg.R9);
            x.Mov64(p.T2, srcBase, rt + 8);
            x.Shr64Cl(p.T2);
            x.Mov64(X64Reg.R8, srcBase, rs + 0);
            x.MovReg32Imm32(p.T1, 64);
            x.Sub32RegReg(p.T1, X64Reg.R9);
            x.Shl64Cl(X64Reg.R8);
            x.Or64RegReg(p.T2, X64Reg.R8);
            x.MovMem64(p.GPrBase, rd + 8, p.T2);
            int doneLess64 = x.JmpRel32Placeholder();

            x.PatchRel32(greater64, x.Position);
            // shift > 64: s2 = shift - 64;
            // lo = (rt.hi >> s2) | (rs.lo << (64 - s2));
            // hi = (rs.lo >> s2) | (rs.hi << (64 - s2)).
            x.Sub32Imm(p.T1, 64);
            x.MovReg32Reg32(X64Reg.R9, p.T1);      // save s2
            x.Mov64(p.T0, srcBase, rt + 8);
            x.Shr64Cl(p.T0);
            x.Mov64(X64Reg.R8, srcBase, rs + 0);
            x.MovReg32Imm32(p.T1, 64);
            x.Sub32RegReg(p.T1, X64Reg.R9);
            x.Shl64Cl(X64Reg.R8);
            x.Or64RegReg(p.T0, X64Reg.R8);
            x.MovMem64(p.GPrBase, rd + 0, p.T0);

            x.MovReg32Reg32(p.T1, X64Reg.R9);
            x.Mov64(p.T2, srcBase, rs + 0);
            x.Shr64Cl(p.T2);
            x.Mov64(X64Reg.R8, srcBase, rs + 8);
            x.MovReg32Imm32(p.T1, 64);
            x.Sub32RegReg(p.T1, X64Reg.R9);
            x.Shl64Cl(X64Reg.R8);
            x.Or64RegReg(p.T2, X64Reg.R8);
            x.MovMem64(p.GPrBase, rd + 8, p.T2);

            x.PatchRel32(done, x.Position);
            x.PatchRel32(done64, x.Position);
            x.PatchRel32(doneLess64, x.Position);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PREF(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Interpreter returns 0. Native skeleton emits no x86.
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXCH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pexch: [h0 h1 h2 h3 | h4 h5 h6 h7] -> [h0 h2 h1 h3 | h4 h6 h5 h7].
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.Pshuflw(0, 0, 0xD8);
            x.Pshufhw(0, 0, 0xD8);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXCW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pexcw rd, rt: [w0 w1 w2 w3] -> [w0 w2 w1 w3]
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            X64Reg srcBase = p.GPrBase;
            bool staged = op.Rd == op.Rt;
            if (staged)
            {
                StageOneSource128(x, p, rt);
                srcBase = X86BlockEmitter.FrameBase;
                rt = X86BlockEmitter.LocalPackedScratch0Rsp;
            }

            x.Mov32(p.T0, srcBase, rt + 4);  // w1
            x.Mov32(p.T1, srcBase, rt + 8);  // w2
            x.Mov32(p.T2, srcBase, rt + 0);  // w0
            x.MovMem32(p.GPrBase, rd + 0,  p.T2);
            x.MovMem32(p.GPrBase, rd + 4,  p.T1);
            x.MovMem32(p.GPrBase, rd + 8,  p.T0);
            x.Mov32(p.T2, srcBase, rt + 12); // w3
            x.MovMem32(p.GPrBase, rd + 12, p.T2);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXEH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pexeh: [h0 h1 h2 h3 | h4 h5 h6 h7] -> [h2 h1 h0 h3 | h6 h5 h4 h7].
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.Pshuflw(0, 0, 0xC6);
            x.Pshufhw(0, 0, 0xC6);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PEXEW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pexew rd, rt: [w0 w1 w2 w3] -> [w2 w1 w0 w3]
            if (op.Rd == 0) return true;
            int rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            X64Reg srcBase = p.GPrBase;
            bool staged = op.Rd == op.Rt;
            if (staged)
            {
                StageOneSource128(x, p, rt);
                srcBase = X86BlockEmitter.FrameBase;
                rt = X86BlockEmitter.LocalPackedScratch0Rsp;
            }

            x.Mov32(p.T0, srcBase, rt + 0);  // w0
            x.Mov32(p.T1, srcBase, rt + 8);  // w2
            x.MovMem32(p.GPrBase, rd + 0, p.T1);
            x.Mov32(p.T2, srcBase, rt + 4);  // w1
            x.MovMem32(p.GPrBase, rd + 4, p.T2);
            x.MovMem32(p.GPrBase, rd + 8, p.T0);
            x.Mov32(p.T2, srcBase, rt + 12); // w3
            x.MovMem32(p.GPrBase, rd + 12, p.T2);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMFHL_LH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pmfhl.lh rd: rd = LO.h0/h2, HI.h0/h2, LO1.h0/h2, HI1.h0/h2
            if (op.Rd == 0) return true;
            int rd = op.Rd << GprShift;
            x.Movzx32FromMem16(p.T0, p.HIloSABase,  p.ResolveHiLoSaOffset((1 << HiloShift) + 0)); x.MovMem16FromReg16(p.GPrBase, rd + 0,  p.T0);
            x.Movzx32FromMem16(p.T0, p.HIloSABase,  p.ResolveHiLoSaOffset((1 << HiloShift) + 4)); x.MovMem16FromReg16(p.GPrBase, rd + 2,  p.T0);
            x.Movzx32FromMem16(p.T0, p.HIloSABase,  p.ResolveHiLoSaOffset((0 << HiloShift) + 0)); x.MovMem16FromReg16(p.GPrBase, rd + 4,  p.T0);
            x.Movzx32FromMem16(p.T0, p.HIloSABase,  p.ResolveHiLoSaOffset((0 << HiloShift) + 4)); x.MovMem16FromReg16(p.GPrBase, rd + 6,  p.T0);
            x.Movzx32FromMem16(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset((1 << HiloShift) + 0)); x.MovMem16FromReg16(p.GPrBase, rd + 8,  p.T0);
            x.Movzx32FromMem16(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset((1 << HiloShift) + 4)); x.MovMem16FromReg16(p.GPrBase, rd + 10, p.T0);
            x.Movzx32FromMem16(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset((0 << HiloShift) + 0)); x.MovMem16FromReg16(p.GPrBase, rd + 12, p.T0);
            x.Movzx32FromMem16(p.T0, p.HIloSA1Base, p.ResolveHiLoSa1Offset((0 << HiloShift) + 4)); x.MovMem16FromReg16(p.GPrBase, rd + 14, p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSatWordToHalf(X64Emitter x, X64RegPlan p, X64Reg baseReg, int src, X64Reg dstBase, int dst)
        {
            // Branchless clamp: fewer emitted ops than the old two-branch lane body and no hot-path mispredicts.
            x.Mov32(p.T0, baseReg, src);
            x.MovReg32Imm32(p.T1, 32767);
            x.Cmp32Imm(p.T0, 32767);
            x.Cmovg32RegReg(p.T0, p.T1);
            x.MovReg32Imm32(p.T1, -32768);
            x.Cmp32Imm(p.T0, -32768);
            x.Cmovl32RegReg(p.T0, p.T1);
            x.MovMem16FromReg16(dstBase, dst, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMFHL_SH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // pmfhl.sh rd: signed-saturate HI/LO dwords into halfwords.
            // SSE2 packssdw performs the exact signed dword -> signed word clamp for all 8 lanes.
            if (op.Rd == 0) return true;
            int rd = op.Rd << GprShift;

            // xmm0 = [HI0.lo, HI0.hi, LO0.lo, LO0.hi]
            x.MovqLoad(0, p.HIloSABase,  p.ResolveHiLoSaOffset(0 << HiloShift));
            x.MovqLoad(1, p.HIloSABase,  p.ResolveHiLoSaOffset(1 << HiloShift));
            x.Punpcklqdq(1, 0);

            // xmm2 = [HI1.lo, HI1.hi, LO1.lo, LO1.hi]
            x.MovqLoad(2, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift));
            x.MovqLoad(3, p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift));
            x.Punpcklqdq(3, 2);

            x.Packssdw(1, 3);
            x.MovdquStore(p.GPrBase, rd, 1);
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PINTH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Pshufd(1, 1, 0xEE); // rs.h4..h7 into low qword
            x.Punpcklwd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMULTH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // SSE2 8-lane signed half multiply: pmullw/pmulhw + unpack to dword products.
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitPackedHalfProductsToHilo(x, p, rs, rt, false, false);
            EmitHalfProductsToRd(x, p, op.Rd);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMADDH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // SSE2 product vector, then packed dword add against the LO/HI pairs already in HI/LO state.
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitPackedHalfProductsToHilo(x, p, rs, rt, true, false);
            EmitHalfProductsToRd(x, p, op.Rd);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMSUBH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // SSE2 product vector, then packed dword subtract against the LO/HI pairs already in HI/LO state.
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitPackedHalfProductsToHilo(x, p, rs, rt, true, true);
            EmitHalfProductsToRd(x, p, op.Rd);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PHMADH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitHorizontalHalfMad(x, p, rs + 0,  rt + 0,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 0, false);
            EmitHorizontalHalfMad(x, p, rs + 4,  rt + 4,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (0 << HiloShift) + 0, false);
            EmitHorizontalHalfMad(x, p, rs + 8,  rt + 8,  p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 0, false);
            EmitHorizontalHalfMad(x, p, rs + 12, rt + 12, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (0 << HiloShift) + 0, false);
            EmitStoreHiloWordsToRd(x, p, op.Rd);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PHMSBH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitHorizontalHalfMad(x, p, rs + 0,  rt + 0,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 0, true);
            EmitHorizontalHalfMad(x, p, rs + 4,  rt + 4,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (0 << HiloShift) + 0, true);
            EmitHorizontalHalfMad(x, p, rs + 8,  rt + 8,  p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 0, true);
            EmitHorizontalHalfMad(x, p, rs + 12, rt + 12, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (0 << HiloShift) + 0, true);
            EmitStoreHiloWordsToRd(x, p, op.Rd);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMULTUW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            int rd = op.Rd == 0 ? -1 : op.Rd << GprShift;
            EmitUnsignedWordMulToHilo(x, p, rs + 0, rt + 0, p.HIloSABase, p.ResolveHiLoSaOffset(0), p.GPrBase, rd, false);
            EmitUnsignedWordMulToHilo(x, p, rs + 8, rt + 8, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), p.GPrBase, rd < 0 ? -1 : rd + 8, false);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMADDUW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitUnsignedWordMulToHilo(x, p, rs + 0, rt + 0, p.HIloSABase,  p.ResolveHiLoSaOffset(0), p.GPrBase, -1, true);
            EmitUnsignedWordMulToHilo(x, p, rs + 8, rt + 8, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), p.GPrBase, -1, true);
            EmitStoreHiloWordsToRd(x, p, op.Rd);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMULTW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            int rd = op.Rd == 0 ? -1 : op.Rd << GprShift;
            EmitSignedWordMulToHilo(x, p, rs + 0, rt + 0, p.HIloSABase, p.ResolveHiLoSaOffset(0), p.GPrBase, rd);
            EmitSignedWordMulToHilo(x, p, rs + 8, rt + 8, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), p.GPrBase, rd < 0 ? -1 : rd + 8);
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMADDW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitPmaddwLane(x, p, rs + 0, rt + 0, p.HIloSABase, p.ResolveHiLoSaOffset(0));
            EmitPmaddwLane(x, p, rs + 8, rt + 8, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0));
            EmitStoreHiloWordsToRd(x, p, op.Rd);
            return true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMSUBW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitPmsubwLane(x, p, rs + 0, rt + 0, p.HIloSABase, p.ResolveHiLoSaOffset(0));
            EmitPmsubwLane(x, p, rs + 8, rt + 8, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0));
            EmitStoreHiloWordsToRd(x, p, op.Rd);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PMFHL_SLW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rd = op.Rd << GprShift;
            EmitPmfhlSlwPair(x, p, p.HIloSABase, p.ResolveHiLoSaOffset(0), rd + 0);
            EmitPmfhlSlwPair(x, p, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), rd + 8);
            return true;
        }



        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PADSBH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(1, p.GPrBase, rt);
            x.MovdquReg(2, 0);
            x.Psubw(0, 1);
            x.Paddw(2, 1);
            x.Pshufd(2, 2, 0xEE); // add from upper half, subtract from lower
            x.Punpcklqdq(0, 2);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PINTEH(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rd == 0) return true;
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift, rd = op.Rd << GprShift;
            x.MovdquLoad(0, p.GPrBase, rt);
            x.MovdquLoad(1, p.GPrBase, rs);
            x.Pshuflw(0, 0, 0x88);
            x.Pshufhw(0, 0, 0x88);
            x.Pshuflw(1, 1, 0x88);
            x.Pshufhw(1, 1, 0x88);
            x.Pshufd(0, 0, 0x88); // low four halfwords are rt.h0,h2,h4,h6
            x.Pshufd(1, 1, 0x88);
            x.Punpcklwd(0, 1);
            x.MovdquStore(p.GPrBase, rd, 0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PDIVUW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitUnsignedWordDivToHilo64(x, p, rs + 0, rt + 0, p.HIloSABase, p.ResolveHiLoSaOffset(0));
            EmitUnsignedWordDivToHilo64(x, p, rs + 8, rt + 8, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0));
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PDIVW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;
            EmitSignedWordDivToHilo64(x, p, rs + 0, rt + 0, p.HIloSABase, p.ResolveHiLoSaOffset(0));
            EmitSignedWordDivToHilo64(x, p, rs + 8, rt + 8, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0));
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_PDIVBW(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int rs = op.Rs << GprShift, rt = op.Rt << GprShift;

            // All four lanes share the same signed low-halfword divisor. Classify
            // that divisor once instead of re-emitting zero/-1 tests for every lane.
            x.Movsx32FromMem16(p.T1, p.GPrBase, rt + 0);
            x.Cmp32Imm(p.T1, 0);
            int divZero = x.JzRel32Placeholder();
            x.Cmp32Imm(p.T1, -1);
            int divMinusOne = x.JzRel32Placeholder();

            EmitSignedWordDivNormalByLoadedHalfToHilo32(x, p, rs + 0,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 0, (0 << HiloShift) + 0);
            EmitSignedWordDivNormalByLoadedHalfToHilo32(x, p, rs + 4,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 4, (0 << HiloShift) + 4);
            EmitSignedWordDivNormalByLoadedHalfToHilo32(x, p, rs + 8,  p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 0, (0 << HiloShift) + 0);
            EmitSignedWordDivNormalByLoadedHalfToHilo32(x, p, rs + 12, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 4, (0 << HiloShift) + 4);
            int doneNormal = x.JmpRel32Placeholder();

            // divisor == -1: quotient is two's-complement negation; int.MinValue
            // naturally remains int.MinValue, matching the interpreter overflow case.
            x.PatchRel32(divMinusOne, x.Position);
            x.Xor32RegReg(p.T2, p.T2);
            EmitSignedWordDivMinusOneToHilo32(x, p, rs + 0,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 0, (0 << HiloShift) + 0);
            EmitSignedWordDivMinusOneToHilo32(x, p, rs + 4,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 4, (0 << HiloShift) + 4);
            EmitSignedWordDivMinusOneToHilo32(x, p, rs + 8,  p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 0, (0 << HiloShift) + 0);
            EmitSignedWordDivMinusOneToHilo32(x, p, rs + 12, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 4, (0 << HiloShift) + 4);
            int doneMinusOne = x.JmpRel32Placeholder();

            // divisor == 0: HI receives the dividend and LO is sign-dependent.
            x.PatchRel32(divZero, x.Position);
            x.MovReg32Imm32(p.T1, 1);
            EmitSignedWordDivZeroToHilo32(x, p, rs + 0,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 0, (0 << HiloShift) + 0);
            EmitSignedWordDivZeroToHilo32(x, p, rs + 4,  p.HIloSABase,  p.ResolveHiLoSaOffset(0), (1 << HiloShift) + 4, (0 << HiloShift) + 4);
            EmitSignedWordDivZeroToHilo32(x, p, rs + 8,  p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 0, (0 << HiloShift) + 0);
            EmitSignedWordDivZeroToHilo32(x, p, rs + 12, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), (1 << HiloShift) + 4, (0 << HiloShift) + 4);

            x.PatchRel32(doneMinusOne, x.Position);
            x.PatchRel32(doneNormal, x.Position);
            return true;
        }





        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitHalfSub(X64Emitter x, X64RegPlan p, int rsBase, int rtBase, int rdBase, int laneOffset)
        {
            x.Movsx32FromMem16(p.T0, p.GPrBase, rsBase + laneOffset);
            x.Movsx32FromMem16(p.T1, p.GPrBase, rtBase + laneOffset);
            x.Sub32RegReg(p.T0, p.T1);
            x.MovMem16FromReg16(p.GPrBase, rdBase + laneOffset, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitHalfAdd(X64Emitter x, X64RegPlan p, int rsBase, int rtBase, int rdBase, int laneOffset)
        {
            x.Movsx32FromMem16(p.T0, p.GPrBase, rsBase + laneOffset);
            x.Movsx32FromMem16(p.T1, p.GPrBase, rtBase + laneOffset);
            x.Add32RegReg(p.T0, p.T1);
            x.MovMem16FromReg16(p.GPrBase, rdBase + laneOffset, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitCopyHalf(X64Emitter x, X64RegPlan p, int srcHalfOff, int dstHalfOff)
        {
            EmitCopyHalf(x, p, p.GPrBase, srcHalfOff, dstHalfOff);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitCopyHalf(X64Emitter x, X64RegPlan p, X64Reg srcBase, int srcHalfOff, int dstHalfOff)
        {
            x.Movzx32FromMem16(p.T0, srcBase, srcHalfOff);
            x.MovMem16FromReg16(p.GPrBase, dstHalfOff, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPmsubwLane(X64Emitter x, X64RegPlan p, int rsWordOff, int rtWordOff, X64Reg hiloBase, int hiloBankOffset)
        {
            // acc = {HI,LO} - (long)rs.s32 * rt.s32 -- one 64-bit accumulator per lane.
            x.Movsxd64FromMem32(p.T0, p.GPrBase, rsWordOff);
            x.Movsxd64FromMem32(p.T1, p.GPrBase, rtWordOff);
            x.Imul64RegReg(p.T0, p.T1);
            x.Movsxd64FromMem32(p.T1, hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0);
            x.Shl64Imm(p.T1, 32);
            x.Mov32(p.T2, hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0);
            x.Add64RegReg(p.T1, p.T2);
            x.Sub64RegReg(p.T1, p.T0);

            // LO = sign-extended low word, HI = sign-extended high word.
            x.MovReg64Reg64(p.T0, p.T1);
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T0);
            x.Sar64Imm(p.T1, 32);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T1);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPmaddwLane(X64Emitter x, X64RegPlan p, int rsWordOff, int rtWordOff, X64Reg hiloBase, int hiloBankOffset)
        {
            // acc = {HI,LO} + (long)rs.s32 * rt.s32 -- one 64-bit accumulator per lane.
            x.Movsxd64FromMem32(p.T0, p.GPrBase, rsWordOff);
            x.Movsxd64FromMem32(p.T1, p.GPrBase, rtWordOff);
            x.Imul64RegReg(p.T0, p.T1);
            x.Movsxd64FromMem32(p.T1, hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0);
            x.Shl64Imm(p.T1, 32);
            x.Mov32(p.T2, hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0);
            x.Add64RegReg(p.T1, p.T2);
            x.Add64RegReg(p.T1, p.T0);

            // LO = sign-extended low word, HI = sign-extended high word.
            x.MovReg64Reg64(p.T0, p.T1);
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T0);
            x.Sar64Imm(p.T1, 32);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T1);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitUnsignedWordDivToHilo64(X64Emitter x, X64RegPlan p, int dividendOff, int divisorOff, X64Reg hiloBase, int hiloBankOffset)
        {
            x.Mov32(p.T0, p.GPrBase, dividendOff); // eax = dividend
            x.Mov32(p.T1, p.GPrBase, divisorOff);  // ecx = divisor
            x.Cmp32Imm(p.T1, 0);
            int divZero = x.JzRel32Placeholder();

            x.Xor32RegReg(p.T2, p.T2);             // edx = 0
            x.Div32Reg(p.T1);                       // eax = quotient, edx = remainder

            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T0);
            x.MovReg32Reg32(p.T0, p.T2);
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T0);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(divZero, x.Position);
            // eax still contains dividend.  HI = (int)dividend, LO = -1.
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T0);
            x.MovReg64Imm32(p.T0, -1);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T0);

            x.PatchRel32(done, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSignedWordDivToHilo64(X64Emitter x, X64RegPlan p, int dividendOff, int divisorOff, X64Reg hiloBase, int hiloBankOffset)
        {
            x.Mov32(p.T0, p.GPrBase, dividendOff); // eax = dividend
            x.Mov32(p.T1, p.GPrBase, divisorOff);  // ecx = divisor

            x.Cmp32Imm(p.T1, 0);
            int divZero = x.JzRel32Placeholder();

            x.Cmp32Imm(p.T1, -1);
            int notMinusOne = x.JnzRel32Placeholder();
            x.Cmp32Imm(p.T0, int.MinValue);
            int overflow = x.JzRel32Placeholder();

            x.PatchRel32(notMinusOne, x.Position);
            x.Cdq();
            x.Idiv32Reg(p.T1);                     // eax = quotient, edx = remainder

            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T0);
            x.MovReg32Reg32(p.T0, p.T2);
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T0);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(overflow, x.Position);
            x.MovReg64Imm32(p.T0, int.MinValue);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T0);
            x.MovReg64Imm32(p.T0, 0);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T0);
            int doneOverflow = x.JmpRel32Placeholder();

            x.PatchRel32(divZero, x.Position);
            // eax still contains dividend. HI = dividend. LO = dividend < 0 ? 1 : -1.
            x.SignExtend32To64(p.T0);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T0);
            x.Cmp32Imm(p.T0, 0);
            int dividendNegative = x.JlRel32Placeholder();
            x.MovReg64Imm32(p.T0, -1);
            int storeDivZeroLo = x.JmpRel32Placeholder();
            x.PatchRel32(dividendNegative, x.Position);
            x.MovReg64Imm32(p.T0, 1);
            x.PatchRel32(storeDivZeroLo, x.Position);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T0);

            x.PatchRel32(done, x.Position);
            x.PatchRel32(doneOverflow, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSignedWordDivNormalByLoadedHalfToHilo32(X64Emitter x, X64RegPlan p, int dividendOff, X64Reg hiloBase, int hiloBankOffset, int loWordOff, int hiWordOff)
        {
            x.Mov32(p.T0, p.GPrBase, dividendOff);
            x.Cdq();
            x.Idiv32Reg(p.T1);
            x.MovMem32(hiloBase, hiloBankOffset + (loWordOff), p.T0);
            x.MovMem32(hiloBase, hiloBankOffset + (hiWordOff), p.T2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSignedWordDivMinusOneToHilo32(X64Emitter x, X64RegPlan p, int dividendOff, X64Reg hiloBase, int hiloBankOffset, int loWordOff, int hiWordOff)
        {
            x.Mov32(p.T0, p.GPrBase, dividendOff);
            x.Neg32(p.T0);
            x.MovMem32(hiloBase, hiloBankOffset + (loWordOff), p.T0);
            x.MovMem32(hiloBase, hiloBankOffset + (hiWordOff), p.T2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSignedWordDivZeroToHilo32(X64Emitter x, X64RegPlan p, int dividendOff, X64Reg hiloBase, int hiloBankOffset, int loWordOff, int hiWordOff)
        {
            x.Mov32(p.T0, p.GPrBase, dividendOff);
            x.MovMem32(hiloBase, hiloBankOffset + (hiWordOff), p.T0);
            x.MovReg32Imm32(p.T2, -1);
            x.Cmp32Imm(p.T0, 0);
            x.Cmovl32RegReg(p.T2, p.T1);
            x.MovMem32(hiloBase, hiloBankOffset + (loWordOff), p.T2);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPackedHalfProductsToHilo(X64Emitter x, X64RegPlan p, int rs, int rt, bool accumulate, bool subtract)
        {
            // XMM0 low products, XMM1 high signed products, XMM2 = dword products lanes 0..3, XMM3 = lanes 4..7.
            x.MovdquLoad(0, p.GPrBase, rs);
            x.MovdquLoad(4, p.GPrBase, rt);
            x.MovdquReg(1, 0);
            x.Pmullw(0, 4);
            x.Pmulhw(1, 4);
            x.MovdquReg(2, 0);
            x.Punpcklwd(2, 1);
            x.MovdquReg(3, 0);
            x.Punpckhwd(3, 1);

            EmitStorePackedDwordsToHiloPair(x, p, 2, p.HIloSABase, p.ResolveHiLoSaOffset(0), accumulate, subtract);
            EmitStorePackedDwordsToHiloPair(x, p, 3, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0), accumulate, subtract);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStorePackedDwordsToHiloPair(X64Emitter x, X64RegPlan p, byte productsXmm, X64Reg hiloBase, int hiloBankOffset, bool accumulate, bool subtract)
        {
            if (accumulate)
            {
                // Build current vector [LO0, LO1, HI0, HI1], then add/sub all four dword lanes at once.
                x.MovqLoad(5, hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0);
                x.MovqLoad(6, hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0);
                x.Punpcklqdq(5, 6);
                if (subtract)
                {
                    x.Psubd(5, productsXmm);
                    x.MovdquReg(productsXmm, 5);
                }
                else
                {
                    x.Paddd(productsXmm, 5);
                }
            }

            // Store [d0,d1] to LO and [d2,d3] to HI.
            x.MovqStore(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, productsXmm);
            x.Pshufd(7, productsXmm, 0xEE);
            x.MovqStore(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, 7);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitHalfMulStore(X64Emitter x, X64RegPlan p, int rsHalf, int rtHalf, X64Reg hiloBase, int hiloBankOffset, int dstWord, bool accumulate, bool subtract)
        {
            // signed 16x16 always fits in signed 32; avoid 64-bit sign-extends/IMUL.
            x.Movsx32FromMem16(p.T0, p.GPrBase, rsHalf);
            x.Movsx32FromMem16(p.T1, p.GPrBase, rtHalf);
            x.Imul32RegReg(p.T0, p.T1);
            if (!accumulate)
            {
                x.MovMem32(hiloBase, hiloBankOffset + (dstWord), p.T0);
                return;
            }
            if (subtract)
            {
                x.Mov32(p.T1, hiloBase, hiloBankOffset + (dstWord));
                x.Sub32RegReg(p.T1, p.T0);
                x.MovMem32(hiloBase, hiloBankOffset + (dstWord), p.T1);
            }
            else
            {
                x.Add32(p.T0, hiloBase, hiloBankOffset + (dstWord));
                x.MovMem32(hiloBase, hiloBankOffset + (dstWord), p.T0);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitHorizontalHalfMad(X64Emitter x, X64RegPlan p, int rsPair, int rtPair, X64Reg hiloBase, int hiloBankOffset, int hiloRegBase, bool subtractEven)
        {
            // signed 16x16 products fit in signed 32; keep the horizontal pair in 32-bit regs.
            x.Movsx32FromMem16(p.T0, p.GPrBase, rsPair + 2);
            x.Movsx32FromMem16(p.T1, p.GPrBase, rtPair + 2);
            x.Imul32RegReg(p.T0, p.T1); // odd product

            x.Movsx32FromMem16(p.T1, p.GPrBase, rsPair + 0);
            x.Movsx32FromMem16(p.T2, p.GPrBase, rtPair + 0);
            x.Imul32RegReg(p.T1, p.T2); // even product

            if (subtractEven)
            {
                x.MovReg32Reg32(p.T2, p.T0);
                x.Sub32RegReg(p.T2, p.T1);
                x.MovMem32(hiloBase, hiloBankOffset + (hiloRegBase + 0), p.T2);
                x.MovReg32Reg32(p.T2, p.T0);
                x.Not32(p.T2);
                x.MovMem32(hiloBase, hiloBankOffset + (hiloRegBase + 4), p.T2);
            }
            else
            {
                x.Add32RegReg(p.T1, p.T0);
                x.MovMem32(hiloBase, hiloBankOffset + (hiloRegBase + 0), p.T1);
                x.MovMem32(hiloBase, hiloBankOffset + (hiloRegBase + 4), p.T0);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitHalfProductsToRd(X64Emitter x, X64RegPlan p, int rdReg)
        {
            // After EmitPackedHalfProductsToHilo, XMM2 = [LO0.lo, LO0.hi, HI0.lo, HI0.hi] and
            // XMM3 = [LO1.lo, LO1.hi, HI1.lo, HI1.hi] -- the values just stored to HI/LO. rd is
            // their even words, [LO0.lo, HI0.lo, LO1.lo, HI1.lo]: taken from the registers
            // rather than read back through the four stores that wrote them.
            if (rdReg == 0) return;
            x.MovdquReg(0, 2);
            x.Shufps(0, 3, 0x88);
            x.MovdquStore(p.GPrBase, rdReg << GprShift, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreHiloWordsToRd(X64Emitter x, X64RegPlan p, int rdReg)
        {
            // rd = [LO0.lo, HI0.lo, LO1.lo, HI1.lo].  Use two qword loads plus unpackd instead of
            // four scalar load/store pairs.  This is used by PMULTH/PMADDH/PMSUBH/PHMADH/PHMSBH/PMADDW/PMSUBW.
            if (rdReg == 0) return;
            int rd = rdReg << GprShift;
            x.MovqLoad(0, p.HIloSABase,  p.ResolveHiLoSaOffset(1 << HiloShift));
            x.MovqLoad(1, p.HIloSABase,  p.ResolveHiLoSaOffset(0 << HiloShift));
            x.Punpckldq(0, 1);
            x.MovqLoad(2, p.HIloSA1Base, p.ResolveHiLoSa1Offset(1 << HiloShift));
            x.MovqLoad(3, p.HIloSA1Base, p.ResolveHiLoSa1Offset(0 << HiloShift));
            x.Punpckldq(2, 3);
            x.Punpcklqdq(0, 2);
            x.MovdquStore(p.GPrBase, rd, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreProductToHilo64(X64Emitter x, X64RegPlan p, X64Reg hiloBase, int hiloBankOffset, X64Reg product)
        {
            x.MovReg64Reg64(p.T2, product);
            x.SignExtend32To64(p.T2);
            x.MovMem64(hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0, p.T2);
            x.MovReg64Reg64(p.T2, product);
            x.Shr64Imm(p.T2, 32);
            x.SignExtend32To64(p.T2);
            x.MovMem64(hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0, p.T2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitUnsignedWordMulToHilo(X64Emitter x, X64RegPlan p, int rsWord, int rtWord, X64Reg hiloBase, int hiloBankOffset, X64Reg rdBase, int rdQword, bool accumulate)
        {
            x.Mov32(p.T0, p.GPrBase, rsWord);
            x.Mov32(p.T1, p.GPrBase, rtWord);
            x.Imul64RegReg(p.T0, p.T1);
            if (accumulate)
            {
                x.Mov32(p.T1, hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0);
                x.Shl64Imm(p.T1, 32);
                x.Mov32(p.T2, hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0);
                x.Or64RegReg(p.T1, p.T2);
                x.Add64RegReg(p.T0, p.T1);
            }
            EmitStoreProductToHilo64(x, p, hiloBase, hiloBankOffset, p.T0);
            if (rdQword >= 0) x.MovMem64(rdBase, rdQword, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSignedWordMulToHilo(X64Emitter x, X64RegPlan p, int rsWord, int rtWord, X64Reg hiloBase, int hiloBankOffset, X64Reg rdBase, int rdQword)
        {
            x.Movsxd64FromMem32(p.T0, p.GPrBase, rsWord);
            x.Movsxd64FromMem32(p.T1, p.GPrBase, rtWord);
            x.Imul64RegReg(p.T0, p.T1);
            EmitStoreProductToHilo64(x, p, hiloBase, hiloBankOffset, p.T0);
            if (rdQword >= 0) x.MovMem64(rdBase, rdQword, p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPmfhlSlwPair(X64Emitter x, X64RegPlan p, X64Reg hiloBase, int hiloBankOffset, int dstQword)
        {
            // if HI > 0 => int.MaxValue; if HI < -1 => int.MinValue; if HI == -1 and LO < 0x80000000 => int.MinValue; if HI == 0 and LO > 0x7fffffff => int.MaxValue; else LO signed.
            x.Mov32(p.T0, hiloBase, hiloBankOffset + ((0 << HiloShift)) + 0); // hi
            x.Cmp32Imm(p.T0, 0);
            int hiNotPositive = x.JleRel32Placeholder();
            x.MovReg32Imm32(p.T1, int.MaxValue);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(hiNotPositive, x.Position);
            x.Cmp32Imm(p.T0, -1);
            int hiGeNeg1 = x.JgeRel32Placeholder();
            x.MovReg32Imm32(p.T1, int.MinValue);
            int doneLow = x.JmpRel32Placeholder();

            x.PatchRel32(hiGeNeg1, x.Position);
            x.Mov32(p.T1, hiloBase, hiloBankOffset + ((1 << HiloShift)) + 0); // lo
            x.Cmp32Imm(p.T0, 0);
            int hiIsNeg1 = x.JnzRel32Placeholder();
            // hi == 0: v = (uint)lo, so saturate iff (uint)lo >= 0x7FFFFFFF (unsigned).
            x.Cmp32Imm(p.T1, int.MaxValue);
            int loOkPositive = x.JbRel32Placeholder();
            x.MovReg32Imm32(p.T1, int.MaxValue);
            x.PatchRel32(loOkPositive, x.Position);
            int doneFromHi0 = x.JmpRel32Placeholder();

            x.PatchRel32(hiIsNeg1, x.Position);
            // hi == -1: v = lo - 2^32, so saturate iff (uint)lo <= 0x80000000 (unsigned).
            x.Cmp32Imm(p.T1, unchecked((int)0x80000000));
            int loOkNegative = x.JaRel32Placeholder();
            x.MovReg32Imm32(p.T1, int.MinValue);
            x.PatchRel32(loOkNegative, x.Position);

            x.PatchRel32(doneFromHi0, x.Position);
            x.PatchRel32(doneLow, x.Position);
            x.PatchRel32(done, x.Position);
            x.SignExtend32To64(p.T1);
            x.MovMem64(p.GPrBase, dstQword, p.T1);
        }


    }
}
    }
}
