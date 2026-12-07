using PX86;
using static global::PX86.PS2Emulator.EE.EE;
using MacroOpIndexes = global::PX86.OpIndexes;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
            public static class Macros
            {
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static void Register(X86InstructionSet set)
                {
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_BC2F, Emitx86_BC2F);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_BC2FL, Emitx86_BC2FL);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_BC2T, Emitx86_BC2T);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_BC2TL, Emitx86_BC2TL);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_CFC2, Emitx86_CFC2);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_CTC2, Emitx86_CTC2);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_LQC2, Emitx86_LQC2);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_QMFC2, Emitx86_QMFC2);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_QMTC2, Emitx86_QMTC2);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_SQC2, Emitx86_SQC2);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VABS, Emitx86_VABS);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADD, Emitx86_VADD);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDA, Emitx86_VADDA);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDAi, Emitx86_VADDAi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDAq, Emitx86_VADDAq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDAw, Emitx86_VADDAw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDAx, Emitx86_VADDAx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDAy, Emitx86_VADDAy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDAz, Emitx86_VADDAz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDi, Emitx86_VADDi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDq, Emitx86_VADDq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDw, Emitx86_VADDw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDx, Emitx86_VADDx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDy, Emitx86_VADDy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VADDz, Emitx86_VADDz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VCALLMS, Emitx86_VCALLMS);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VCALLMSR, Emitx86_VCALLMSR);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VCLIP, Emitx86_VCLIP);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VDIV, Emitx86_VDIV);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VFTOI0, Emitx86_VFTOI0);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VFTOI12, Emitx86_VFTOI12);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VFTOI15, Emitx86_VFTOI15);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VFTOI4, Emitx86_VFTOI4);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VIADD, Emitx86_VIADD);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VIADDI, Emitx86_VIADDI);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VIAND, Emitx86_VIAND);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VILWR, Emitx86_VILWR);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VIOR, Emitx86_VIOR);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VISUB, Emitx86_VISUB);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VISWR, Emitx86_VISWR);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VITOF0, Emitx86_VITOF0);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VITOF12, Emitx86_VITOF12);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VITOF15, Emitx86_VITOF15);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VITOF4, Emitx86_VITOF4);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VLQD, Emitx86_VLQD);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VLQI, Emitx86_VLQI);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADD, Emitx86_VMADD);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDA, Emitx86_VMADDA);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDAi, Emitx86_VMADDAi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDAq, Emitx86_VMADDAq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDAw, Emitx86_VMADDAw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDAx, Emitx86_VMADDAx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDAy, Emitx86_VMADDAy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDAz, Emitx86_VMADDAz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDi, Emitx86_VMADDi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDq, Emitx86_VMADDq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDw, Emitx86_VMADDw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDx, Emitx86_VMADDx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDy, Emitx86_VMADDy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMADDz, Emitx86_VMADDz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMAX, Emitx86_VMAX);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMAXi, Emitx86_VMAXi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMAXw, Emitx86_VMAXw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMAXx, Emitx86_VMAXx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMAXy, Emitx86_VMAXy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMAXz, Emitx86_VMAXz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMFIR, Emitx86_VMFIR);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMINI, Emitx86_VMINI);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMINIi, Emitx86_VMINIi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMINIw, Emitx86_VMINIw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMINIx, Emitx86_VMINIx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMINIy, Emitx86_VMINIy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMINIz, Emitx86_VMINIz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMOVE, Emitx86_VMOVE);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMR32, Emitx86_VMR32);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUB, Emitx86_VMSUB);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBA, Emitx86_VMSUBA);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBAi, Emitx86_VMSUBAi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBAq, Emitx86_VMSUBAq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBAw, Emitx86_VMSUBAw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBAx, Emitx86_VMSUBAx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBAy, Emitx86_VMSUBAy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBAz, Emitx86_VMSUBAz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBi, Emitx86_VMSUBi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBq, Emitx86_VMSUBq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBw, Emitx86_VMSUBw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBx, Emitx86_VMSUBx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBy, Emitx86_VMSUBy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMSUBz, Emitx86_VMSUBz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMTIR, Emitx86_VMTIR);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMUL, Emitx86_VMUL);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULA, Emitx86_VMULA);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULAi, Emitx86_VMULAi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULAq, Emitx86_VMULAq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULAw, Emitx86_VMULAw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULAx, Emitx86_VMULAx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULAy, Emitx86_VMULAy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULAz, Emitx86_VMULAz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULi, Emitx86_VMULi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULq, Emitx86_VMULq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULw, Emitx86_VMULw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULx, Emitx86_VMULx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULy, Emitx86_VMULy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VMULz, Emitx86_VMULz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VNOP, Emitx86_VNOP);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VOPMSUB, Emitx86_VOPMSUB);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VOPMULA, Emitx86_VOPMULA);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VRGET, Emitx86_VRGET);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VRINIT, Emitx86_VRINIT);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VRNEXT, Emitx86_VRNEXT);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VRSQRT, Emitx86_VRSQRT);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VRXOR, Emitx86_VRXOR);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSQD, Emitx86_VSQD);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSQI, Emitx86_VSQI);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSQRT, Emitx86_VSQRT);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUB, Emitx86_VSUB);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBA, Emitx86_VSUBA);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBAi, Emitx86_VSUBAi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBAq, Emitx86_VSUBAq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBAw, Emitx86_VSUBAw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBAx, Emitx86_VSUBAx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBAy, Emitx86_VSUBAy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBAz, Emitx86_VSUBAz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBi, Emitx86_VSUBi);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBq, Emitx86_VSUBq);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBw, Emitx86_VSUBw);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBx, Emitx86_VSUBx);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBy, Emitx86_VSUBy);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VSUBz, Emitx86_VSUBz);
                    set.SetMacro(MacroOpIndexes.ASM_MACRO_VWAITQ, Emitx86_VWAITQ);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool Unsupported(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    throw new System.NotSupportedException("Registered JITx86 macro skeleton is missing.");
                }


                // Macro bodies consume the block-pinned VectorUnit_Registers* in RBP directly.
                // The former dispatcher VF/ACC/I/Q/R reference cache was removed: current
                // emitters no longer consume those preloaded volatile-register aliases.

                private static int VfOff(int r, int lane) => (r << 4) + ((lane & 3) << 2);
                private static int AccOff(int lane) => (lane & 3) << 2;
                private static int ViOff(int r) => (r & 0x0F) << 1;
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void LoadVu0VI(X64Emitter x, X64Reg dst, int r)
                {
                    x.Movsx32FromMem16(dst, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(r));
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void StoreVu0VI(X64Emitter x, int r, X64Reg src)
                {
                    if ((r & 0x0F) == 0)
                        return;

                    x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(r), src);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void LoadVu0VF32(X64Emitter x, X64Reg dst, int vf, int lane)
                {
                    x.Mov32(dst, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, lane));
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void StoreVu0VF32(X64Emitter x, int vf, int lane, X64Reg src)
                {
                    if (vf == 0)
                        return;

                    x.MovMem32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, lane), src);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static int LastDestLane(int dest)
                {
                    if ((dest & 0x1) != 0) return 3;
                    if ((dest & 0x2) != 0) return 2;
                    if ((dest & 0x4) != 0) return 1;
                    return 0;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void LoadVu0DataMemAddressFromVI(X64Emitter x, int vi)
                {
                    LoadVu0VI(x, X64Reg.RAX, vi);
                    x.And32Imm(X64Reg.RAX, 0xFF); // VU0 data = 256 qwords; 0x3FF (VU1 size) addressed 4x past the pinned 4 KB buffer
                    x.Shl32Imm(X64Reg.RAX, 4);
                    X86BlockEmitter.LoadVu0DataMemPtr(x, X64Reg.R11);
                    x.Add64RegReg(X64Reg.R11, X64Reg.RAX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitDestLaneStores(X64Emitter x, int dest, int vf, X64Reg src)
                {
                    if (vf == 0 || (dest & 0x0F) == 0)
                        return;

                    // Dispatcher supplies VF base in R11; store selected lanes directly.
                    if ((dest & 0x8) != 0) x.MovMem32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, 0), src);
                    if ((dest & 0x4) != 0) x.MovMem32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, 1), src);
                    if ((dest & 0x2) != 0) x.MovMem32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, 2), src);
                    if ((dest & 0x1) != 0) x.MovMem32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, 3), src);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVFMove(X64Emitter x, int dest, int ft, int fs, int rotate)
                {
                    if (ft == 0)
                        return true;

                    // Dispatcher supplies VF base in R11. Do not reload the VU0 struct here.
                    if (dest == 0xF)
                    {
                        x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, 0));
                        if (rotate != 0)
                            x.Pshufd(0, 0, 0x39);
                        x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0), 0);
                        return true;
                    }

                    // Partial VMOVE/VMR32 still benefits from packed shuffle + selected
                    // lane store: one VF load and one optional PSHUFD instead of four
                    // scalar lane loads before the dest-mask tests.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, 0));
                    if (rotate != 0)
                        x.Pshufd(0, 0, 0x39);
                    EmitStoreSelectedVectorLanesFromXmm(x, dest & 0x0F, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0), 0);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVFCompareRawScalar(X64Emitter x, int dest, int fd, int fs, ulong scalarPtr, bool isMax)
                {
                    if (fd == 0 || (dest & 0x0F) == 0)
                        return true;

                    if (scalarPtr == 0)
                        return false;

                    // Packed raw min/max against scalar I. RBP is the prologue-owned VU0 base.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, 0));
                    x.MovdXmmFromMem32(1, X64Reg.RBP, Vu0RegistersIRawOffset);
                    x.Pshufd(1, 1, 0x00);

                    x.PxorXmm(3, 3);
                    x.MovdquReg(4, 3);
                    x.Pcmpgtd(4, 0);
                    x.MovdquReg(5, 3);
                    x.Pcmpgtd(5, 1);
                    x.PandXmm(4, 5);

                    x.MovdquReg(2, isMax ? (byte)0 : (byte)1);
                    x.Pcmpgtd(2, isMax ? (byte)1 : (byte)0);
                    x.MovdquReg(5, isMax ? (byte)1 : (byte)0);
                    x.Pcmpgtd(5, isMax ? (byte)0 : (byte)1);

                    x.PandXmm(5, 4);
                    x.PandnXmm(4, 2);
                    x.PorXmm(4, 5);
                    EmitPackedSelectPandn(x, 1, 4, 0);

                    if ((dest & 0x0F) == 0x0F)
                        x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 1);
                    else
                        EmitStoreSelectedVectorLanesFromXmm(x, dest & 0x0F, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 1);
                    return true;
                }

                private static readonly int[] Cfc2ControlOffsets = BuildCfc2ControlOffsets();

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static int[] BuildCfc2ControlOffsets()
                {
                    int[] offsets = new int[32];
                    for (int i = 0; i < offsets.Length; i++)
                        offsets[i] = -1;
                    offsets[16] = Vu0RegistersStatusOffset;
                    offsets[17] = Vu0RegistersMacOffset;
                    offsets[18] = Vu0RegistersClipOffset;
                    offsets[20] = Vu0RegistersROffset;
                    offsets[21] = Vu0RegistersIRawOffset;
                    offsets[22] = Vu0RegistersQOffset;
                    offsets[23] = Vu0RegistersPOffset;
                    offsets[26] = Vu0RegistersTpcOffset;
                    offsets[27] = Vu0RegistersCmsar0Offset;
                    offsets[28] = Vu0RegistersFbrstOffset;
                    offsets[29] = Vu0RegistersVpuStatOffset;
                    offsets[31] = Vu0RegistersCmsar1Offset;
                    return offsets;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static ulong Cfc2ControlPtr(uint rd)
                {
                    if (rd >= (uint)Cfc2ControlOffsets.Length)
                        return 0;
                    int offset = Cfc2ControlOffsets[rd];
                    return offset >= 0 ? NativeVu0Registers + (ulong)offset : 0;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitResetVu0FbrstState(X64Emitter x)
                {
                    // Match MACRO_CTC2(FBRST) bit 0x2 exactly: a killed program may not
                    // leak pending control flow or deferred E/T/D state into a later launch.
                    x.MovReg64Imm64(X64Reg.R11, (long)NativeVu0Running); // RuntimeState base
                    x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0_JITx86.St.BranchPending, 0);
                    x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0_JITx86.St.BranchTarget, 0);
                    x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0_JITx86.St.DelayBranchPending, 0);
                    x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0_JITx86.St.DelayBranchTarget, 0);
                    x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0_JITx86.St.EndsAfterPair, 0);
                    x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0_JITx86.St.TBitPending, 0);
                    x.MovMem32Imm32(X64Reg.R11, PX86.PS2Emulator.VU.VU0.VU0_JITx86.St.DBitPending, 0);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitFillVu0FlagPipes(X64Emitter x, X64RegPlan p)
                {
                    // All pipe fields live in the block-pinned VU0 register struct.
                    // Address them directly from RBP instead of materializing eleven
                    // temporary field bases.
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersMacOffset);
                    x.Mov32(X64Reg.RCX, X64Reg.RBP, Vu0RegistersStatusOffset);
                    x.And32Imm(X64Reg.RCX, 0xC0); 
                    x.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersClipOffset);
                    LoadVu0FlagCycle(x, p, X64Reg.R10);

                    x.MovMem32(X64Reg.RBP, Vu0RegistersMacFlagPipeOffset + 0, X64Reg.RAX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersMacFlagPipeOffset + 4, X64Reg.RAX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersMacFlagPipeOffset + 8, X64Reg.RAX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersMacFlagPipeOffset + 12, X64Reg.RAX);

                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusFlagPipeOffset + 0, X64Reg.RCX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusFlagPipeOffset + 4, X64Reg.RCX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusFlagPipeOffset + 8, X64Reg.RCX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusFlagPipeOffset + 12, X64Reg.RCX);

                    x.MovMem32(X64Reg.RBP, Vu0RegistersClipFlagPipeOffset + 0, X64Reg.RDX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersClipFlagPipeOffset + 4, X64Reg.RDX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersClipFlagPipeOffset + 8, X64Reg.RDX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersClipFlagPipeOffset + 12, X64Reg.RDX);

                    x.MovMem64(X64Reg.RBP, Vu0RegistersFlagReadyCycleOffset + 0, X64Reg.R10);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersFlagReadyCycleOffset + 8, X64Reg.R10);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersFlagReadyCycleOffset + 16, X64Reg.R10);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersFlagReadyCycleOffset + 24, X64Reg.R10);

                    x.MovMem64(X64Reg.RBP, Vu0RegistersClipReadyCycleOffset + 0, X64Reg.R10);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersClipReadyCycleOffset + 8, X64Reg.R10);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersClipReadyCycleOffset + 16, X64Reg.R10);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersClipReadyCycleOffset + 24, X64Reg.R10);

                    x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersNextFlagWriteOffset, 0);
                    x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersNextClipWriteOffset, 0);

                    // Committed (all-slots-in-flight fallback) values live in the same pinned
                    // block; VU0.FillFlagPipe seeds them too.
                    x.MovMem32(X64Reg.RBP, Vu0RegistersCommittedMacOffset, X64Reg.RAX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersCommittedStatusOffset, X64Reg.RCX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersCommittedClipOffset, X64Reg.RDX);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersCommittedFlagReadyOffset, X64Reg.R10);
                    x.MovMem64(X64Reg.RBP, Vu0RegistersCommittedClipReadyOffset, X64Reg.R10);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPublishVu0ClipWrite(X64Emitter x, X64RegPlan p)
                {
                    // RBP is the block-pinned VU0 register-struct base.  Address the clip
                    // pipe fields directly instead of rematerializing seven struct-field
                    // bases through R10/R11.  nextClipWrite is already constrained to 0..3.
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersNextClipWriteOffset);

                    x.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersClipOffset);
                    x.MovMem32BaseIndexScale4Disp32(X64Reg.RBP, X64Reg.RAX, Vu0RegistersClipFlagPipeOffset, X64Reg.RDX);

                    LoadVu0FlagCycle(x, p, X64Reg.RDX);
                    x.Add64Imm(X64Reg.RDX, 4);
                    x.MovMem64BaseIndexScale8Disp32(X64Reg.RBP, X64Reg.RAX, Vu0RegistersClipReadyCycleOffset, X64Reg.RDX);

                    x.Add32Imm(X64Reg.RAX, 1);
                    x.And32Imm(X64Reg.RAX, 3);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersNextClipWriteOffset, X64Reg.RAX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitRawMinMaxSelect(X64Emitter x, X64Reg a, X64Reg b, X64Reg result, bool isMax)
                {
                    x.MovReg32Reg32(result, a);

                    x.Cmp32Imm(a, 0);
                    int normal = x.JgeRel32Placeholder();
                    x.Cmp32Imm(b, 0);
                    int bothNeg = x.JlRel32Placeholder();

                    x.PatchRel32(normal, x.Position);
                    x.Cmp32RegReg(a, b);
                    int keepNormal = isMax ? x.JgeRel32Placeholder() : x.JleRel32Placeholder();
                    x.MovReg32Reg32(result, b);
                    int doneNormal = x.JmpRel32Placeholder();

                    x.PatchRel32(bothNeg, x.Position);
                    x.Cmp32RegReg(a, b);
                    int keepBothNeg = isMax ? x.JleRel32Placeholder() : x.JgeRel32Placeholder();
                    x.MovReg32Reg32(result, b);

                    x.PatchRel32(keepNormal, x.Position);
                    x.PatchRel32(doneNormal, x.Position);
                    x.PatchRel32(keepBothNeg, x.Position);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVFCompareRaw(X64Emitter x, int dest, int fd, int fs, int ft, int scalarLane, bool isMax)
                {
                    if (fd == 0 || (dest & 0x0F) == 0)
                        return true;

                    // Packed raw-bit min/max. This preserves the previous scalar ordering:
                    // normal/sign-mixed lanes use signed integer order; both-negative lanes
                    // invert the comparison. No helper calls and no per-lane branches.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, 0));
                    x.MovdquLoad(1, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0));
                    if (scalarLane >= 0)
                        x.Pshufd(1, 1, ScalarLaneBroadcastImm(scalarLane));

                    x.PxorXmm(3, 3);
                    x.MovdquReg(4, 3);
                    x.Pcmpgtd(4, 0);          // aNeg = 0 > a
                    x.MovdquReg(5, 3);
                    x.Pcmpgtd(5, 1);          // bNeg = 0 > b
                    x.PandXmm(4, 5);          // bothNeg

                    x.MovdquReg(2, isMax ? (byte)0 : (byte)1);
                    x.Pcmpgtd(2, isMax ? (byte)1 : (byte)0); // normal keep-A mask
                    x.MovdquReg(5, isMax ? (byte)1 : (byte)0);
                    x.Pcmpgtd(5, isMax ? (byte)0 : (byte)1); // both-negative keep-A mask

                    x.PandXmm(5, 4);          // bothNeg & reversedCompare
                    x.PandnXmm(4, 2);         // ~bothNeg & normalCompare
                    x.PorXmm(4, 5);           // final keep-A mask
                    EmitPackedSelectPandn(x, 1, 4, 0); // xmm1 = keep ? a : b

                    if ((dest & 0x0F) == 0x0F)
                        x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 1);
                    else
                        EmitStoreSelectedVectorLanesFromXmm(x, dest & 0x0F, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 1);
                    return true;
                }

                private static int FloatBits(float value) => unchecked((int)System.BitConverter.SingleToUInt32Bits(value));

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void ClampVuFloatBits(X64Emitter x, X64Reg bits, X64Reg temp)
                {
                    x.MovReg32Reg32(temp, bits);
                    x.And32Imm(temp, 0x7F800000);

                    x.MovReg32Reg32(X64Reg.RDX, bits);
                    x.And32Imm(X64Reg.RDX, unchecked((int)0x80000000u));
                    x.Cmp32Imm(temp, 0);
                    x.Cmove32RegReg(bits, X64Reg.RDX);

                    x.Or32Imm(X64Reg.RDX, 0x7F7FFFFF);
                    x.Cmp32Imm(temp, 0x7F800000);
                    x.Cmove32RegReg(bits, X64Reg.RDX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void LoadClampedVfLaneToXmm(X64Emitter x, byte xmm, int vf, int lane)
                {
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, lane));
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.MovdXmmFromReg32(xmm, X64Reg.RAX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void LoadClampedAccLaneToXmm(X64Emitter x, byte xmm, int lane)
                {
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersACCOffset + AccOff(lane));
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.MovdXmmFromReg32(xmm, X64Reg.RAX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void LoadClampedRhsToXmm(X64Emitter x, byte xmm, int ft, int lane, int scalarLane, ulong scalarPtr)
                {
                    if (scalarPtr != 0)
                    {
                        int scalarOffset = scalarPtr == NativeVu0I ? Vu0RegistersIOffset : Vu0RegistersQOffset;
                        x.Mov32(X64Reg.RAX, X64Reg.RBP, scalarOffset);
                    }
                    else
                    {
                        int rhsLane = scalarLane >= 0 ? scalarLane : lane;
                        x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, rhsLane));
                    }

                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.MovdXmmFromReg32(xmm, X64Reg.RAX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void BroadcastXmm32(X64Emitter x, byte xmm, int value)
                {
                    x.MovReg32Imm32(X64Reg.RAX, value);
                    x.MovdXmmFromReg32(xmm, X64Reg.RAX);
                    x.Pshufd(xmm, xmm, 0);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitMacLaneFromResultBits(X64Emitter x, int lane, X64Reg bits, X64Reg mac, X64Reg temp)
                {
                    int shift = 3 - lane;

                    x.MovReg32Reg32(temp, bits);
                    x.Shr32Imm(temp, 31);
                    if (shift != 0)
                        x.Shl32Imm(temp, (byte)(shift + 4));
                    else
                        x.Shl32Imm(temp, 4);
                    x.Or32RegReg(mac, temp);

                    x.MovReg32Reg32(temp, bits);
                    x.And32Imm(temp, 0x7FFFFFFF);
                    x.Cmp32Imm(temp, 0);
                    x.SetccReg8(0x94, temp);
                    x.Movzx32FromReg8(temp, temp);
                    if (shift != 0)
                        x.Shl32Imm(temp, (byte)shift);
                    x.Or32RegReg(mac, temp);
                }

                // Macro-mode flags are visible immediately after the instruction.
                // The delayed FMAC pipe is only for VU micro dispatch.
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPublishVu0FlagWrite(X64Emitter x, X64RegPlan p, X64Reg mac, X64Reg status, X64Reg vu0Base)
                {
                    x.Mov32(X64Reg.RAX, vu0Base, Vu0RegistersNextFlagWriteOffset);
                    if (p.Vu0PendingFlagAdvance != 0)
                    {
                        // Slots dead writers before this one skipped (their entries were
                        // overwritten before anything could read them).
                        x.Add32Imm(X64Reg.RAX, p.Vu0PendingFlagAdvance);
                        x.And32Imm(X64Reg.RAX, 3);
                        p.Vu0PendingFlagAdvance = 0;
                    }
                    x.MovMem32BaseIndexScale4Disp32(vu0Base, X64Reg.RAX, Vu0RegistersMacFlagPipeOffset, mac);
                    x.MovMem32BaseIndexScale4Disp32(vu0Base, X64Reg.RAX, Vu0RegistersStatusFlagPipeOffset, status);
                    LoadVu0FlagCycle(x, p, X64Reg.RDX);
                    x.MovMem64BaseIndexScale8Disp32(vu0Base, X64Reg.RAX, Vu0RegistersFlagReadyCycleOffset, X64Reg.RDX);
                    x.Add32Imm(X64Reg.RAX, 1);
                    x.And32Imm(X64Reg.RAX, 3);
                    x.MovMem32(vu0Base, Vu0RegistersNextFlagWriteOffset, X64Reg.RAX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitCommitVu0MacStatus(X64Emitter x, X64RegPlan p, X64Reg packedMacStatus)
                {
                    if (p.Vu0FlagsDead)
                    {
                        // MAC, the non-sticky STATUS bits and this pipe entry are all rewritten
                        // by later writers before any read: keep only what accumulates. ORing the
                        // whole new STATUS adds its sticky bits; its Z/S/U/O bits are replaced by
                        // the next live writer's (old & 0xFF0) merge.
                        x.Shr64Imm(packedMacStatus, 32);
                        x.Or32MemReg(X64Reg.RBP, Vu0RegistersStatusOffset, packedMacStatus);
                        p.Vu0PendingFlagAdvance++;
                        return;
                    }
                    // The pipe slot first (RAX), so MAC goes to the mirror and the slot
                    // straight from the packed value's low half, with no copy.
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersNextFlagWriteOffset);
                    if (p.Vu0PendingFlagAdvance != 0)
                    {
                        // Slots dead writers before this one skipped.
                        x.Add32Imm(X64Reg.RAX, p.Vu0PendingFlagAdvance);
                        x.And32Imm(X64Reg.RAX, 3);
                        p.Vu0PendingFlagAdvance = 0;
                    }
                    if (!p.SuppressVu0MacMirrorWrite)
                        x.MovMem32(X64Reg.RBP, Vu0RegistersMacOffset, packedMacStatus);
                    x.MovMem32BaseIndexScale4Disp32(X64Reg.RBP, X64Reg.RAX, Vu0RegistersMacFlagPipeOffset, packedMacStatus);
                    x.Shr64Imm(packedMacStatus, 32);

                    // Build the new STATUS in packedMacStatus itself (the lookup's status
                    // half already lives there after the shift). RAX is the pipe index.
                    // Keep D/I (bits 4/5) and the sticky bits: FMAC ops only produce Z/S/U/O,
                    // the FDIV unit alone touches D/I (micro epilogue and microVU agree).
                    x.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersStatusOffset);
                    x.And32Imm(X64Reg.RDX, 0x0FF0);
                    x.Or32RegReg(packedMacStatus, X64Reg.RDX);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusOffset, packedMacStatus);
                    x.MovMem32BaseIndexScale4Disp32(X64Reg.RBP, X64Reg.RAX, Vu0RegistersStatusFlagPipeOffset, packedMacStatus);
                    LoadVu0FlagCycle(x, p, X64Reg.RDX);
                    x.MovMem64BaseIndexScale8Disp32(X64Reg.RBP, X64Reg.RAX, Vu0RegistersFlagReadyCycleOffset, X64Reg.RDX);
                    x.Add32Imm(X64Reg.RAX, 1);
                    x.And32Imm(X64Reg.RAX, 3);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersNextFlagWriteOffset, X64Reg.RAX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitCommitVu0MacStatusZero(X64Emitter x, X64RegPlan p)
                {
                    if (p.Vu0FlagsDead)
                    {
                        // Nothing accumulates from an empty write: only the pipe slot advances.
                        p.Vu0PendingFlagAdvance++;
                        return;
                    }
                    if (!p.SuppressVu0MacMirrorWrite)
                        x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersMacOffset, 0);
                    x.Xor32RegReg(X64Reg.R8, X64Reg.R8);
                    x.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersStatusOffset);
                    x.And32Imm(X64Reg.RDX, 0x0FF0);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RDX);
                    EmitPublishVu0FlagWrite(x, p, X64Reg.R8, X64Reg.RDX, X64Reg.RBP);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitStoreSelectedVectorLanesFromXmm(X64Emitter x, int dest, X64Reg baseReg, int baseOff, byte resultXmm)
                {
                    // Compile-time destination mask specialization.  Full XYZW stores
                    // are handled before this helper.  Contiguous XY/XYZ masks use MOVQ
                    // plus one scalar Z store instead of repeated extract/shuffle/stores.
                    if ((dest & 0x0F) == 0x0C)
                    {
                        x.MovqStore(baseReg, baseOff, resultXmm);
                        return;
                    }
                    // A single lane is one PEXTRD (SSE4.1, which the packed clamps already
                    // require) straight to memory: no shuffle, no general register.
                    if ((dest & 0x0F) == 0x0E)
                    {
                        x.MovqStore(baseReg, baseOff, resultXmm);
                        x.PextrdMem(baseReg, baseOff + 8, resultXmm, 2);
                        return;
                    }
                    if ((dest & 0x0F) == 0x06)
                    {
                        // YZ contiguous: pack source lanes 1/2 into the low qword and store once.
                        x.Pshufd(4, resultXmm, 0x09);
                        x.MovqStore(baseReg, baseOff + 4, 4);
                        return;
                    }
                    if ((dest & 0x0F) == 0x03)
                    {
                        // ZW contiguous: pack source lanes 2/3 into the low qword and store once.
                        x.Pshufd(4, resultXmm, 0x0E);
                        x.MovqStore(baseReg, baseOff + 8, 4);
                        return;
                    }
                    if ((dest & 0x0F) == 0x07)
                    {
                        // YZW contiguous: one packed YZ store plus one W scalar store.
                        x.Pshufd(4, resultXmm, 0x09);
                        x.MovqStore(baseReg, baseOff + 4, 4);
                        x.PextrdMem(baseReg, baseOff + 12, resultXmm, 3);
                        return;
                    }

                    for (int lane = 0; lane < 4; lane++)
                    {
                        int bit = 0x8 >> lane;
                        if ((dest & bit) == 0)
                            continue;

                        x.PextrdMem(baseReg, baseOff + (lane << 2), resultXmm, (byte)lane);
                    }
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitMaskedVectorStore(X64Emitter x, X64Reg baseReg, int baseOff, byte resultXmm, byte maskXmm)
                {
                    // old = (old & ~mask) | (result & mask), using PANDN directly.
                    // Keeps resultXmm intact for the MAC/status reduction that follows.
                    x.MovdquLoad(3, baseReg, baseOff);
                    x.MovdquReg(4, resultXmm);
                    x.PandXmm(4, maskXmm);
                    x.PandnXmm(maskXmm, 3);
                    x.PorXmm(maskXmm, 4);
                    x.MovdquStore(baseReg, baseOff, maskXmm);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitLoadPackedClampConstants(X64Emitter x)
                {
                    // Clamp constants are block-prologue state now:
                    //   XMM12 = exponent mask, XMM13 = sign mask, XMM14 = max finite, XMM15 = zero.
                    // Keep this as a no-op so existing macro skeletons stay direct and helper-free.
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedSelectPandn(X64Emitter x, byte dst, byte mask, byte replacement)
                {
                    // dst = (dst & ~mask) | (replacement & mask)
                    // PANDN keeps this exact without building an all-ones temp.
                    x.PandXmm(replacement, mask);
                    x.PandnXmm(mask, dst);
                    x.PorXmm(mask, replacement);
                    x.MovdquReg(dst, mask);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedClampVuFloatBitsWithConstants(X64Emitter x, byte xmm)
                {
                    // Exact nine-instruction packed VU clamp.
                    // XMM13 = sign mask, XMM14 = max finite, XMM6 = minimum normal.
                    x.MovdquReg(4, xmm);
                    x.PandXmm(4, 13);
                    x.MovdquReg(3, 13);
                    x.PandnXmm(3, xmm);
                    x.Minps(3, 14);
                    x.MovdquReg(xmm, 3);
                    x.Cmpps(xmm, 6, 0x01);
                    x.PandnXmm(xmm, 3);
                    x.PorXmm(xmm, 4);
                }

                // An arithmetic operand or result. A chain block runs under MXCSR 0xFFC0 (DAZ +
                // FTZ): the FPU reads a denormal operand as the zero of its sign -- which is what
                // the full clamp flushes it to, and AlignAddends sees exponent 0 either way -- and
                // never produces a denormal or a NaN from clamped operands. What is left of the
                // clamp is exponent 255 to +/-max by sign: PMINSD 0x7F7FFFFF caps the positive
                // patterns, PMINUD 0xFF7FFFFF the negative ones, exactly as the micro code clamps.
                // XMM3 is scratch here (the full clamp clobbers XMM3 and XMM4). Elsewhere (no
                // DAZ/FTZ guarantee) the full clamp.
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedClampArithmetic(X64Emitter x, X64RegPlan p, byte xmm)
                {
                    if (p.CompileMode != X86CompileMode.Chain)
                    {
                        EmitPackedClampVuFloatBitsWithConstants(x, xmm);
                        return;
                    }
                    x.Pminsd(xmm, 14);
                    x.Pminud(xmm, 10); // XMM10 = 0xFF7FFFFF, pinned with the chain's constants
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedClampVuFloatBits(X64Emitter x, byte xmm)
                {
                    EmitPackedClampVuFloatBitsWithConstants(x, xmm);
                }

                private static readonly byte[] ScalarLaneBroadcastImmediates =
                {
                    0x00, 0x55, 0xAA, 0xFF
                };

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static byte ScalarLaneBroadcastImm(int lane)
                {
                    return ScalarLaneBroadcastImmediates[lane & 3];
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitLoadPackedRhs(X64Emitter x, X64RegPlan p, byte dstXmm, int ft, int scalarLane, ulong scalarPtr)
                {
                    // Prologue-owned VU0 base: RBP = VectorUnit_Registers* for the whole block.
                    // Bodies consume RBP directly and do not materialize per-macro VF/I/Q refs.
                    // This keeps EE/COP1 instructions between macros from forcing VU ref reloads.
                    if (scalarPtr != 0)
                    {
                        // I/Q is one scalar value replicated to every lane. Clamp it once in
                        // GPR form before broadcast instead of running the full four-lane
                        // packed clamp after PSHUFD. Exact per-lane result, five fewer emitted
                        // x86 instructions for every scalar I/Q arithmetic macro.
                        int scalarOffset = scalarPtr == NativeVu0I ? Vu0RegistersIOffset : Vu0RegistersQOffset;
                        x.MovdXmmFromMem32(dstXmm, X64Reg.RBP, scalarOffset);
                        x.Pshufd(dstXmm, dstXmm, 0x00);
                        // An arithmetic operand like any VF one: the chain's two-instruction
                        // clamp under DAZ/FTZ, the full clamp elsewhere.
                        EmitPackedClampArithmetic(x, p, dstXmm);
                        return;
                    }

                    x.MovdquLoad(dstXmm, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0));
                    if (scalarLane >= 0)
                        x.Pshufd(dstXmm, dstXmm, ScalarLaneBroadcastImm(scalarLane));
                }

                private static readonly byte[] ClampSlotXmm = { 9, 11 };

                // VU0's flag cycle as every earlier macro left it: the stored value plus the
                // advances still pending in this macro run.
                private static void LoadVu0FlagCycle(X64Emitter x, X64RegPlan p, X64Reg dst)
                {
                    x.Mov64(dst, X64Reg.RBP, Vu0RegistersFlagCycleOffset);
                    if (p.Vu0PendingFlagCycle != 0)
                        x.Add64Imm(dst, p.Vu0PendingFlagCycle);
                }

                // dst = the clamped bits of VF vf, broadcast from lane when lane >= 0. From
                // XMM0 when the previous macro left vf's clamped value there, from an XMM9/11
                // copy when a macro of this run clamped it already, else loaded (and clamped
                // unless stored clamped) -- then copied to a slot when a macro ahead reads it.
                private static void EmitClampedVfOperand(X64Emitter x, X64RegPlan p, byte dst, int vf, int lane)
                {
                    byte imm = lane >= 0 ? ScalarLaneBroadcastImm(lane) : (byte)0;
                    if (p.Vu0Xmm0In == vf)
                    {
                        if (lane >= 0) x.Pshufd(dst, 0, imm);
                        else if (dst != 0) x.MovdquReg(dst, 0);
                        return;
                    }
                    int slot = -1;
                    for (int i = 0; i < p.Vu0ClampSlotVf.Length; i++)
                        if (p.Vu0ClampSlotVf[i] == vf) slot = i;
                    if (slot >= 0)
                    {
                        if (lane >= 0) x.Pshufd(dst, ClampSlotXmm[slot], imm);
                        else x.MovdquReg(dst, ClampSlotXmm[slot]);
                    }
                    else
                    {
                        x.MovdquLoad(dst, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(vf, 0));
                        if (((p.Vu0ClampedVf >> vf) & 1u) == 0)
                        {
                            EmitPackedClampArithmetic(x, p, dst);
                            if (p.CompileMode == X86CompileMode.Chain && vf != 0 &&
                                (p.Vu0ClampSlotWant & (1u << vf)) != 0)
                            {
                                int s = AllocateClampSlot(p, vf);
                                if (s >= 0)
                                    x.MovdquReg(ClampSlotXmm[s], dst);
                            }
                        }
                        if (lane >= 0) x.Pshufd(dst, dst, imm);
                    }
                    if (dst == 0)
                        p.Vu0Xmm0In = -1;
                }

                private static int AllocateClampSlot(X64RegPlan p, int vf)
                {
                    int[] g = p.Vu0ClampSlotVf;
                    for (int i = 0; i < g.Length; i++)
                        if (g[i] < 0) { g[i] = vf; return i; }
                    // Both taken: replace the copy read furthest ahead (never again first),
                    // and only for a register read sooner than that one (-1: no slot).
                    int slot = -1, far = -1;
                    for (int i = 0; i < g.Length; i++)
                    {
                        int d = (p.Vu0ClampSlotWant & (1u << g[i])) != 0 ? p.Vu0VfNextRead[g[i]] : int.MaxValue;
                        if (d > far) { far = d; slot = i; }
                    }
                    if (p.Vu0VfNextRead[vf] >= far)
                        return -1;
                    g[slot] = vf;
                    return slot;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedMacFromStoredVector(X64Emitter x, X64Reg baseReg, int baseOff, X64Reg mac)
                {
                    for (int lane = 0; lane < 4; lane++)
                    {
                        x.Mov32(X64Reg.RAX, baseReg, baseOff + (lane << 2));
                        EmitMacLaneFromResultBits(x, lane, X64Reg.RAX, mac, X64Reg.RCX);
                    }
                }

                // Hardware MAC underflow/overflow come from the RAW pre-clamp result
                // (VUflags VU_MAC_UPDATE); the clamped result has already destroyed
                // both conditions (denormal -> +-0, Inf -> +-Fmax). rawXmm is the
                // caller's pre-clamp snapshot. Constants: XMM13 sign mask, XMM14 max
                // finite, XMM6 min normal, XMM15 packed zero. All raw magnitudes are
                // <= 0x7F800000 so signed PCMPGTD equals the unsigned compare, and no
                // NaNs exist (operands were clamped). Underflow lanes contribute only
                // the U bit here: their Z bit already comes from the clamped-zero mask.
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedMacUnderOver(X64Emitter x, byte rawXmm, X64Reg mac, int laneMask)
                {
                    x.MovdquReg(3, 13);
                    x.PandnXmm(3, rawXmm);          // xmm3 = |raw|
                    x.MovdquReg(4, 3);
                    x.Pcmpgtd(4, 14);               // overflow lanes: |raw| > max finite
                    x.Movmskps(X64Reg.RAX, 4);
                    x.MovdquReg(4, 6);
                    x.Pcmpgtd(4, 3);                // below-min lanes (includes true zeros)
                    x.Pcmpeqd(3, 15);               // raw == +-0 lanes (integer compare on |raw|)
                    x.PandnXmm(3, 4);               // underflow = below-min & ~zero
                    x.Movmskps(X64Reg.RCX, 3);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
                    if (laneMask != 0x0F)
                        x.And32Imm(X64Reg.RAX, laneMask | (laneMask << 4));
                    if (Vu0Near(NativeVu0MacUnderOverLookup, out int uoDisp))
                        x.Mov64BaseIndexScale8Disp32(X64Reg.RCX, X64Reg.RBP, X64Reg.RAX, uoDisp);
                    else
                    {
                        X86BlockEmitter.LoadVu0MacUnderOverLookupPtr(x, X64Reg.R10);
                        x.Mov64BaseIndexScale8(X64Reg.RCX, X64Reg.R10, X64Reg.RAX);
                    }
                    x.Or64RegReg(mac, X64Reg.RCX);
                }

                // The whole MAC/STATUS lookup in a chain block, which runs under DAZ + FTZ: an
                // arithmetic result is never denormal there, so its float compare with zero is
                // the integer test |raw| == 0 that the underflow mask needs anyway -- one
                // compare serves both. Same lookups, same bits as the two-step form below.
                // XMM2-4 are scratch (the callers' result is stored before the flags).
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedMacChain(X64Emitter x, byte rawXmm, X64Reg mac, int laneMask)
                {
                    x.MovdquReg(3, 13);
                    x.PandnXmm(3, rawXmm);          // xmm3 = |raw|
                    x.MovdquReg(4, 3);
                    x.Pcmpgtd(4, 14);               // overflow lanes: |raw| > max finite
                    x.MovdquReg(2, 6);
                    x.Pcmpgtd(2, 3);                // below-min lanes (includes true zeros)
                    x.Pcmpeqd(3, 15);               // zero lanes: |raw| == 0
                    x.Movmskps(X64Reg.RAX, rawXmm);
                    x.Movmskps(X64Reg.RCX, 3);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
                    if (laneMask != 0x0F)
                        x.And32Imm(X64Reg.RAX, laneMask | (laneMask << 4));
                    if (Vu0Near(NativeVu0MacStatusCombinedLookup, out int msDisp))
                        x.Mov64BaseIndexScale8Disp32(mac, X64Reg.RBP, X64Reg.RAX, msDisp);
                    else
                    {
                        X86BlockEmitter.LoadVu0MacStatusCombinedLookupPtr(x, X64Reg.R10);
                        x.Mov64BaseIndexScale8(mac, X64Reg.R10, X64Reg.RAX);
                    }
                    x.PandnXmm(3, 2);               // underflow = below-min & ~zero
                    x.Movmskps(X64Reg.RAX, 4);
                    x.Movmskps(X64Reg.RCX, 3);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
                    if (laneMask != 0x0F)
                        x.And32Imm(X64Reg.RAX, laneMask | (laneMask << 4));
                    if (Vu0Near(NativeVu0MacUnderOverLookup, out int uoDisp))
                        x.Mov64BaseIndexScale8Disp32(X64Reg.RCX, X64Reg.RBP, X64Reg.RAX, uoDisp);
                    else
                    {
                        X86BlockEmitter.LoadVu0MacUnderOverLookupPtr(x, X64Reg.R10);
                        x.Mov64BaseIndexScale8(X64Reg.RCX, X64Reg.R10, X64Reg.RAX);
                    }
                    x.Or64RegReg(mac, X64Reg.RCX);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedMacFromResultXmm(X64Emitter x, X64RegPlan p, byte resultXmm, byte rawXmm, X64Reg mac)
                {
                    if (p.CompileMode == X86CompileMode.Chain)
                    {
                        EmitPackedMacChain(x, rawXmm, mac, 0x0F);
                        return;
                    }
                    // VU_MAC_UPDATE derives sign and zero from the raw arithmetic result.
                    // The clamped result is only the stored value; using it here turns raw
                    // denormals into false zero flags instead of underflow-only flags.
                    x.Movmskps(X64Reg.RAX, rawXmm);

                    x.MovdquReg(3, rawXmm);
                    x.Cmpps(3, 15, 0x00);
                    x.Movmskps(X64Reg.RCX, 3);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
                    if (Vu0Near(NativeVu0MacStatusCombinedLookup, out int msDisp))
                        x.Mov64BaseIndexScale8Disp32(mac, X64Reg.RBP, X64Reg.RAX, msDisp);
                    else
                    {
                        X86BlockEmitter.LoadVu0MacStatusCombinedLookupPtr(x, X64Reg.R10);
                        x.Mov64BaseIndexScale8(mac, X64Reg.R10, X64Reg.RAX);
                    }
                    EmitPackedMacUnderOver(x, rawXmm, mac, 0x0F);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitPackedMacFromResultXmmMasked(X64Emitter x, X64RegPlan p, byte resultXmm, byte rawXmm, X64Reg mac, int dest)
                {
                    int laneMask = 0;
                    if ((dest & 0x8) != 0) laneMask |= 0x1;
                    if ((dest & 0x4) != 0) laneMask |= 0x2;
                    if ((dest & 0x2) != 0) laneMask |= 0x4;
                    if ((dest & 0x1) != 0) laneMask |= 0x8;
                    if (p.CompileMode == X86CompileMode.Chain)
                    {
                        EmitPackedMacChain(x, rawXmm, mac, laneMask);
                        return;
                    }

                    x.Movmskps(X64Reg.RAX, rawXmm);
                    x.And32Imm(X64Reg.RAX, laneMask);

                    x.MovdquReg(3, rawXmm);
                    x.Cmpps(3, 15, 0x00);
                    x.Movmskps(X64Reg.RCX, 3);
                    x.And32Imm(X64Reg.RCX, laneMask);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
                    if (Vu0Near(NativeVu0MacStatusCombinedLookup, out int msDisp))
                        x.Mov64BaseIndexScale8Disp32(mac, X64Reg.RBP, X64Reg.RAX, msDisp);
                    else
                    {
                        X86BlockEmitter.LoadVu0MacStatusCombinedLookupPtr(x, X64Reg.R10);
                        x.Mov64BaseIndexScale8(mac, X64Reg.R10, X64Reg.RAX);
                    }
                    EmitPackedMacUnderOver(x, rawXmm, mac, laneMask);
                }

                // The FMAC adder aligns the smaller-exponent addend to the larger one's LSB
                // by truncation -- no guard bits -- and only then adds, rounding toward
                // zero; x86 rounds the exact sum instead, which differs whenever the signs
                // differ and the smaller addend has bits below that LSB (VU1's AlignAddends
                // describes the GIF tag case). Per lane, d = max(e_other - e_self, 0) and the keep
                // mask is cvttps2dq(-2^d): all ones for the larger addend, 0x80000000 from
                // d = 31 up; an addend wholly below the other's LSB (d >= 24) becomes zero.
                // XMM12 is the exponent mask and XMM15 zero (the resident macro constants).
                // Both addends must be clamped (no exponent 255).
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitVu0AlignAddends(X64Emitter x, byte a, byte b, byte t1, byte t2, byte t3)
                {
                    if (X64Emitter.UseAvx)
                    {
                        if (Vu0Near(NativeVu0PackedClampConstants, out int cDisp))
                            x.AlignAddendsAvx(a, b, t1, t2, t3, X64Reg.RBP, cDisp, cDisp + 96, cDisp + 128, cDisp + 112);
                        else
                        {
                            x.MovReg64Imm64(X64Reg.R10, (long)NativeVu0PackedClampConstants);
                            x.AlignAddendsAvx(a, b, t1, t2, t3, X64Reg.R10, 0, 96, 128, 112);
                        }
                        return;
                    }
                    x.MovdquReg(t1, a);
                    x.PandXmm(t1, 12);
                    x.MovdquReg(t2, b);
                    x.PandXmm(t2, 12);
                    x.MovdquReg(t3, t1);
                    x.Psubd(t3, t2);
                    x.Psubd(t2, t1);
                    x.Pmaxsd(t2, 15);
                    x.Pmaxsd(t3, 15);
                    x.MovReg64Imm64(X64Reg.R10, (long)NativeVu0PackedClampConstants);
                    x.MovdquLoad(t1, X64Reg.R10, 80);
                    x.Pcmpgtd(t1, t2);
                    x.PandXmm(a, t1);
                    x.MovdquLoad(t1, X64Reg.R10, 96);
                    x.Paddd(t2, t1);
                    x.Cvttps2dq(t2, t2);
                    x.PandXmm(a, t2);
                    x.MovdquLoad(t1, X64Reg.R10, 80);
                    x.Pcmpgtd(t1, t3);
                    x.PandXmm(b, t1);
                    x.MovdquLoad(t1, X64Reg.R10, 96);
                    x.Paddd(t3, t1);
                    x.Cvttps2dq(t3, t3);
                    x.PandXmm(b, t3);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVu0VectorBinaryPackedAnyDest(X64Emitter x, X64RegPlan p, int dest, int fd, int fs, int ft, int scalarLane, ulong scalarPtr, byte opKind, bool writeAcc)
                {
                    // Exact VU0 destination semantics: a zero destination mask still
                    // publishes MAC/STATUS with MAC=0, but does not need any arithmetic.
                    if (dest == 0)
                    {
                        EmitCommitVu0MacStatusZero(x, p);
                        p.Vu0ClampProducer = p.CurrentInstructionIndex;
                        return true;
                    }

                    // A same-VF RHS (VMUL vf1, vf1, vf1x) is the FS bits again: taken from
                    // the clamped FS register, with neither a second load nor a second clamp
                    // (the clamp is lane-wise, so clamp-then-broadcast is broadcast-then-clamp).
                    bool reuseFs = scalarPtr == 0 && fs == ft;

                    // Operand clamps (vuDouble): VF registers hold RAW bits now that the
                    // bit-move loads (LQC2/QMTC2/VLQ*) no longer clamp; hardware clamps
                    // denormal/Inf operands transiently on every arithmetic read. Skipped
                    // for a register an earlier arithmetic macro just stored clamped; I/Q
                    // are clamped by EmitLoadPackedRhs. An ft the previous macro left in
                    // XMM0 is fetched before XMM0 takes fs. ft goes first in any case: its slot
                    // decision (the operand reread soonest, typically) is made before fs's.
                    if (!reuseFs && scalarPtr == 0)
                    {
                        EmitClampedVfOperand(x, p, 1, ft, scalarLane);
                        EmitClampedVfOperand(x, p, 0, fs, -1);
                    }
                    else
                    {
                        EmitClampedVfOperand(x, p, 0, fs, -1);
                        if (reuseFs)
                        {
                            if (scalarLane >= 0) x.Pshufd(1, 0, ScalarLaneBroadcastImm(scalarLane));
                            else x.MovdquReg(1, 0);
                        }
                        else if (scalarPtr == 0)
                            EmitClampedVfOperand(x, p, 1, ft, scalarLane);
                        else
                            EmitLoadPackedRhs(x, p, 1, ft, scalarLane, scalarPtr);
                    }

                    if (opKind == 0)
                    {
                        EmitVu0AlignAddends(x, 0, 1, 2, 3, 4);
                        x.Addps(0, 1);
                    }
                    else if (opKind == 1)
                    {
                        EmitVu0AlignAddends(x, 0, 1, 2, 3, 4);
                        x.Subps(0, 1);
                    }
                    else x.Mulps(0, 1);

                    // XMM5 = raw pre-clamp result: MAC U/O flags come from raw bits.
                    x.MovdquReg(5, 0);
                    EmitPackedClampArithmetic(x, p, 0);
                    if (dest == 0xF)
                    {
                        if (writeAcc && !p.SuppressVu0DestWrite)
                            x.MovdquStore(X64Reg.RBP, Vu0RegistersACCOffset + AccOff(0), 0);
                        else if (fd != 0 && !p.SuppressVu0DestWrite)
                            x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 0);
                        // fd == 0 is architecturally transient: flags come from the computed
                        // result, then VF0 is restored.  Do not short-circuit to old VF0.
                        EmitPackedMacFromResultXmm(x, p, 0, 5, X64Reg.R8);
                    }
                    else
                    {
                        if (writeAcc && !p.SuppressVu0DestWrite)
                            EmitStoreSelectedVectorLanesFromXmm(x, dest, X64Reg.RBP, Vu0RegistersACCOffset + AccOff(0), 0);
                        else if (fd != 0 && !p.SuppressVu0DestWrite)
                            EmitStoreSelectedVectorLanesFromXmm(x, dest, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 0);
                        // Partial-dest flags are produced only from selected transient lanes.
                        EmitPackedMacFromResultXmmMasked(x, p, 0, 5, X64Reg.R8, dest);
                    }

                    EmitCommitVu0MacStatus(x, p, X64Reg.R8);
                    RecordVu0ClampedWrite(p, dest, fd, writeAcc);
                    RecordVu0Xmm0Result(p, dest, fd, writeAcc);
                    return true;
                }

                // The stored result is the clamped xmm0, so a full-width write leaves the
                // destination clamped; a partial one keeps the old lanes, so it stays
                // whatever it was. A suppressed store leaves memory, and the bit, unchanged.
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                // XMM0 still holds the clamped result (the flag code uses XMM2-5 and GPRs): a
                // full stored write leaves it equal to the destination for the next macro.
                private static void RecordVu0Xmm0Result(X64RegPlan p, int dest, int fd, bool writeAcc)
                {
                    p.Vu0Xmm0Reg = !p.SuppressVu0DestWrite && dest == 0xF
                        ? (writeAcc ? 32 : fd != 0 ? fd : -1) : -1;
                }

                private static void RecordVu0ClampedWrite(X64RegPlan p, int dest, int fd, bool writeAcc)
                {
                    if (!p.SuppressVu0DestWrite && dest == 0xF)
                    {
                        if (writeAcc)
                            p.Vu0ClampedAcc = true;
                        else if (fd != 0)
                            p.Vu0ClampedVf |= 1u << fd;
                    }
                    p.Vu0ClampProducer = p.CurrentInstructionIndex;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVu0VectorMaddPackedAnyDest(X64Emitter x, X64RegPlan p, int dest, int fd, int fs, int ft, int scalarLane, ulong scalarPtr, bool subtract, bool writeAcc)
                {
                    // Exact zero-mask handling: publish MAC=0/STATUS update without
                    // performing useless ACC/fs/ft loads or packed math.
                    if (dest == 0)
                    {
                        EmitCommitVu0MacStatusZero(x, p);
                        p.Vu0ClampProducer = p.CurrentInstructionIndex;
                        return true;
                    }

                    // Same-VF RHS: the clamped FS bits again (as the binary path).
                    bool reuseFs = scalarPtr == 0 && fs == ft;
                    // Operand clamps (vuDouble) on fs, ft and ACC, with the same skips as the
                    // binary path; fs and ft first, so a VF the previous macro left in XMM0
                    // is taken before XMM0 gets ACC. ACC is the common one: VMULA/VMADDA
                    // chains reread the ACC the previous op just left in XMM0, clamped.
                    // ft before fs, so its slot decision (the operand reread soonest,
                    // typically) is made first.
                    if (!reuseFs && scalarPtr == 0)
                    {
                        EmitClampedVfOperand(x, p, 2, ft, scalarLane);
                        EmitClampedVfOperand(x, p, 1, fs, -1);
                    }
                    else
                    {
                        EmitClampedVfOperand(x, p, 1, fs, -1);
                        if (reuseFs)
                        {
                            if (scalarLane >= 0) x.Pshufd(2, 1, ScalarLaneBroadcastImm(scalarLane));
                            else x.MovdquReg(2, 1);
                        }
                        else
                            EmitLoadPackedRhs(x, p, 2, ft, scalarLane, scalarPtr);
                    }
                    if (p.Vu0Xmm0In != 32)
                    {
                        x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersACCOffset + AccOff(0));
                        if (!p.Vu0ClampedAcc)
                            EmitPackedClampArithmetic(x, p, 0);
                    }
                    p.Vu0Xmm0In = -1;
                    x.Mulps(1, 2);
                    EmitVu0AlignAddends(x, 0, 1, 2, 3, 4);
                    if (subtract) x.Subps(0, 1);
                    else x.Addps(0, 1);
                    // XMM5 = raw pre-clamp result: MAC U/O flags come from raw bits.
                    x.MovdquReg(5, 0);
                    EmitPackedClampArithmetic(x, p, 0);

                    if (dest == 0xF)
                    {
                        if (writeAcc && !p.SuppressVu0DestWrite)
                            x.MovdquStore(X64Reg.RBP, Vu0RegistersACCOffset + AccOff(0), 0);
                        else if (fd != 0 && !p.SuppressVu0DestWrite)
                            x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 0);
                        // fd == 0 is architecturally transient: flags come from the computed
                        // result, then VF0 is restored.  Do not short-circuit to old VF0.
                        EmitPackedMacFromResultXmm(x, p, 0, 5, X64Reg.R8);
                    }
                    else
                    {
                        if (writeAcc && !p.SuppressVu0DestWrite)
                            EmitStoreSelectedVectorLanesFromXmm(x, dest, X64Reg.RBP, Vu0RegistersACCOffset + AccOff(0), 0);
                        else if (fd != 0 && !p.SuppressVu0DestWrite)
                            EmitStoreSelectedVectorLanesFromXmm(x, dest, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), 0);
                        // Partial-dest flags are produced only from selected transient lanes.
                        EmitPackedMacFromResultXmmMasked(x, p, 0, 5, X64Reg.R8, dest);
                    }

                    EmitCommitVu0MacStatus(x, p, X64Reg.R8);
                    RecordVu0ClampedWrite(p, dest, fd, writeAcc);
                    RecordVu0Xmm0Result(p, dest, fd, writeAcc);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVu0VectorBinary(X64Emitter x, X64RegPlan p, int dest, int fd, int fs, int ft, int scalarLane, ulong scalarPtr, byte opKind, bool writeAcc)
                {
                    if (scalarPtr != 0 && scalarPtr != NativeVu0I && scalarPtr != NativeVu0Q)
                        return false;

                    return EmitVu0VectorBinaryPackedAnyDest(x, p, dest & 0x0F, fd, fs, ft, scalarLane, scalarPtr, opKind, writeAcc);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVu0VectorMadd(X64Emitter x, X64RegPlan p, int dest, int fd, int fs, int ft, int scalarLane, ulong scalarPtr, bool subtract, bool writeAcc)
                {
                    if (scalarPtr != 0 && scalarPtr != NativeVu0I && scalarPtr != NativeVu0Q)
                        return false;

                    return EmitVu0VectorMaddPackedAnyDest(x, p, dest & 0x0F, fd, fs, ft, scalarLane, scalarPtr, subtract, writeAcc);
                }


                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVu0OuterProduct(X64Emitter x, X64RegPlan p, int dest, int fd, int fs, int ft, bool subtractFromAcc)
                {

                    int xyzDest = 0x0E;

                    // Cross-product lane mapping:
                    //   x = fs.y * ft.z
                    //   y = fs.z * ft.x
                    //   z = fs.x * ft.y
                    // w is intentionally ignored, matching the previous scalar skeleton.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, 0));
                    x.MovdquLoad(1, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0));
                    // Operand clamps (vuDouble) — lane-wise, so applying before the
                    // cross-product shuffles is equivalent.
                    EmitPackedClampArithmetic(x, p, 0);
                    EmitPackedClampArithmetic(x, p, 1);
                    x.Pshufd(0, 0, 0xC9);
                    x.Pshufd(1, 1, 0xD2);
                    x.Mulps(0, 1);

                    // Keep the subtract result in XMM2 instead of copying it back to XMM0.
                    // The result register is a compile-time emitter choice, so this removes
                    // one native MOVDQU from every VOPMSUB path with no runtime branch.
                    byte resultXmm = 0;
                    if (subtractFromAcc)
                    {
                        x.MovdquLoad(2, X64Reg.RBP, Vu0RegistersACCOffset + AccOff(0));
                        // ACC operand clamp for VOPMSUB.
                        EmitPackedClampArithmetic(x, p, 2);
                        EmitVu0AlignAddends(x, 2, 0, 1, 3, 4);
                        x.Subps(2, 0);
                        resultXmm = 2;
                    }

                    // XMM5 = raw pre-clamp result: MAC U/O flags come from raw bits.
                    x.MovdquReg(5, resultXmm);
                    EmitPackedClampArithmetic(x, p, resultXmm);
                    if (!p.SuppressVu0DestWrite)
                    {
                        if (subtractFromAcc && fd != 0)
                            EmitStoreSelectedVectorLanesFromXmm(x, xyzDest, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fd, 0), resultXmm);
                        else if (!subtractFromAcc)
                            EmitStoreSelectedVectorLanesFromXmm(x, xyzDest, X64Reg.RBP, Vu0RegistersACCOffset + AccOff(0), resultXmm);
                    }

                    EmitPackedMacFromResultXmmMasked(x, p, resultXmm, 5, X64Reg.R8, xyzDest);
                    // W is a non-dest lane: its MAC bits clear (microVU AND_XYZW); the xyz
                    // lookup above already left them zero, nothing to fold back.
                    EmitCommitVu0MacStatus(x, p, X64Reg.R8);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVITOF(X64Emitter x, int dest, int ft, int fs, int shift)
                {
                    if (ft == 0 || (dest & 0x0F) == 0)
                        return true;

                    // Packed signed-dword -> float conversion for VITOF0/4/12/15.
                    // Direct SSE only: one vector load, one CVTDQ2PS, optional packed scale,
                    // one packed VU clamp, then full or masked store.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, 0));
                    x.Cvtdq2ps(0, 0);
                    if (shift != 0)
                    {
                        x.MovReg32Imm32(X64Reg.RAX, FloatBits(1.0f / (1 << shift)));
                        x.MovdXmmFromReg32(1, X64Reg.RAX);
                        x.Pshufd(1, 1, 0x00);
                        x.Mulps(0, 1);
                    }
                    EmitPackedClampVuFloatBitsWithConstants(x, 0);

                    if ((dest & 0x0F) == 0x0F)
                        x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0), 0);
                    else
                        EmitStoreSelectedVectorLanesFromXmm(x, dest & 0x0F, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0), 0);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVFTOI(X64Emitter x, int dest, int ft, int fs, int shift)
                {
                    if (ft == 0 || (dest & 0x0F) == 0)
                        return true;

                    // Packed VFTOI0/4/12/15: scale first, then use the scaled
                    // float bits for the same exponent/sign saturation decision
                    // as the scalar VU path.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, 0));

                    if (shift != 0)
                    {
                        x.MovReg32Imm32(X64Reg.RAX, FloatBits((float)(1 << shift)));
                        x.MovdXmmFromReg32(1, X64Reg.RAX);
                        x.Pshufd(1, 1, 0x00);
                        x.Mulps(0, 1);
                    }

                    x.MovdquReg(2, 13);
                    x.PandnXmm(2, 0);              // abs(scaled bits)
                    BroadcastXmm32(x, 3, 0x4EFFFFFF);
                    x.Pcmpgtd(2, 3);               // abs >= 0x4F000000

                    x.MovdquReg(4, 0);
                    x.PsradImm(4, 31);             // sign bit -> full lane mask
                    BroadcastXmm32(x, 1, 0x7FFFFFFF);
                    x.MovdquReg(5, 13);            // 0x80000000 negative saturation
                    EmitPackedSelectPandn(x, 1, 4, 5);

                    x.Cvttps2dq(0, 0);
                    EmitPackedSelectPandn(x, 0, 2, 1);
                    if ((dest & 0x0F) == 0x0F)
                        x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0), 0);
                    else
                        EmitStoreSelectedVectorLanesFromXmm(x, dest & 0x0F, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, 0), 0);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitStoreVu0QBusy(X64Emitter x, int cycles)
                {
                    X86BlockEmitter.LoadVu0QBusyCyclesPtr(x, X64Reg.R11);
                    x.MovMem32Imm32(X64Reg.R11, 0, cycles);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitStoreVu0QFromBits(X64Emitter x, X64Reg bits)
                {
                    x.MovMem32(X64Reg.RBP, Vu0RegistersQOffset, bits);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitVu0ApproxSqrtFromAbsBits(X64Emitter x, X64Reg absBits, byte rootXmm, byte halfXmm, byte tempXmm)
                {
                    // Direct scalar SSE sqrt path. Status/sign/zero handling remains in
                    // the caller; this body only converts the already-absolute clamped
                    // bits into Q. This replaces the old four-iteration Newton sequence
                    // that emitted a large div/add/mul loop into every VSQRT/VRSQRT.
                    x.MovdXmmFromReg32(rootXmm, absBits);
                    x.Sqrtss(rootXmm, rootXmm);
                    x.MovdReg32FromXmm(X64Reg.RAX, rootXmm);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitClearQStatus(X64Emitter x)
                {
                    // Mirrors MACRO_VDIV/MACRO_VRSQRT: clear current D/I only; the sticky DS/IS
                    // bits accumulate (microVU divI/divD OR both the current and sticky bit).
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersStatusOffset);
                    x.And32Imm(X64Reg.RAX, 0xFCF);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVDIV(X64Emitter x, int fs, int ft, int fsLane, int ftLane)
                {
                    if (NativeVu0QBusyCycles == 0)
                        return false;

                    // R11 is dispatcher-supplied VF base.
                    x.Mov32(X64Reg.R8, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, fsLane));
                    x.Mov32(X64Reg.R9, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, ftLane));

                    EmitClearQStatus(x);
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.R9);
                    x.And32Imm(X64Reg.RCX, 0x7F800000);
                    int statusDone = x.JnzRel32Placeholder();
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.R8);
                    x.And32Imm(X64Reg.RCX, 0x7F800000);
                    int divByZero = x.JnzRel32Placeholder();
                    x.Or32Imm(X64Reg.RAX, 0x410); // I + sticky IS latch (hardware; matches interpreter)
                    int storeStatus = x.JmpRel32Placeholder();
                    x.PatchRel32(divByZero, x.Position);
                    x.Or32Imm(X64Reg.RAX, 0x820); // D + sticky DS latch
                    x.PatchRel32(statusDone, x.Position);
                    x.PatchRel32(storeStatus, x.Position);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RAX);

                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R9);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.MovReg32Reg32(X64Reg.R10, X64Reg.RAX); // keep clamped divisor for the normal DIVSS path
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
                    x.And32Imm(X64Reg.RCX, 0x7F800000);
                    int normal = x.JnzRel32Placeholder();
                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
                    x.Xor32RegReg(X64Reg.RAX, X64Reg.R9);
                    x.And32Imm(X64Reg.RAX, unchecked((int)0x80000000u));
                    x.Or32Imm(X64Reg.RAX, 0x7F7FFFFF);
                    int done = x.JmpRel32Placeholder();

                    x.PatchRel32(normal, x.Position);
                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.MovdXmmFromReg32(0, X64Reg.RAX);
                    x.MovdXmmFromReg32(1, X64Reg.R10);
                    x.Divss(0, 1);
                    x.MovdReg32FromXmm(X64Reg.RAX, 0);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);

                    x.PatchRel32(done, x.Position);
                    EmitStoreVu0QFromBits(x, X64Reg.RAX);
                    EmitStoreVu0QBusy(x, 0);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVSQRT(X64Emitter x, int ft, int ftLane)
                {
                    if (NativeVu0QBusyCycles == 0)
                        return false;

                    // R11 is dispatcher-supplied VF base.
                    x.Mov32(X64Reg.R8, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, ftLane));

                    // MACRO_VSQRT: STATUS &= 0xFCF (sticky IS/DS kept, like VDIV/VRSQRT),
                    // then I + IS when the CLAMPED operand is < 0 -- i.e. sign
                    // set with a nonzero exponent; -0 and negative denormals (clamped to -0)
                    // do not raise it.
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersStatusOffset);
                    x.And32Imm(X64Reg.RAX, 0xFCF);
                    x.Test32Imm(X64Reg.R8, unchecked((int)0x80000000u));
                    int notNegative = x.JzRel32Placeholder();
                    x.Test32Imm(X64Reg.R8, 0x7F800000);
                    int negativeZero = x.JzRel32Placeholder();
                    x.Or32Imm(X64Reg.RAX, 0x410); // I + sticky IS latch
                    x.PatchRel32(notNegative, x.Position);
                    x.PatchRel32(negativeZero, x.Position);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RAX);

                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.And32Imm(X64Reg.RAX, 0x7FFFFFFF);
                    EmitVu0ApproxSqrtFromAbsBits(x, X64Reg.RAX, 0, 1, 2);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    EmitStoreVu0QFromBits(x, X64Reg.RAX);
                    EmitStoreVu0QBusy(x, 0);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVRSQRT(X64Emitter x, int fs, int ft, int fsLane, int ftLane)
                {
                    if (NativeVu0QBusyCycles == 0)
                        return false;

                    // R11 is dispatcher-supplied VF base.
                    x.Mov32(X64Reg.R8, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(fs, fsLane));
                    x.Mov32(X64Reg.R9, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(ft, ftLane));

                    EmitClearQStatus(x);
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.R9);
                    x.And32Imm(X64Reg.RCX, 0x7F800000);
                    int ftNonZero = x.JnzRel32Placeholder();
                    x.Or32Imm(X64Reg.RAX, 0x820); // D + sticky DS latch
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.R8);
                    x.And32Imm(X64Reg.RCX, 0x7F800000);
                    int storeStatus = x.JnzRel32Placeholder();
                    x.Or32Imm(X64Reg.RAX, 0x410); // I + sticky IS latch
                    int statusDone = x.JmpRel32Placeholder();
                    x.PatchRel32(ftNonZero, x.Position);
                    x.Test32Imm(X64Reg.R9, unchecked((int)0x80000000u));
                    int statusNotNegative = x.JzRel32Placeholder();
                    x.Or32Imm(X64Reg.RAX, 0x410); // I + sticky IS latch
                    x.PatchRel32(statusNotNegative, x.Position);
                    x.PatchRel32(storeStatus, x.Position);
                    x.PatchRel32(statusDone, x.Position);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RAX);

                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.MovReg32Reg32(X64Reg.R10, X64Reg.RAX);
                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R9);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);
                    x.MovReg32Reg32(X64Reg.R11, X64Reg.RAX); // keep clamped ft for SQRT denominator
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
                    x.And32Imm(X64Reg.RCX, 0x7F800000);
                    int normal = x.JnzRel32Placeholder();
                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
                    x.Xor32RegReg(X64Reg.RAX, X64Reg.R9);
                    x.And32Imm(X64Reg.RAX, unchecked((int)0x80000000u));
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.R8);
                    x.And32Imm(X64Reg.RCX, 0x7F800000);
                    int fsZeroToo = x.JzRel32Placeholder();
                    x.Or32Imm(X64Reg.RAX, 0x7F7FFFFF);
                    x.PatchRel32(fsZeroToo, x.Position);
                    int done = x.JmpRel32Placeholder();

                    x.PatchRel32(normal, x.Position);
                    x.MovdXmmFromReg32(0, X64Reg.R10);
                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.R11);
                    x.And32Imm(X64Reg.RAX, 0x7FFFFFFF);
                    EmitVu0ApproxSqrtFromAbsBits(x, X64Reg.RAX, 1, 2, 3);
                    x.MovdXmmFromReg32(1, X64Reg.RAX);
                    x.Divss(0, 1);
                    x.MovdReg32FromXmm(X64Reg.RAX, 0);
                    ClampVuFloatBits(x, X64Reg.RAX, X64Reg.RCX);

                    x.PatchRel32(done, x.Position);
                    EmitStoreVu0QFromBits(x, X64Reg.RAX);
                    EmitStoreVu0QBusy(x, 0);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVCALLMS(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeVu0Running == 0 || NativeVu0Stalled == 0)
                        return false;

                    int imm15 = op.MacroImm15;

                    EmitFillVu0FlagPipes(x, p);

                    // Start the new VU0 epoch exactly like the interpreter: zero debt.
                    // The local baseline excludes instructions that retired before VCALLMS;
                    // VCALLMS itself is counted later because VU0 is Running after it retires.
                    // Launch: VU0's clock starts level with the EE, so the program owes
                    // nothing for EE time that ran before it. This replaces zeroing a counter
                    // AND re-basing a frame slot, and unlike the frame slot it survives
                    // leaving and re-entering the chain.
                    X86BlockEmitter.EmitLevelVuWithEe(x, p, (long)NativeVu0Count);
                    X86BlockEmitter.LoadVu0RunningPtr(x, X64Reg.R11);

                    // Imm15 is a 15-bit field but VU0's code memory only spans 9 bits
                    // (512 instruction pairs / 4KB) -- must mask to that range the same
                    // way TPC does below, or an Imm15 with any upper bit set sends VU0
                    // to a wrapped/garbage position instead of the intended one.
                    x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersPositionOffset, (imm15 & 0x1FF) << 1);
                    x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersTpcOffset, imm15 & 0x1FF);
                    x.MovMem8Imm8(X64Reg.R11, 0, 1);
                    X86BlockEmitter.LoadVu0StalledPtr(x, X64Reg.R11);
                    x.MovMem8Imm8(X64Reg.R11, 0, 0);
                    x.OrMem32Imm32(X64Reg.RBP, Vu0RegistersVpuStatOffset, 1);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVCALLMSR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeVu0Running == 0 || NativeVu0Stalled == 0 || NativeVu0Cmsar0 == 0)
                        return false;

                    EmitFillVu0FlagPipes(x, p);

                    // Same launch accounting as VCALLMS: authoritative debt is zero and
                    // the in-block baseline begins at this instruction boundary.
                    // Launch: VU0's clock starts level with the EE, so the program owes
                    // nothing for EE time that ran before it. This replaces zeroing a counter
                    // AND re-basing a frame slot, and unlike the frame slot it survives
                    // leaving and re-entering the chain.
                    X86BlockEmitter.EmitLevelVuWithEe(x, p, (long)NativeVu0Count);
                    X86BlockEmitter.LoadVu0RunningPtr(x, X64Reg.R11);

                    // Mask CMSAR0 to VU0's real 9-bit range once and reuse it for both
                    // TPC and Position -- reloading CMSAR0 unmasked for Position (as
                    // this used to do) reintroduces the same wrapped-jump bug VCALLMS
                    // above guards against.
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersCmsar0Offset);
                    x.And32Imm(X64Reg.RAX, 0x1FF);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersTpcOffset, X64Reg.RAX);
                    x.Shl32Imm(X64Reg.RAX, 1);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersPositionOffset, X64Reg.RAX);
                    x.MovMem8Imm8(X64Reg.R11, 0, 1);
                    X86BlockEmitter.LoadVu0StalledPtr(x, X64Reg.R11);
                    x.MovMem8Imm8(X64Reg.R11, 0, 0);
                    x.OrMem32Imm32(X64Reg.RBP, Vu0RegistersVpuStatOffset, 1);
                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVFDataLoad(X64Emitter x, ref R5900.ICacheEntry op, bool preDec, bool postInc)
                {
                    int vi = op.MacroIs & 0x0F;

                    // Keep VI base live through address generation.  The old path called
                    // LoadVu0VI/StoreVu0VI/LoadVu0DataMemAddressFromVI, each of which
                    // rematerialized the VU0 struct/VI base.  This emits the same address
                    // and post/pre update semantics with one VI-base materialization on the
                    // hot side, then switches R10 to VF base only for the vector copy.
                    if (preDec && vi != 0)
                    {
                        x.Movsx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi));
                        x.Sub32Imm(X64Reg.RAX, 1);
                        x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi), X64Reg.RAX);
                    }

                    // ECX = VI (unsigned 16-bit qword address). Bit 10 selects the VU1 register
                    // window (VU0 map 0x4000-0x43FF): 0x400+n = VU1 VF[n], 0x420+n = VU1 VI[n] in
                    // lane x, 0x430-0x43F control regs (read as 0). Same mapping as MACRO_VLQD/VLQI.
                    x.Movzx32FromMem16(X64Reg.RCX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi));

                    // For VLQI the VI post-increment is architecturally visible only
                    // after the macro completes; the address above was formed from the
                    // original VI, so commit it now while nothing else is live.
                    if (postInc && op.Fs != 0)
                    {
                        x.Movsx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi));
                        x.Add32Imm(X64Reg.RAX, 1);
                        x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi), X64Reg.RAX);
                    }

                    x.Test32Imm(X64Reg.RCX, 0x400);
                    int ramPath = x.JzRel32Placeholder();

                    // ---- window ----
                    x.And32Imm(X64Reg.RCX, 0x3F);
                    x.Cmp32Imm(X64Reg.RCX, 0x20);
                    int notVf = x.JaeRel32Placeholder();
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.MovReg64Imm64(X64Reg.R11, (long)NativeVu1Registers);
                    x.Add64RegReg(X64Reg.R11, X64Reg.RCX);
                    int vfLoad = x.JmpRel32Placeholder();

                    x.PatchRel32(notVf, x.Position);
                    int done = -1;
                    if (op.Ft != 0)
                    {
                        // VI range: lane x = zero-extended VU1 VI[n], other lanes 0; control
                        // range: every enabled lane 0.
                        x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                        x.Cmp32Imm(X64Reg.RCX, 0x30);
                        int ctrl = x.JaeRel32Placeholder();
                        x.Sub32Imm(X64Reg.RCX, 0x20);
                        x.Shl32Imm(X64Reg.RCX, 1);
                        x.MovReg64Imm64(X64Reg.R11, (long)(NativeVu1Registers + 512ul));
                        x.Add64RegReg(X64Reg.R11, X64Reg.RCX);
                        x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R11, 0);
                        x.PatchRel32(ctrl, x.Position);
                        if ((op.MacroDest & 0x8) != 0) x.MovMem32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0), X64Reg.RAX);
                        if ((op.MacroDest & 0x4) != 0) x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 1), 0);
                        if ((op.MacroDest & 0x2) != 0) x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 2), 0);
                        if ((op.MacroDest & 0x1) != 0) x.MovMem32Imm32(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 3), 0);
                    }
                    done = x.JmpRel32Placeholder();

                    // ---- VU0 RAM ----
                    x.PatchRel32(ramPath, x.Position);
                    x.And32Imm(X64Reg.RCX, 0xFF);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    X86BlockEmitter.LoadVu0DataMemPtr(x, X64Reg.R11);
                    x.Add64RegReg(X64Reg.R11, X64Reg.RCX);

                    x.PatchRel32(vfLoad, x.Position);
                    if (op.Ft != 0)
                    {
                        // Bit move: VF registers architecturally hold RAW 128-bit data.
                        // Clamping here shredded any data (integers, pointers) games
                        // round-trip through VF; arithmetic clamps its own operands.
                        x.MovdquLoad(0, X64Reg.R11, 0);
                        if ((op.MacroDest & 0x0F) == 0x0F)
                            x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0), 0);
                        else
                            EmitStoreSelectedVectorLanesFromXmm(x, op.MacroDest & 0x0F, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0), 0);
                    }
                    x.PatchRel32(done, x.Position);

                    return true;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVFDataStore(X64Emitter x, ref R5900.ICacheEntry op, bool preDec, bool postInc)
                {
                    int vi = op.MacroIt & 0x0F;

                    if (preDec && op.Ft != 0)
                    {
                        x.Movsx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi));
                        x.Sub32Imm(X64Reg.RAX, 1);
                        x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi), X64Reg.RAX);
                    }

                    // ECX = VI (unsigned 16-bit qword address); bit 10 = VU1 register window,
                    // same mapping as MACRO_VSQD/VSQI (VF range stores lanes into VU1 VF[n], VI
                    // range takes lane x's low halfword into VU1 VI[n], control range drops).
                    x.Movzx32FromMem16(X64Reg.RCX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi));

                    // For VSQI, post-increment can be committed before the final VF
                    // copy because the instruction has no intervening observable state
                    // and the data address was already formed from the original VI.
                    if (postInc && op.Ft != 0)
                    {
                        x.Movsx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi));
                        x.Add32Imm(X64Reg.RAX, 1);
                        x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(vi), X64Reg.RAX);
                    }

                    x.Test32Imm(X64Reg.RCX, 0x400);
                    int ramPath = x.JzRel32Placeholder();

                    // ---- window ----
                    x.And32Imm(X64Reg.RCX, 0x3F);
                    x.Cmp32Imm(X64Reg.RCX, 0x20);
                    int notVf = x.JaeRel32Placeholder();
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.MovReg64Imm64(X64Reg.R11, (long)NativeVu1Registers);
                    x.Add64RegReg(X64Reg.R11, X64Reg.RCX);
                    int vfStore = x.JmpRel32Placeholder();

                    x.PatchRel32(notVf, x.Position);
                    int done;
                    if ((op.MacroDest & 0x8) != 0)
                    {
                        // VI range (VI00 hardwired, 0x20 skipped): VI[n] = low halfword of lane x.
                        x.Cmp32Imm(X64Reg.RCX, 0x30);
                        int ctrl = x.JaeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RCX, 0x20);
                        int vi00 = x.JeRel32Placeholder();
                        x.Sub32Imm(X64Reg.RCX, 0x20);
                        x.Shl32Imm(X64Reg.RCX, 1);
                        x.MovReg64Imm64(X64Reg.R11, (long)(NativeVu1Registers + 512ul));
                        x.Add64RegReg(X64Reg.R11, X64Reg.RCX);
                        x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 0));
                        x.MovMem16FromReg16(X64Reg.R11, 0, X64Reg.RAX);
                        x.PatchRel32(ctrl, x.Position);
                        x.PatchRel32(vi00, x.Position);
                    }
                    done = x.JmpRel32Placeholder();

                    // ---- VU0 RAM ----
                    x.PatchRel32(ramPath, x.Position);
                    x.And32Imm(X64Reg.RCX, 0xFF);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    X86BlockEmitter.LoadVu0DataMemPtr(x, X64Reg.R11);
                    x.Add64RegReg(X64Reg.R11, X64Reg.RCX);

                    x.PatchRel32(vfStore, x.Position);
                    if ((op.MacroDest & 0x0F) == 0x0F)
                    {
                        x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 0));
                        x.MovdquStore(X64Reg.R11, 0, 0);
                    }
                    else
                    {
                        if ((op.MacroDest & 0x8) != 0) { x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 0)); x.MovMem32(X64Reg.R11, 0, X64Reg.RAX); }
                        if ((op.MacroDest & 0x4) != 0) { x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 1)); x.MovMem32(X64Reg.R11, 4, X64Reg.RAX); }
                        if ((op.MacroDest & 0x2) != 0) { x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 2)); x.MovMem32(X64Reg.R11, 8, X64Reg.RAX); }
                        if ((op.MacroDest & 0x1) != 0) { x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 3)); x.MovMem32(X64Reg.R11, 12, X64Reg.RAX); }
                    }
                    x.PatchRel32(done, x.Position);

                    return true;
                }

                private delegate void ViBinaryEmitter(X64Emitter x);

                private static readonly ViBinaryEmitter[] ViBinaryEmitters =
                {
                    static x => x.Add32RegReg(X64Reg.RAX, X64Reg.RCX),
                    static x => x.And32RegReg(X64Reg.RAX, X64Reg.RCX),
                    static x => x.Or32RegReg(X64Reg.RAX, X64Reg.RCX),
                    static x => x.Sub32RegReg(X64Reg.RAX, X64Reg.RCX)
                };

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static bool EmitVI3(X64Emitter x, ref R5900.ICacheEntry op, byte kind)
                {
                    int id = op.MacroId & 0x0F;
                    if (id == 0)
                        return true;

                    // Dispatcher supplies VI base in R11 for integer macro bodies.
                    // Consume it directly: two loads + one store, no per-lane base reloads.
                    x.Movsx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.MacroIs));
                    x.Movsx32FromMem16(X64Reg.RCX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.MacroIt));
                    ViBinaryEmitters[kind & 3](x);
                    x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(id), X64Reg.RAX);
                    return true;
                }

                // COP2 branches are delay-slot owners: the block builder always emits them
                // through EmitNativeBranch (condition + delay slot + taken/fallthrough edges).
                // Reaching the plain instruction path would silently drop the branch, so these
                // report "not emitted" and bounce the block to the interpreter instead.
                public static bool Emitx86_BC2F(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => false;
                public static bool Emitx86_BC2FL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => false;
                public static bool Emitx86_BC2T(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => false;
                public static bool Emitx86_BC2TL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => false;
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_CFC2(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Rt == 0)
                        return true;

                    uint rd = op.Rd;
                    if (rd < 16u)
                    {
                        x.Movzx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.Rd));
                        x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(op.Rt), X64Reg.RAX);
                        return true;
                    }

                    // VPU_STAT is the register the EE polls to see whether VU1 has
                    // finished, so VU1 has to be level with the EE before it is read --
                    // the interpreter's MACRO_CFC2 case 29 does exactly this.
                    if (rd == 29u)
                        X86BlockEmitter.EmitVu1SyncThrough(x, p);

                    bool signExtendControl = rd != 20u && (rd == 16u || rd == 17u || rd == 18u ||
                        (rd < (uint)Cfc2ControlOffsets.Length && Cfc2ControlOffsets[rd] >= 0));

                    switch (rd)
                    {
                        // Real hardware's CFC2 (VU0.cpp) reads VU0.VI[_Fs_].UL directly,
                        // with no ready-check/delay of any kind -- the 4-cycle flag-pipe
                        // latency is a micro-mode-internal FMAC pipeline property, not
                        // something that applies to a macro-mode register read. Going
                        // through the delayed ring-buffer lookup (EmitReadVu0ReadyFlag)
                        // here was the wrong model entirely, not just mistimed -- read
                        // the live register directly, matching the interpreter fix in
                        // VU0/Macro/Instructions.cs's MACRO_CFC2.
                        case 16u:
                            x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersStatusOffset);
                            break;
                        case 17u:
                            x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersMacOffset);
                            break;
                        case 18u:
                            x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersClipOffset);
                            break;
                        default:
                        {
                            int controlOffset = rd < (uint)Cfc2ControlOffsets.Length ? Cfc2ControlOffsets[rd] : -1;
                            if (controlOffset < 0)
                                x.MovReg32Imm32(X64Reg.RAX, 0);
                            else
                                x.Mov32(X64Reg.RAX, X64Reg.RBP, controlOffset);
                            if (rd == 20u)
                            {
                                // MACRO_CFC2 case 20: R & 0x7FFFFF into the LOW 32 bits only;
                                // the upper half of the doubleword is left untouched.
                                x.And32Imm(X64Reg.RAX, 0x007FFFFF);
                                x.MovMem32(p.GPrBase, X64RegPlan.GprOffset(op.Rt), X64Reg.RAX);
                                return true;
                            }
                            break;
                        }
                    }

                    if (signExtendControl)
                        x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
                    x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(op.Rt), X64Reg.RAX);
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_CTC2(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    uint rd = op.Rd;
                    if (rd == 0)
                        return true;

                    if (rd <= 15u)
                    {
                        x.Mov32(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(op.Rt));
                        StoreVu0VI(x, op.Rd, X64Reg.RAX);
                        return true;
                    }

                    int controlOffset = rd < (uint)Cfc2ControlOffsets.Length ? Cfc2ControlOffsets[rd] : -1;
                    if (controlOffset < 0)
                        return true;

                    x.Mov32(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(op.Rt));
                    if (rd == 17u || rd == 26u || rd == 29u)
                        return true;
                    if (rd == 16u)
                    {
                        x.And32Imm(X64Reg.RAX, 0x0FC0);
                        x.Mov32(X64Reg.RCX, X64Reg.RBP, Vu0RegistersStatusOffset);
                        x.And32Imm(X64Reg.RCX, 0x003F);
                        x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
                    }
                    else if (rd == 20u)
                    {
                        x.And32Imm(X64Reg.RAX, 0x007FFFFF);
                        x.Or32Imm(X64Reg.RAX, 0x3F800000);
                    }
                    else if (rd == 21u)
                    {
                        x.MovMem32(X64Reg.RBP, Vu0RegistersIRawOffset, X64Reg.RAX);
                        x.MovMem32(X64Reg.RBP, Vu0RegistersIOffset, X64Reg.RAX);
                        return true;
                    }
                    else if (rd == 28u)
                    {
                        if (NativeVu0Running == 0 || NativeVu0Stalled == 0)
                            return false;
                        x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
                        x.And32Imm(X64Reg.RAX, 0x00000C0C);
                        x.MovMem32(X64Reg.RBP, controlOffset, X64Reg.RAX);
                        x.Test32Imm(X64Reg.RCX, 0x2);
                        int noVu0Reset = x.JzRel32Placeholder();
                        X86BlockEmitter.LoadVu0RunningPtr(x, X64Reg.R11);
                        x.MovMem8Imm8(X64Reg.R11, 0, 0);
                        X86BlockEmitter.LoadVu0StalledPtr(x, X64Reg.R11);
                        x.MovMem8Imm8(X64Reg.R11, 0, 0);
                        EmitResetVu0FbrstState(x);
                        x.Mov32(X64Reg.RDX, X64Reg.RBP, Vu0RegistersVpuStatOffset);
                        x.And32Imm(X64Reg.RDX, unchecked((int)0xFFFFFF00u));
                        x.MovMem32(X64Reg.RBP, Vu0RegistersVpuStatOffset, X64Reg.RDX);
                        x.And32Imm(X64Reg.RAX, unchecked((int)0xFFFFFF00u));
                        x.MovMem32(X64Reg.RBP, controlOffset, X64Reg.RAX);
                        x.PatchRel32(noVu0Reset, x.Position);
                        x.Test32Imm(X64Reg.RCX, 0x200);
                        int noVu1Reset = x.JzRel32Placeholder();
                        x.OrMem32Imm32(X64Reg.RBP, Vu0RegistersVu1ControlOffset, 0x2);
                        x.PatchRel32(noVu1Reset, x.Position);
                        return true;
                    }
                    else if (rd == 31u)
                    {
                        x.MovMem32(X64Reg.RBP, controlOffset, X64Reg.RAX);
                        X86BlockEmitter.EmitVu1SyncThrough(x, p);
                        x.Mov32(X64Reg.RAX, X64Reg.RBP, controlOffset);
                        x.And32Imm(X64Reg.RAX, 0xFFFF);
                        x.MovMem32(X64Reg.RBP, Vu0RegistersVu1StartAddressOffset, X64Reg.RAX);
                        x.OrMem32Imm32(X64Reg.RBP, Vu0RegistersVu1ControlOffset, 0x1);
                        return true;
                    }
                    x.MovMem32(X64Reg.RBP, controlOffset, X64Reg.RAX);
                    if (rd == 16u || rd == 17u)
                        EmitFillVu0FlagPipes(x, p);
                    return true;
                }
                // LQC2/SQC2 address resolution: one table row per 32 MB (addr >> 25) holding the
                // host base, the in-region mask and the limit the masked offset must stay below.
                // Scratchpad (0x70000000, 16 KB) and main RAM through segments 0/2/3/8/A with
                // address bits 27..25 clear -- exactly the ranges the branchy decode accepted;
                // every other row has limit 0, the bus error it raised. 16-byte aligned like it.
                // Every row that maps anything masks with this (32 MB, 16-byte aligned); the rows
                // that map nothing have limit 0, so the mask is an immediate, not a table load.
                private const uint Cop2AddressMask = 0x01FFFFF0u;
                // A table within a 32-bit displacement of RBP (VU0's register base): its offset
                // from RBP, so the access is one operand instead of a 64-bit address load first.
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                private static bool Vu0Near(ulong address, out int disp)
                {
                    long d = (long)address - (long)NativeVu0Registers;
                    if (address != 0 && NativeVu0Registers != 0 && d > int.MinValue / 2 && d < int.MaxValue / 2)
                    {
                        disp = (int)d;
                        return true;
                    }
                    disp = 0;
                    return false;
                }
                private static long _cop2AddressTable;
                private static ulong _cop2AddressTableRam, _cop2AddressTableSpr;

                // The table's two arrays, one entry per 32 MB row: the (masked) offset limit,
                // then the host base (128 * 4 + 128 * 8 bytes, inside Cop2AddressAreaSize).
                private const int Cop2LimitsOffset = 0;
                private const int Cop2HostsOffset = 128 * 4;

                // A memory cell off RBP (VU0's register base) holding host pointer ram, for a
                // compare without a 64-bit immediate: the COP2 table's host for row 0, when that
                // is ram and the table is within reach (else false).
                internal static bool RamPointerCellNear(long ram, out int disp)
                {
                    disp = 0;
                    long table = Cop2AddressTable();
                    if (table == 0 || *(long*)(table + Cop2HostsOffset) != ram || !Vu0Near((ulong)table, out int d))
                        return false;
                    disp = d + Cop2HostsOffset;
                    return true;
                }

                private static long Cop2AddressTable()
                {
                    if (_cop2AddressTable != 0 && _cop2AddressTableRam == NativeEeRamMem64 &&
                        _cop2AddressTableSpr == NativeEeScratchMem64)
                        return _cop2AddressTable;
                    // VU0's area for it (allocated once with its RuntimeState); nothing is
                    // allocated while compiling but this fallback, once, without VU0.
                    byte* t = PX86.PS2Emulator.VU.VU0.VU0.instance != null ? PX86.PS2Emulator.VU.VU0.VU0.instance.Cop2AddressArea : null;
                    if (t == null)
                        t = _cop2AddressTable != 0 ? (byte*)_cop2AddressTable
                            : (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(128 * 16);
                    for (int i = 0; i < 128; i++)
                    {
                        ulong host = 0; uint limit = 0;
                        int top = i >> 3;
                        if (i == 0x38)
                        {
                            host = NativeEeScratchMem64; limit = 0x4000u;
                        }
                        else if ((i & 7) == 0 && ((0x50Du >> top) & 1u) != 0)
                        {
                            host = NativeEeRamMem64; limit = 0xFFFFFFFFu;
                        }
                        *(ulong*)(t + Cop2HostsOffset + i * 8) = host;
                        *(uint*)(t + Cop2LimitsOffset + i * 4) = limit;
                    }
                    _cop2AddressTableRam = NativeEeRamMem64;
                    _cop2AddressTableSpr = NativeEeScratchMem64;
                    _cop2AddressTable = (long)t;
                    return _cop2AddressTable;
                }

                // RDX = in-region offset, R11 = host base on return; faults inline.
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                private static void EmitCop2Address(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    // The base from the GPR cache when the previous instruction left it there (the
                    // cache survives macros; the bank is authoritative either way).
                    GprCache.ReadAddress32(x, p, X64Reg.RDX, op.Rs, op.MacroOffset16);
                    // RAX = the 32 MB row: its limit (scale 4) and its host base (scale 8).
                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.RDX);
                    x.Shr32Imm(X64Reg.RAX, 25);
                    long cop2Table = Cop2AddressTable();
                    if (p.CompileMode == X86CompileMode.Chain && Vu0Near((ulong)cop2Table, out int tableDisp))
                    {
                        x.And32Imm(X64Reg.RDX, unchecked((int)Cop2AddressMask));
                        x.Cmp32BaseIndexScaleDisp(X64Reg.RDX, X64Reg.RBP, X64Reg.RAX, 2, tableDisp + Cop2LimitsOffset);
                        int farFault = x.JaeRel32Placeholder();
                        x.Mov64BaseIndexScaleDisp(X64Reg.R11, X64Reg.RBP, X64Reg.RAX, 3, tableDisp + Cop2HostsOffset);
                        x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                        {
                            PendingCount = p.PendingCountCycles, Kind = 10, Entry = farFault, OpIndex = op.iIndex,
                            PendingFlagCycle = p.Vu0PendingFlagCycle
                        });
                        return;
                    }
                    x.MovReg64Imm64(X64Reg.R11, cop2Table);
                    x.And32Imm(X64Reg.RDX, unchecked((int)Cop2AddressMask));
                    x.Cmp32BaseIndexScaleDisp(X64Reg.RDX, X64Reg.R11, X64Reg.RAX, 2, Cop2LimitsOffset);
                    int fault = x.JaeRel32Placeholder();
                    x.Mov64BaseIndexScaleDisp(X64Reg.R11, X64Reg.R11, X64Reg.RAX, 3, Cop2HostsOffset);
                    if (p.CompileMode == X86CompileMode.Chain)
                    {
                        // The bus error at the end of the block: nothing to jump over here.
                        x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                        {
                            PendingCount = p.PendingCountCycles, Kind = 10, Entry = fault, OpIndex = op.iIndex,
                            PendingFlagCycle = p.Vu0PendingFlagCycle
                        });
                        return;
                    }
                    int resolved = x.JmpRel32Placeholder();
                    x.PatchRel32(fault, x.Position);
                    X86BlockEmitter.EmitExceptionStateBlock(x, p, op.iIndex);
                    x.MovEaxImm32(EXC_BusError_Data);
                    x.JmpToNegativeReturnRel32Placeholder();
                    x.PatchRel32(resolved, x.Position);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_LQC2(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Ft == 0)
                        return true;

                    if (NativeEeRamMem64 == 0 || NativeEeScratchMem64 == 0)
                        return false;

                    EmitCop2Address(x, p, ref op);
                    // Bit move: LQC2 loads RAW 128-bit data into VF (games memcpy
                    // arbitrary data through VF via LQC2/SQC2 -- clamping here turned
                    // small integers into 0 and 0xFFxxxxxx words into 0xFF7FFFFF,
                    // i.e. "kernel overwritten with float garbage").
                    x.MovdquLoadBaseIndex(0, X64Reg.R11, X64Reg.RDX);
                    x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0), 0);
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_QMFC2(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Rt == 0)
                        return true;

                    // One 16-byte move: the GPR is read back whole by the 128-bit ops, which a
                    // pair of 8-byte stores cannot forward to.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + (op.Rd << 4));
                    x.MovdquStore(p.GPrBase, X64RegPlan.GprOffset(op.Rt), 0);
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_QMTC2(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Rd == 0)
                        return true;

                    // Bit move: QMTC2 transfers the RAW 128-bit GPR into VF (no clamp;
                    // matches hardware and the interpreter).
                    // One 16-byte move (the GPR was most often just written whole by a 128-bit op).
                    x.MovdquLoad(0, p.GPrBase, X64RegPlan.GprOffset(op.Rt));
                    x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + (op.Rd << 4), 0);
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_SQC2(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeEeRamMem64 == 0 || NativeEeScratchMem64 == 0)
                        return false;

                    EmitCop2Address(x, p, ref op);
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0));
                    x.MovdquStoreBaseIndex(X64Reg.R11, X64Reg.RDX, 0);

                    // SQC2 is a VU0 vector data-store path.  Do not invalidate EE instruction-cache
                    // metadata here: executable-code writes are owned by normal EE store paths
                    // (SB/SH/SW/SD/SQ/SWL/SWR/SDL/SDR and COP1 stores).  Keeping SQC2 out of the
                    // invalidator avoids unnecessary helper calls and preserves the rule that only
                    // CPU-side memory stores can tear down recompiled EE instruction blocks.
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VABS(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Ft == 0 || (op.MacroDest & 0x0F) == 0)
                        return true;

                    // Clear the sign bit in every lane without materializing an abs mask.
                    // PSLLD/PSRLD is two emitted instructions versus broadcast-mask + PAND.
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 0));
                    x.PslldImm(0, 1);
                    x.PsrldImm(0, 1);
                    if ((op.MacroDest & 0x0F) == 0x0F)
                        x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0), 0);
                    else
                        EmitStoreSelectedVectorLanesFromXmm(x, op.MacroDest & 0x0F, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0), 0);
                    return true;
                }
                public static bool Emitx86_VADD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, 0, false);
                public static bool Emitx86_VADDA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, 0, true);
                public static bool Emitx86_VADDAi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, 0, true);
                public static bool Emitx86_VADDAq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, 0, true);
                public static bool Emitx86_VADDAw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, 0, true);
                public static bool Emitx86_VADDAx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, 0, true);
                public static bool Emitx86_VADDAy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, 0, true);
                public static bool Emitx86_VADDAz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, 0, true);
                public static bool Emitx86_VADDi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, 0, false);
                public static bool Emitx86_VADDq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, 0, false);
                public static bool Emitx86_VADDw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, 0, false);
                public static bool Emitx86_VADDx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, 0, false);
                public static bool Emitx86_VADDy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, 0, false);
                public static bool Emitx86_VADDz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, 0, false);
                public static bool Emitx86_VCALLMS(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVCALLMS(x, p, ref op);
                public static bool Emitx86_VCALLMSR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVCALLMSR(x, p, ref op);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VCLIP(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    // Clamp |ft.w| to the VCLIP compare threshold exactly as the scalar
                    // path did, then compare X/Y/Z in parallel.  PCMPGTD matches the old
                    // signed raw-bit JLE ordering; XORing the sign bit yields the negative
                    // magnitude comparison.  One 64-byte lookup interleaves the six bits.
                    x.Mov32(X64Reg.RCX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 3));
                    x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
                    x.And32Imm(X64Reg.RCX, 0x7FFFFFFF);
                    x.And32Imm(X64Reg.RAX, 0x7F800000);
                    x.MovReg32Imm32(X64Reg.RDX, 0x007FFFFF);
                    x.Cmp32Imm(X64Reg.RAX, 0);
                    x.Cmove32RegReg(X64Reg.RCX, X64Reg.RDX);

                    x.MovdXmmFromReg32(1, X64Reg.RCX);
                    x.Pshufd(1, 1, 0x00);
                    x.MovdquLoad(0, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, 0));
                    x.MovdquReg(2, 0);
                    x.Pcmpgtd(0, 1);
                    x.PxorXmm(2, 13);
                    x.Pcmpgtd(2, 1);
                    x.Movmskps(X64Reg.RAX, 0);
                    x.And32Imm(X64Reg.RAX, 7);
                    x.Movmskps(X64Reg.RDX, 2);
                    x.And32Imm(X64Reg.RDX, 7);
                    x.Shl32Imm(X64Reg.RDX, 3);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RDX);
                    X86BlockEmitter.LoadVu0ClipBitsLookupPtr(x, X64Reg.R10);
                    x.Movzx32FromBytePtrR10PlusIndex(X64Reg.RDX, X64Reg.RAX);

                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersClipOffset);
                    x.Shl32Imm(X64Reg.RAX, 6);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RDX);
                    x.And32Imm(X64Reg.RAX, 0x00FFFFFF);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersClipOffset, X64Reg.RAX);
                    return true;
                }
                public static bool Emitx86_VDIV(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVDIV(x, op.Fs, op.Ft, op.MacroFsf & 3, op.MacroFtf & 3);
                public static bool Emitx86_VFTOI0(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFTOI(x, op.MacroDest, op.Ft, op.Fs, 0);
                public static bool Emitx86_VFTOI12(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFTOI(x, op.MacroDest, op.Ft, op.Fs, 12);
                public static bool Emitx86_VFTOI15(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFTOI(x, op.MacroDest, op.Ft, op.Fs, 15);
                public static bool Emitx86_VFTOI4(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFTOI(x, op.MacroDest, op.Ft, op.Fs, 4);
                public static bool Emitx86_VIADD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVI3(x, ref op, 0);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VIADDI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    int it = op.MacroIt & 0x0F;
                    if (it == 0)
                        return true;

                    // R11 is dispatcher-supplied VI base.
                    x.Movsx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.MacroIs));
                    int imm5 = op.MacroImm5;
                    if ((imm5 & 0x10) != 0)
                        imm5 |= unchecked((int)0xFFFFFFE0);

                    x.Add32Imm(X64Reg.RAX, imm5);
                    x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(it), X64Reg.RAX);
                    return true;
                }
                public static bool Emitx86_VIAND(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVI3(x, ref op, 1);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VILWR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    int it = op.MacroIt & 0x0F;
                    if (it == 0)
                        return true;

                    if (NativeVu0DataMem == 0 || NativeVu1Registers == 0)
                        return false;

                    if (op.MacroDest == 0)
                        return true;
                    int lane = LastDestLane(op.MacroDest);

                    // ECX = VI qword address; bit 10 = VU1 register window (see MACRO_VILWR):
                    // VF range reads the lane from VU1 VF[n]; VI range yields VU1 VI[n] for
                    // lane x and 0 for the others; control range reads 0.
                    x.Movzx32FromMem16(X64Reg.RCX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.MacroIs));
                    x.Test32Imm(X64Reg.RCX, 0x400);
                    int ramPath = x.JzRel32Placeholder();

                    x.And32Imm(X64Reg.RCX, 0x3F);
                    x.Cmp32Imm(X64Reg.RCX, 0x20);
                    int notVf = x.JaeRel32Placeholder();
                    x.Shl32Imm(X64Reg.RCX, 4);
                    x.MovReg64Imm64(X64Reg.R10, (long)NativeVu1Registers);
                    x.Add64RegReg(X64Reg.R10, X64Reg.RCX);
                    int laneLoad = x.JmpRel32Placeholder();

                    x.PatchRel32(notVf, x.Position);
                    x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                    int store = -1;
                    if (lane == 0)
                    {
                        x.Cmp32Imm(X64Reg.RCX, 0x30);
                        int ctrl = x.JaeRel32Placeholder();
                        x.Sub32Imm(X64Reg.RCX, 0x20);
                        x.Shl32Imm(X64Reg.RCX, 1);
                        x.MovReg64Imm64(X64Reg.R10, (long)(NativeVu1Registers + 512ul));
                        x.Add64RegReg(X64Reg.R10, X64Reg.RCX);
                        x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R10, 0);
                        x.PatchRel32(ctrl, x.Position);
                    }
                    store = x.JmpRel32Placeholder();

                    x.PatchRel32(ramPath, x.Position);
                    x.And32Imm(X64Reg.RCX, 0xFF);
                    x.Shl32Imm(X64Reg.RCX, 4);
                    X86BlockEmitter.LoadVu0DataMemPtr(x, X64Reg.R10);
                    x.Add64RegReg(X64Reg.R10, X64Reg.RCX);
                    x.PatchRel32(laneLoad, x.Position);
                    x.Mov32(X64Reg.RAX, X64Reg.R10, lane << 2);
                    x.PatchRel32(store, x.Position);
                    x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(it), X64Reg.RAX);
                    return true;
                }
                public static bool Emitx86_VIOR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVI3(x, ref op, 2);
                public static bool Emitx86_VISUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVI3(x, ref op, 3);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VISWR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeVu0DataMem == 0 || NativeVu1Registers == 0)
                        return false;

                    // RCX = zero-extended VI[it] value, RAX = VI[is] qword address; bit 10 =
                    // VU1 register window (see MACRO_VISWR): VF range stores the value into the
                    // enabled lanes of VU1 VF[n]; VI range writes VU1 VI[n] (n != 0) from lane x;
                    // control range drops the store.
                    x.Movzx32FromMem16(X64Reg.RCX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.MacroIt));
                    x.Movzx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.MacroIs));
                    x.Test32Imm(X64Reg.RAX, 0x400);
                    int ramPath = x.JzRel32Placeholder();

                    x.And32Imm(X64Reg.RAX, 0x3F);
                    x.Cmp32Imm(X64Reg.RAX, 0x20);
                    int notVf = x.JaeRel32Placeholder();
                    x.Shl32Imm(X64Reg.RAX, 4);
                    x.MovReg64Imm64(X64Reg.R10, (long)NativeVu1Registers);
                    x.Add64RegReg(X64Reg.R10, X64Reg.RAX);
                    int laneStore = x.JmpRel32Placeholder();

                    x.PatchRel32(notVf, x.Position);
                    if ((op.MacroDest & 0x8) != 0)
                    {
                        x.Cmp32Imm(X64Reg.RAX, 0x30);
                        int ctrl = x.JaeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RAX, 0x20);
                        int vi00 = x.JeRel32Placeholder();
                        x.Sub32Imm(X64Reg.RAX, 0x20);
                        x.Shl32Imm(X64Reg.RAX, 1);
                        x.MovReg64Imm64(X64Reg.R10, (long)(NativeVu1Registers + 512ul));
                        x.Add64RegReg(X64Reg.R10, X64Reg.RAX);
                        x.MovMem16FromReg16(X64Reg.R10, 0, X64Reg.RCX);
                        x.PatchRel32(ctrl, x.Position);
                        x.PatchRel32(vi00, x.Position);
                    }
                    int done = x.JmpRel32Placeholder();

                    x.PatchRel32(ramPath, x.Position);
                    x.And32Imm(X64Reg.RAX, 0xFF);
                    x.Shl32Imm(X64Reg.RAX, 4);
                    X86BlockEmitter.LoadVu0DataMemPtr(x, X64Reg.R10);
                    x.Add64RegReg(X64Reg.R10, X64Reg.RAX);
                    x.PatchRel32(laneStore, x.Position);
                    if ((op.MacroDest & 0x8) != 0) x.MovMem32(X64Reg.R10, 0, X64Reg.RCX);
                    if ((op.MacroDest & 0x4) != 0) x.MovMem32(X64Reg.R10, 4, X64Reg.RCX);
                    if ((op.MacroDest & 0x2) != 0) x.MovMem32(X64Reg.R10, 8, X64Reg.RCX);
                    if ((op.MacroDest & 0x1) != 0) x.MovMem32(X64Reg.R10, 12, X64Reg.RCX);
                    x.PatchRel32(done, x.Position);
                    return true;
                }
                public static bool Emitx86_VITOF0(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVITOF(x, op.MacroDest, op.Ft, op.Fs, 0);
                public static bool Emitx86_VITOF12(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVITOF(x, op.MacroDest, op.Ft, op.Fs, 12);
                public static bool Emitx86_VITOF15(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVITOF(x, op.MacroDest, op.Ft, op.Fs, 15);
                public static bool Emitx86_VITOF4(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVITOF(x, op.MacroDest, op.Ft, op.Fs, 4);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VLQD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeVu0DataMem == 0 || NativeVu1Registers == 0)
                        return false;
                    return EmitVFDataLoad(x, ref op, true, false);
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VLQI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeVu0DataMem == 0 || NativeVu1Registers == 0)
                        return false;
                    return EmitVFDataLoad(x, ref op, false, true);
                }
                public static bool Emitx86_VMADD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, false, false);
                public static bool Emitx86_VMADDA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, false, true);
                public static bool Emitx86_VMADDAi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, false, true);
                public static bool Emitx86_VMADDAq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, false, true);
                public static bool Emitx86_VMADDAw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, false, true);
                public static bool Emitx86_VMADDAx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, false, true);
                public static bool Emitx86_VMADDAy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, false, true);
                public static bool Emitx86_VMADDAz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, false, true);
                public static bool Emitx86_VMADDi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, false, false);
                public static bool Emitx86_VMADDq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, false, false);
                public static bool Emitx86_VMADDw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, false, false);
                public static bool Emitx86_VMADDx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, false, false);
                public static bool Emitx86_VMADDy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, false, false);
                public static bool Emitx86_VMADDz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, false, false);
                public static bool Emitx86_VMAX(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, true);
                public static bool Emitx86_VMAXi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRawScalar(x, op.MacroDest, op.Fd, op.Fs, NativeVu0IRaw, true);
                public static bool Emitx86_VMAXw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, true);
                public static bool Emitx86_VMAXx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, true);
                public static bool Emitx86_VMAXy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, true);
                public static bool Emitx86_VMAXz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, true);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VMFIR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Ft == 0)
                        return true;

                    // R11 = VF base, R10 = VI base from dispatcher.
                    x.Movsx32FromMem16(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVIOffset + ViOff(op.MacroIs));
                    EmitDestLaneStores(x, op.MacroDest, op.Ft, X64Reg.RAX);
                    return true;
                }
                public static bool Emitx86_VMINI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, false);
                public static bool Emitx86_VMINIi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRawScalar(x, op.MacroDest, op.Fd, op.Fs, NativeVu0IRaw, false);
                public static bool Emitx86_VMINIw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, false);
                public static bool Emitx86_VMINIx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, false);
                public static bool Emitx86_VMINIy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, false);
                public static bool Emitx86_VMINIz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVFCompareRaw(x, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, false);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VMOVE(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    return EmitVFMove(x, op.MacroDest, op.Ft, op.Fs, 0);
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VMR32(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    return EmitVFMove(x, op.MacroDest, op.Ft, op.Fs, 1);
                }
                public static bool Emitx86_VMSUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, true, false);
                public static bool Emitx86_VMSUBA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, true, true);
                public static bool Emitx86_VMSUBAi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, true, true);
                public static bool Emitx86_VMSUBAq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, true, true);
                public static bool Emitx86_VMSUBAw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, true, true);
                public static bool Emitx86_VMSUBAx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, true, true);
                public static bool Emitx86_VMSUBAy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, true, true);
                public static bool Emitx86_VMSUBAz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, true, true);
                public static bool Emitx86_VMSUBi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, true, false);
                public static bool Emitx86_VMSUBq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, true, false);
                public static bool Emitx86_VMSUBw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, true, false);
                public static bool Emitx86_VMSUBx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, true, false);
                public static bool Emitx86_VMSUBy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, true, false);
                public static bool Emitx86_VMSUBz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorMadd(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, true, false);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VMTIR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    int it = op.MacroIt & 0x0F;
                    if (it == 0)
                        return true;

                    // R11 = VF base, R10 = VI base from dispatcher.
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, op.MacroFsf));
                    x.MovMem16FromReg16(X64Reg.RBP, Vu0RegistersVIOffset + ViOff(it), X64Reg.RAX);
                    return true;
                }
                public static bool Emitx86_VMUL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, 2, false);
                public static bool Emitx86_VMULA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, 2, true);
                public static bool Emitx86_VMULAi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, 2, true);
                public static bool Emitx86_VMULAq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, 2, true);
                public static bool Emitx86_VMULAw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, 2, true);
                public static bool Emitx86_VMULAx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, 2, true);
                public static bool Emitx86_VMULAy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, 2, true);
                public static bool Emitx86_VMULAz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, 2, true);
                public static bool Emitx86_VMULi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, 2, false);
                public static bool Emitx86_VMULq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, 2, false);
                public static bool Emitx86_VMULw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, 2, false);
                public static bool Emitx86_VMULx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, 2, false);
                public static bool Emitx86_VMULy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, 2, false);
                public static bool Emitx86_VMULz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, 2, false);
                public static bool Emitx86_VNOP(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => true;
                public static bool Emitx86_VOPMSUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0OuterProduct(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, true);
                public static bool Emitx86_VOPMULA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0OuterProduct(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, false);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VRGET(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Ft == 0)
                        return true;

                    // R11 = VF base, R10 = R base from dispatcher.
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersROffset);
                    if (op.MacroDest == 0xF)
                    {
                        x.MovdXmmFromReg32(0, X64Reg.RAX);
                        x.Pshufd(0, 0, 0);
                        x.MovdquStore(X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Ft, 0), 0);
                        return true;
                    }

                    EmitDestLaneStores(x, op.MacroDest, op.Ft, X64Reg.RAX);
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VRINIT(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, op.MacroFsf));
                    x.And32Imm(X64Reg.RAX, 0x007FFFFF);
                    x.Or32Imm(X64Reg.RAX, 0x3F800000);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersROffset, X64Reg.RAX);
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VRNEXT(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (op.Ft == 0)
                        return true;

                    // Hardware 23-bit LFSR: feedback = mantissa bit22 ^ bit4 into bit 0
                    // (matches the interpreter copies; the old code was a glibc LCG).
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersROffset);
                    x.And32Imm(X64Reg.RAX, 0x007FFFFF);
                    x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
                    x.Shr32Imm(X64Reg.RCX, 22);
                    x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
                    x.Shr32Imm(X64Reg.RDX, 4);
                    x.Xor32RegReg(X64Reg.RCX, X64Reg.RDX);
                    x.And32Imm(X64Reg.RCX, 1);
                    x.Shl32Imm(X64Reg.RAX, 1);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
                    x.And32Imm(X64Reg.RAX, 0x007FFFFF);
                    x.Or32Imm(X64Reg.RAX, 0x3F800000);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersROffset, X64Reg.RAX);

                    EmitDestLaneStores(x, op.MacroDest, op.Ft, X64Reg.RAX);
                    return true;
                }
                public static bool Emitx86_VRSQRT(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVRSQRT(x, op.Fs, op.Ft, op.MacroFsf & 3, op.MacroFtf & 3);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VRXOR(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersVFOffset + VfOff(op.Fs, op.MacroFsf));
                    x.Mov32(X64Reg.RCX, X64Reg.RBP, Vu0RegistersROffset);
                    x.Xor32RegReg(X64Reg.RCX, X64Reg.RAX);
                    x.And32Imm(X64Reg.RCX, 0x007FFFFF);
                    x.Or32Imm(X64Reg.RCX, 0x3F800000);
                    x.MovMem32(X64Reg.RBP, Vu0RegistersROffset, X64Reg.RCX);
                    return true;
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VSQD(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeVu0DataMem == 0 || NativeVu1Registers == 0)
                        return false;
                    return EmitVFDataStore(x, ref op, true, false);
                }
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VSQI(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    if (NativeVu0DataMem == 0 || NativeVu1Registers == 0)
                        return false;
                    return EmitVFDataStore(x, ref op, false, true);
                }
                public static bool Emitx86_VSQRT(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVSQRT(x, op.Ft, op.MacroFtf & 3);
                public static bool Emitx86_VSUB(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, 1, false);
                public static bool Emitx86_VSUBA(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, 0, 1, true);
                public static bool Emitx86_VSUBAi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, 1, true);
                public static bool Emitx86_VSUBAq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, 1, true);
                public static bool Emitx86_VSUBAw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, 1, true);
                public static bool Emitx86_VSUBAx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, 1, true);
                public static bool Emitx86_VSUBAy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, 1, true);
                public static bool Emitx86_VSUBAz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, 1, true);
                public static bool Emitx86_VSUBi(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0I, 1, false);
                public static bool Emitx86_VSUBq(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, -1, NativeVu0Q, 1, false);
                public static bool Emitx86_VSUBw(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 3, 0, 1, false);
                public static bool Emitx86_VSUBx(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 0, 0, 1, false);
                public static bool Emitx86_VSUBy(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 1, 0, 1, false);
                public static bool Emitx86_VSUBz(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => EmitVu0VectorBinary(x, p, op.MacroDest, op.Fd, op.Fs, op.Ft, 2, 0, 1, false);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
                public static bool Emitx86_VWAITQ(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
                {
                    return true;
                }
            }
        }
    }
}
