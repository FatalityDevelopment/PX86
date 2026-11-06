using System;
using System.Collections.Generic;

namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;
    using OpIndexes = global::PX86.RSP.OpIndexes;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    // The vector unit (CPU/RSP/Vector.cs) as packed SSE: a vector register is one XMM
    // register (lane i = word i), the accumulator three 8 x 16-bit slices (RspState
    // AccHigh/AccMid/AccLow), and every lane is computed at once. VCO/VCC/VCE stay the
    // interpreter's bit masks; they become lane masks (and back) in a few instructions.
    // Only XMM0-XMM5 are used (volatile in the Windows x64 ABI; the chain saves none).
    // VMULQ/VMACQ/VRNDP/VRNDN (rare) run lane by lane on the slices.
    public static unsafe partial class JITx86_RSP
    {
        private static readonly int StateAccHigh = StateOffset(nameof(RSP.RspState.AccHigh));
        private static readonly int StateAccMid = StateOffset(nameof(RSP.RspState.AccMid));
        private static readonly int StateAccLow = StateOffset(nameof(RSP.RspState.AccLow));
        private static readonly int StateScratch = StateOffset(nameof(RSP.RspState.VectorScratch));

        // Packed constants, 16 bytes each, addressed through the RBP register set by
        // the native RSP chain once per invocation. The
        // element field has 16 encodings, so at most 16 distinct lane shuffles exist.
        private const int COnes = 0, CZero = 1, CSign = 2, COne = 3, CMulLo = 4, CMulHi = 5, CShuffles = 6;
        private const int MaximumShuffles = 64;
        private static readonly byte* VectorConstants = CreateVectorConstants();
        private static readonly Dictionary<ulong, int> shuffleSlots = new();

        private static byte* CreateVectorConstants()
        {
            ushort* c = (ushort*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc((nuint)((CShuffles + MaximumShuffles) * 16), 16);
            for (int i = 0; i < 8; i++)
            {
                c[COnes * 8 + i] = 0xffff;
                c[CZero * 8 + i] = 0;
                c[CSign * 8 + i] = 0x8000;
                c[COne * 8 + i] = 1;
                // Multiplying the broadcast flag word by these moves lane i's flag bit
                // (bit i, or bit i + 8) to bit 15.
                c[CMulLo * 8 + i] = (ushort)(1 << (15 - i));
                c[CMulHi * 8 + i] = (ushort)(1 << (7 - i));
            }
            return (byte*)c;
        }

        private const byte OpPcmpeqw = 0x75, OpPcmpgtw = 0x65, OpPaddw = 0xFD, OpPxor = 0xEF, OpPmullw = 0xD5;

        private static int TargetLane(ref ICacheEntry op, int lane) => (int)((op.Flags2 >> (lane * 3)) & 7u);

        private static void CMem(X64Emitter x, byte opcode, byte xmm, int constant) => x.Sse66Mem(opcode, xmm, X64Reg.RBP, constant * 16);
        private static void LoadConstant(X64Emitter x, byte xmm, int constant) => x.MovdquLoad(xmm, X64Reg.RBP, constant * 16);
        private static void Not(X64Emitter x, byte xmm) => CMem(x, OpPxor, xmm, COnes);

        // dst = mask ? dst : other (other and mask are kept).
        private static void Select(X64Emitter x, byte dst, byte other, byte mask)
        {
            x.PxorXmm(dst, other);
            x.PandXmm(dst, mask);
            x.PxorXmm(dst, other);
        }

        // All block-cached vector registers are read-only for the *entire* block.
        // No guest store, partial lane update, DMA, or COP2 transfer can stale them.
        // The block builder preloads the selected values once before the first label.
        [ThreadStatic] private static byte[]? readOnlyVectorCache;

        private static void LoadVector(X64Emitter x, byte xmm, int reg)
        {
            byte[]? cached = readOnlyVectorCache;
            byte host = cached == null ? (byte)0 : cached[reg & 31];
            if (host != 0)
                x.MovdquReg(xmm, host);
            else
                x.MovdquLoad(xmm, X64Reg.R14, VectorLane(reg, 0));
        }
        private static void StoreVector(X64Emitter x, int reg, byte xmm) => x.MovdquStore(X64Reg.R14, VectorLane(reg, 0), xmm);
        private static int AccSlice(int slice) => slice == 2 ? StateAccHigh : slice == 1 ? StateAccMid : StateAccLow;
        private static void LoadAcc(X64Emitter x, byte xmm, int slice) => x.MovdquLoad(xmm, X64Reg.R14, AccSlice(slice));
        private static void StoreAcc(X64Emitter x, int slice, byte xmm) => x.MovdquStore(X64Reg.R14, AccSlice(slice), xmm);
        private static void Scratch(X64Emitter x, int slot, byte xmm) => x.MovdquStore(X64Reg.R14, StateScratch + slot * 16, xmm);
        private static void Unscratch(X64Emitter x, byte xmm, int slot) => x.MovdquLoad(xmm, X64Reg.R14, StateScratch + slot * 16);

        // The vector register's lanes reordered (lane i takes lanes(i)); RBP holds constants.
        // Uses XMM5 for the shuffle mask.
        private static void LoadShuffled(X64Emitter x, byte xmm, int reg, Func<int, int> lanes)
        {
            LoadVector(x, xmm, reg);
            ulong low = 0, high = 0;
            bool identity = true;
            for (int i = 0; i < 8; i++)
            {
                int t = lanes(i);
                identity &= t == i;
                ulong pair = (ulong)(t * 2) | ((ulong)(t * 2 + 1) << 8);
                if (i < 4) low |= pair << (i * 16);
                else high |= pair << ((i - 4) * 16);
            }
            if (identity)
                return;
            // Lane numbers are 3 bits: the 24-bit key names the shuffle exactly.
            ulong key = 0;
            for (int i = 0; i < 8; i++)
                key |= (ulong)lanes(i) << (i * 3);
            int slot;
            if (shuffleSlots.ContainsKey(key))
                slot = shuffleSlots[key];
            else
            {
                slot = CShuffles + shuffleSlots.Count;
                ((ulong*)(VectorConstants + slot * 16))[0] = low;
                ((ulong*)(VectorConstants + slot * 16))[1] = high;
                shuffleSlots[key] = slot;
            }
            LoadConstant(x, 5, slot);
            x.Pshufb(xmm, 5);
        }

        // XMM0 = VS, XMM1 = VT with its element selection; RBP holds constants.
        private static void LoadOperands(X64Emitter x, ref ICacheEntry op)
        {
            ICacheEntry copy = op;
            LoadShuffled(x, 1, op.Vt, i => TargetLane(ref copy, i));
            LoadVector(x, 0, op.Vs);
        }

        // A lane mask (0xffff where set) of a flag register's low (bit i) or high (bit i + 8) bits.
        private static void FlagMask(X64Emitter x, byte xmm, int stateOffset, bool word, bool high)
        {
            if (word) x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R14, stateOffset);
            else x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, stateOffset);
            x.MovdXmmFromReg32(xmm, X64Reg.RAX);
            x.Pshuflw(xmm, xmm, 0);
            x.Pshufd(xmm, xmm, 0);
            CMem(x, OpPmullw, xmm, high ? CMulHi : CMulLo);
            x.PsrawImm(xmm, 15);
        }

        // Lane masks to flag bits: low lanes -> bits 0-7, high -> bits 8-15. Destroys low.
        private static void StoreFlags(X64Emitter x, int stateOffset, byte low, byte high)
        {
            x.Packsswb(low, high);
            x.Pmovmskb(X64Reg.RAX, low);
            x.MovMem16FromReg16(X64Reg.R14, stateOffset, X64Reg.RAX);
        }

        // Lane mask to an 8-bit flag register (VCE). Destroys mask.
        private static void StoreFlags8(X64Emitter x, int stateOffset, byte mask)
        {
            x.Packsswb(mask, mask);
            x.Pmovmskb(X64Reg.RAX, mask);
            x.MovMem8FromReg8(X64Reg.R14, stateOffset, X64Reg.RAX);
        }

        private static void StoreResult(X64Emitter x, ref ICacheEntry op, byte xmm)
        {
            StoreAcc(x, 0, xmm);
            StoreVector(x, op.Vd, xmm);
        }

        private static void Set(X86InstructionSet s, int index, Action<X64Emitter, ICacheEntry> body) =>
            s.Set(index, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => body(x, op));

        private static void Set(X86InstructionSet s, int index, Action<X64Emitter, X64RegPlan, ICacheEntry> body) =>
            s.Set(index, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => body(x, p, op));

        private static void RegisterVector(X86InstructionSet s)
        {
            Set(s, OpIndexes.ASM_VNOP, (x, op) => { });

            // Logical: result = op(a, b); ACC low = VD = result.
            int[] logical = { OpIndexes.ASM_VAND, OpIndexes.ASM_VNAND, OpIndexes.ASM_VOR, OpIndexes.ASM_VNOR, OpIndexes.ASM_VXOR, OpIndexes.ASM_VNXOR };
            for (int k = 0; k < logical.Length; k++)
            {
                int kind = k;
                Set(s, logical[k], (x, op) =>
                {
                    LoadOperands(x, ref op);
                    if (kind < 2) x.PandXmm(0, 1);
                    else if (kind < 4) x.PorXmm(0, 1);
                    else x.PxorXmm(0, 1);
                    if ((kind & 1) != 0) Not(x, 0);
                    StoreResult(x, ref op, 0);
                });
            }

            // VADD: ACC low = a + b + carry (wrapping); VD = the clamped sum; VCO = 0.
            // The clamp adds the carry to the smaller operand first, so a saturated
            // intermediate cannot lose it.
            Set(s, OpIndexes.ASM_VADD, (x, op) =>
            {
                LoadOperands(x, ref op);
                FlagMask(x, 2, StateVco, true, false);
                x.MovdquReg(3, 0);
                x.Paddw(3, 1);
                x.Psubw(3, 2);
                StoreAcc(x, 0, 3);
                x.MovdquReg(4, 0);
                x.Pminsw(4, 1);
                x.Pmaxsw(0, 1);
                x.Psubsw(4, 2);
                x.Paddsw(4, 0);
                StoreVector(x, op.Vd, 4);
                x.MovMem16Imm16(X64Reg.R14, StateVco, 0);
            });

            // VSUB: ACC low = a - b - carry; VD = the clamped difference; VCO = 0. b + carry
            // overflows only at b = 0x7fff with a carry: subtract the saturated sum, then the
            // one it lost.
            Set(s, OpIndexes.ASM_VSUB, (x, op) =>
            {
                LoadOperands(x, ref op);
                FlagMask(x, 2, StateVco, true, false);
                x.MovdquReg(3, 1);
                x.Psubw(3, 2);              // b + carry, wrapping
                x.MovdquReg(4, 1);
                x.Psubsw(4, 2);             // b + carry, saturated
                x.MovdquReg(5, 0);
                x.Psubw(5, 3);
                StoreAcc(x, 0, 5);
                x.MovdquReg(5, 4);
                x.Pcmpgtw(5, 3);            // lost to saturation
                x.Psubsw(0, 4);
                x.Paddsw(0, 5);
                StoreVector(x, op.Vd, 0);
                x.MovMem16Imm16(X64Reg.R14, StateVco, 0);
            });

            // VADDC: unsigned sum; VCO bit i = carry out (high byte 0).
            Set(s, OpIndexes.ASM_VADDC, (x, op) =>
            {
                LoadOperands(x, ref op);
                x.MovdquReg(2, 0);
                x.Paddw(2, 1);
                x.MovdquReg(3, 0);
                x.Paddusw(3, 1);
                x.Pcmpeqw(3, 2);
                Not(x, 3);                  // carry: the saturated sum differs
                StoreResult(x, ref op, 2);
                x.PxorXmm(4, 4);
                StoreFlags(x, StateVco, 3, 4);
            });

            // VSUBC: a - b (unsigned); VCO bit i = borrow, bit i + 8 = not equal.
            Set(s, OpIndexes.ASM_VSUBC, (x, op) =>
            {
                LoadOperands(x, ref op);
                x.MovdquReg(2, 0);
                x.Psubw(2, 1);
                StoreResult(x, ref op, 2);
                x.MovdquReg(3, 1);
                x.Psubusw(3, 0);
                CMem(x, OpPcmpeqw, 3, CZero);
                Not(x, 3);                  // borrow: b > a
                x.MovdquReg(4, 0);
                x.Pcmpeqw(4, 1);
                Not(x, 4);                  // not equal
                StoreFlags(x, StateVco, 3, 4);
            });

            // VABS: a == 0 ? 0 : a < 0 ? -b : b; ACC low wraps (-0x8000 = 0x8000), VD clamps
            // it to 0x7fff.
            Set(s, OpIndexes.ASM_VABS, (x, op) =>
            {
                LoadOperands(x, ref op);
                x.MovdquReg(2, 1);
                x.Psignw(2, 0);
                StoreAcc(x, 0, 2);
                LoadConstant(x, 3, CSign);
                x.Pcmpeqw(3, 1);            // b == 0x8000
                x.PxorXmm(4, 4);
                x.Pcmpgtw(4, 0);            // a < 0
                x.PandXmm(3, 4);
                x.PxorXmm(2, 3);            // 0x8000 -> 0x7fff there
                StoreVector(x, op.Vd, 2);
            });

            RegisterSelect(s);
            RegisterClip(s);
            RegisterMultiply(s);
            RegisterSingleLane(s);

            // VSAR: VD = the accumulator's high (8), middle (9) or low (10) slice.
            Set(s, OpIndexes.ASM_VSAR, (x, op) =>
            {
                if (op.Element >= 8 && op.Element <= 10)
                    LoadAcc(x, 0, 10 - op.Element);
                else
                    x.PxorXmm(0, 0);
                StoreVector(x, op.Vd, 0);
            });
        }

        private static void RegisterSelect(X86InstructionSet s)
        {
            // VLT: a < b, or equal with VCO's carry and not-equal bits both set.
            Set(s, OpIndexes.ASM_VLT, (x, op) =>
            {
                LoadOperands(x, ref op);
                FlagMask(x, 2, StateVco, true, false);
                FlagMask(x, 3, StateVco, true, true);
                x.PandXmm(2, 3);
                x.MovdquReg(4, 0);
                x.Pcmpeqw(4, 1);
                x.PandXmm(4, 2);
                x.MovdquReg(5, 1);
                x.Pcmpgtw(5, 0);
                x.PorXmm(5, 4);             // select a
                SelectStore(x, ref op, 5);
            });

            // VEQ: equal and VCO's not-equal bit clear; the result is always b.
            Set(s, OpIndexes.ASM_VEQ, (x, op) =>
            {
                LoadOperands(x, ref op);
                FlagMask(x, 3, StateVco, true, true);
                x.MovdquReg(4, 0);
                x.Pcmpeqw(4, 1);
                x.PandnXmm(3, 4);           // eq & ~ne
                StoreResult(x, ref op, 1);
                x.PxorXmm(4, 4);
                StoreFlags(x, StateVcc, 3, 4);
                x.MovMem16Imm16(X64Reg.R14, StateVco, 0);
            });

            // VNE: not equal, or VCO's not-equal bit set.
            Set(s, OpIndexes.ASM_VNE, (x, op) =>
            {
                LoadOperands(x, ref op);
                FlagMask(x, 3, StateVco, true, true);
                x.MovdquReg(5, 0);
                x.Pcmpeqw(5, 1);
                Not(x, 5);
                x.PorXmm(5, 3);
                SelectStore(x, ref op, 5);
            });

            // VGE: a > b, or equal unless VCO's carry and not-equal bits are both set.
            Set(s, OpIndexes.ASM_VGE, (x, op) =>
            {
                LoadOperands(x, ref op);
                FlagMask(x, 2, StateVco, true, false);
                FlagMask(x, 3, StateVco, true, true);
                x.PandXmm(2, 3);
                x.MovdquReg(4, 0);
                x.Pcmpeqw(4, 1);
                x.PandnXmm(2, 4);           // eq & ~both
                x.MovdquReg(5, 0);
                x.Pcmpgtw(5, 1);
                x.PorXmm(5, 2);
                SelectStore(x, ref op, 5);
            });

            // VMRG: VCC's low bit selects a; VCO = 0, VCC kept.
            Set(s, OpIndexes.ASM_VMRG, (x, op) =>
            {
                LoadOperands(x, ref op);
                FlagMask(x, 2, StateVcc, true, false);
                Select(x, 0, 1, 2);
                StoreResult(x, ref op, 0);
                x.MovMem16Imm16(X64Reg.R14, StateVco, 0);
            });
        }

        // Result = mask ? a : b; VCC = the mask (low bits); VCO = 0.
        private static void SelectStore(X64Emitter x, ref ICacheEntry op, byte mask)
        {
            Select(x, 0, 1, mask);
            StoreResult(x, ref op, 0);
            x.PxorXmm(4, 4);
            StoreFlags(x, StateVcc, mask, 4);
            x.MovMem16Imm16(X64Reg.R14, StateVco, 0);
        }

        private static void RegisterClip(X86InstructionSet s)
        {
            // VCH. Opposite signs (sg): value = a + b; VCO carry = 1, not-equal = value not
            // 0/-1; VCC low = value <= 0, high = b < 0; VCE = value == -1. Same signs: value =
            // a - b; VCO not-equal = value != 0; VCC high = value >= 0, low = b < 0. Neither
            // sum overflows (opposite signs) nor difference (same signs). Clip (VCC low for
            // sg, high otherwise) selects -b (sg) or b; else a.
            Set(s, OpIndexes.ASM_VCH, (x, op) =>
            {
                LoadOperands(x, ref op);
                x.MovdquReg(2, 0);
                x.PxorXmm(2, 1);
                x.PsrawImm(2, 15);          // sg
                x.MovdquReg(3, 0);
                x.Paddw(3, 1);              // sum
                x.MovdquReg(4, 0);
                x.Psubw(4, 1);              // difference
                x.MovdquReg(5, 2);
                x.Packsswb(5, 5);
                x.Pmovmskb(X64Reg.R8, 5);
                x.And32Imm(X64Reg.R8, 0xff); // VCO carry bits
                x.MovdquReg(5, 3);
                CMem(x, OpPcmpeqw, 5, COnes);
                x.PandXmm(5, 2);
                StoreFlags8(x, StateVce, 5);
                x.MovdquReg(5, 3);
                CMem(x, OpPcmpgtw, 5, CZero);
                Not(x, 5);                  // sum <= 0
                x.MovdquReg(0, 1);
                x.PsrawImm(0, 15);          // b < 0
                Select(x, 5, 0, 2);         // VCC low
                Scratch(x, 0, 5);
                x.MovdquReg(5, 4);
                x.PsrawImm(5, 15);
                Not(x, 5);                  // difference >= 0
                x.PxorXmm(0, 5);
                x.PandXmm(0, 2);
                x.PxorXmm(0, 5);            // VCC high = sg ? b < 0 : difference >= 0
                x.MovdquReg(5, 3);
                CMem(x, OpPaddw, 5, COne);
                x.PsrlwImm(5, 1);
                CMem(x, OpPcmpeqw, 5, CZero); // sum is 0 or -1
                x.MovdquReg(3, 4);
                CMem(x, OpPcmpeqw, 3, CZero); // difference is 0
                Select(x, 5, 3, 2);
                Not(x, 5);                  // VCO not-equal
                x.Packsswb(5, 5);
                x.Pmovmskb(X64Reg.RCX, 5);
                x.And32Imm(X64Reg.RCX, 0xff);
                x.Shl32Imm(X64Reg.RCX, 8);
                x.Or32RegReg(X64Reg.R8, X64Reg.RCX);
                x.MovMem16FromReg16(X64Reg.R14, StateVco, X64Reg.R8);
                Unscratch(x, 5, 0);
                x.MovdquReg(3, 5);
                Select(x, 5, 0, 2);         // clip
                StoreFlags(x, StateVcc, 3, 0);
                x.PxorXmm(3, 3);
                x.Psubw(3, 1);              // -b
                Select(x, 3, 1, 2);
                LoadVector(x, 0, op.Vs);
                Select(x, 3, 0, 5);
                StoreResult(x, ref op, 3);
            });

            // VCL, from the previous VCH: negative = VCO carry, equal-high = VCO not-equal clear.
            // With equal-high, a negative lane sets VCC low = VCE ? a <= -b : a == -b (unsigned),
            // a non-negative lane VCC high = a >= b (unsigned). Clip as VCH; VCO = VCE = 0.
            Set(s, OpIndexes.ASM_VCL, (x, op) =>
            {
                FlagMask(x, 2, StateVco, true, false);       // negative
                FlagMask(x, 3, StateVco, true, true);
                Not(x, 3);                                   // equal-high
                x.MovdquReg(4, 3);
                x.PandXmm(4, 2);
                Scratch(x, 0, 4);                            // updates VCC low
                x.MovdquReg(4, 2);
                x.PandnXmm(4, 3);
                Scratch(x, 1, 4);                            // updates VCC high
                Scratch(x, 2, 2);
                ICacheEntry copy = op;
                LoadShuffled(x, 1, op.Vt, i => TargetLane(ref copy, i));
                LoadVector(x, 0, op.Vs);
                x.PxorXmm(3, 3);
                x.Psubw(3, 1);                               // -b
                Scratch(x, 3, 3);
                x.MovdquReg(4, 0);
                x.Psubusw(4, 3);
                CMem(x, OpPcmpeqw, 4, CZero);                // a <= -b
                x.MovdquReg(5, 0);
                x.Pcmpeqw(5, 3);                             // a == -b
                FlagMask(x, 2, StateVce, false, false);
                Select(x, 4, 5, 2);
                FlagMask(x, 5, StateVcc, true, false);
                Unscratch(x, 2, 0);
                Select(x, 4, 5, 2);                          // VCC low
                x.MovdquReg(5, 1);
                x.Psubusw(5, 0);
                CMem(x, OpPcmpeqw, 5, CZero);                // a >= b
                FlagMask(x, 2, StateVcc, true, true);
                Unscratch(x, 3, 1);
                Select(x, 5, 2, 3);                          // VCC high
                x.MovdquReg(2, 4);
                StoreFlags(x, StateVcc, 2, 5);
                Unscratch(x, 2, 2);
                Select(x, 4, 5, 2);                          // clip
                Unscratch(x, 3, 3);
                Select(x, 3, 1, 2);                          // negative ? -b : b
                Select(x, 3, 0, 4);
                StoreResult(x, ref op, 3);
                x.MovMem16Imm16(X64Reg.R14, StateVco, 0);
                x.MovMem8Imm8(X64Reg.R14, StateVce, 0);
            });

            // VCR (one's complement clip). Opposite signs: low = a + b <= 0, high = b < 0,
            // result = low ? ~b : a. Same signs: low = b < 0, high = a - b >= 0, result =
            // high ? b : a. VCO = VCE = 0.
            Set(s, OpIndexes.ASM_VCR, (x, op) =>
            {
                LoadOperands(x, ref op);
                x.MovdquReg(2, 0);
                x.PxorXmm(2, 1);
                x.PsrawImm(2, 15);          // sg
                x.MovdquReg(3, 0);
                x.Paddw(3, 1);
                CMem(x, OpPcmpgtw, 3, CZero);
                Not(x, 3);                  // sum <= 0
                x.MovdquReg(5, 1);
                x.PsrawImm(5, 15);          // b < 0
                Select(x, 3, 5, 2);         // low
                x.MovdquReg(4, 0);
                x.Psubw(4, 1);
                x.PsrawImm(4, 15);
                Not(x, 4);                  // difference >= 0
                x.PxorXmm(5, 4);
                x.PandXmm(5, 2);
                x.PxorXmm(5, 4);            // high
                x.MovdquReg(4, 3);
                StoreFlags(x, StateVcc, 4, 5);
                x.MovdquReg(4, 1);
                Not(x, 4);
                Select(x, 4, 0, 3);         // low ? ~b : a
                x.MovdquReg(3, 1);
                Select(x, 3, 0, 5);         // high ? b : a
                Select(x, 4, 3, 2);
                StoreResult(x, ref op, 4);
                x.MovMem16Imm16(X64Reg.R14, StateVco, 0);
                x.MovMem8Imm8(X64Reg.R14, StateVce, 0);
            });
        }

        // ---- multiplies

        // XMM2 = the low 16 bits, XMM3 = the high 16 bits of the 32-bit products of
        // XMM0 (a) and XMM1 (b), each operand signed or unsigned.
        private static void Products(X64Emitter x, bool aSigned, bool bSigned)
        {
            x.MovdquReg(2, 0);
            x.Pmullw(2, 1);
            x.MovdquReg(3, 0);
            x.Pmulhw(3, 1);
            // An unsigned operand with bit 15 set is the signed one plus 0x10000: add the
            // other operand to the high half.
            if (!bSigned)
            {
                x.MovdquReg(4, 1);
                x.PsrawImm(4, 15);
                x.PandXmm(4, 0);
                x.Paddw(3, 4);
            }
            if (!aSigned)
            {
                x.MovdquReg(4, 0);
                x.PsrawImm(4, 15);
                x.PandXmm(4, 1);
                x.Paddw(3, 4);
            }
        }

        // From signed products (XMM2 low, XMM3 high): XMM2/3/4 = the 48-bit product * 2.
        private static void Double(X64Emitter x)
        {
            x.MovdquReg(4, 3);
            x.PsrawImm(4, 15);              // bits 47-32: the sign
            x.MovdquReg(5, 2);
            x.PsrlwImm(5, 15);
            x.PsllwImm(2, 1);
            x.PsllwImm(3, 1);
            x.PorXmm(3, 5);
        }

        // ACC += XMM2 (bits 15-0), XMM3 (31-16), XMM4 (47-32), carrying between slices.
        // Leaves XMM0 = ACC bits 31-16, XMM1 = bits 47-32.
        private static void AccumulateProduct(X64Emitter x)
        {
            LoadAcc(x, 5, 0);
            x.MovdquReg(0, 5);
            x.Paddw(0, 2);
            x.MovdquReg(1, 5);
            x.PandXmm(1, 2);
            x.PorXmm(5, 2);
            x.MovdquReg(2, 0);
            x.PandnXmm(2, 5);
            x.PorXmm(2, 1);
            x.PsrawImm(2, 15);              // carry out of bits 15-0
            StoreAcc(x, 0, 0);
            LoadAcc(x, 5, 1);
            x.MovdquReg(0, 5);
            x.Paddw(0, 3);
            x.MovdquReg(1, 5);
            x.PandXmm(1, 3);
            x.PorXmm(5, 3);
            x.MovdquReg(3, 0);
            x.PandnXmm(3, 5);
            x.PorXmm(3, 1);
            x.PsrawImm(3, 15);              // carry out of the middle sum
            x.Pcmpeqw(5, 5);
            x.Pcmpeqw(5, 0);
            x.PandXmm(5, 2);                // and out of adding the low carry
            x.Psubw(0, 2);
            StoreAcc(x, 1, 0);
            LoadAcc(x, 1, 2);
            x.Paddw(1, 4);
            x.Psubw(1, 3);
            x.Psubw(1, 5);
            StoreAcc(x, 2, 1);
        }

        // VD = clamp(ACC >> 16) from XMM0 (bits 31-16) and XMM1 (47-32): signed or unsigned.
        private static void ClampHigh(X64Emitter x, ref ICacheEntry op, bool unsigned)
        {
            x.MovdquReg(2, 0);
            x.Punpcklwd(2, 1);
            x.MovdquReg(3, 0);
            x.Punpckhwd(3, 1);
            if (unsigned) x.Packusdw(2, 3);
            else x.Packssdw(2, 3);
            StoreVector(x, op.Vd, 2);
        }

        // VD = ACC >> 16 above 0x7fff: 0xffff; below -0x8000: 0; else ACC bits 15-0.
        private static void ClampLow(X64Emitter x, ref ICacheEntry op)
        {
            LoadAcc(x, 2, 0);
            x.MovdquReg(3, 0);
            x.PsrawImm(3, 15);
            x.Pcmpeqw(3, 1);                // ACC >> 16 fits 16 bits
            x.MovdquReg(4, 1);
            x.PsrawImm(4, 15);
            Not(x, 4);                      // ACC >= 0
            Select(x, 2, 4, 3);
            StoreVector(x, op.Vd, 2);
        }

        private static void RegisterMultiply(X86InstructionSet s)
        {
            // VMULF/VMULU: ACC = a * b * 2 + 0x8000; VD = clamp(ACC >> 16).
            foreach (bool unsigned in new[] { false, true })
            {
                bool u = unsigned;
                Set(s, u ? OpIndexes.ASM_VMULU : OpIndexes.ASM_VMULF, (x, op) =>
                {
                    LoadOperands(x, ref op);
                    Products(x, true, true);
                    Double(x);
                    x.MovdquReg(5, 2);
                    x.PsrawImm(5, 15);      // + 0x8000 carries out of bits 15-0
                    LoadConstant(x, 0, CSign);
                    x.PxorXmm(0, 2);
                    StoreAcc(x, 0, 0);
                    x.Pcmpeqw(1, 1);
                    x.Pcmpeqw(1, 3);
                    x.PandXmm(1, 5);        // and out of bits 31-16
                    x.Psubw(3, 5);
                    StoreAcc(x, 1, 3);
                    x.Psubw(4, 1);
                    StoreAcc(x, 2, 4);
                    x.MovdquReg(0, 3);
                    x.MovdquReg(1, 4);
                    ClampHigh(x, ref op, u);
                });
            }

            // VMACF/VMACU: ACC += a * b * 2; VD = clamp(ACC >> 16).
            foreach (bool unsigned in new[] { false, true })
            {
                bool u = unsigned;
                Set(s, u ? OpIndexes.ASM_VMACU : OpIndexes.ASM_VMACF, (x, op) =>
                {
                    LoadOperands(x, ref op);
                    Products(x, true, true);
                    Double(x);
                    AccumulateProduct(x);
                    ClampHigh(x, ref op, u);
                });
            }

            // VMUDL: ACC = (a * b) >> 16, unsigned; VD = ACC bits 15-0.
            Set(s, OpIndexes.ASM_VMUDL, (x, op) =>
            {
                LoadOperands(x, ref op);
                x.Pmulhuw(0, 1);
                StoreResult(x, ref op, 0);
                x.PxorXmm(1, 1);
                StoreAcc(x, 1, 1);
                StoreAcc(x, 2, 1);
            });

            // VMUDM (signed a, unsigned b): ACC = a * b; VD = ACC bits 31-16.
            // VMUDN (unsigned a, signed b): ACC = a * b; VD = ACC bits 15-0.
            foreach (bool middle in new[] { true, false })
            {
                bool m = middle;
                Set(s, m ? OpIndexes.ASM_VMUDM : OpIndexes.ASM_VMUDN, (x, op) =>
                {
                    LoadOperands(x, ref op);
                    Products(x, m, !m);
                    x.MovdquReg(4, 3);
                    x.PsrawImm(4, 15);
                    StoreAcc(x, 0, 2);
                    StoreAcc(x, 1, 3);
                    StoreAcc(x, 2, 4);
                    StoreVector(x, op.Vd, m ? (byte)3 : (byte)2);
                });
            }

            // VMUDH: ACC = (a * b) << 16; VD = clamp(ACC >> 16).
            Set(s, OpIndexes.ASM_VMUDH, (x, op) =>
            {
                LoadOperands(x, ref op);
                Products(x, true, true);
                x.PxorXmm(4, 4);
                StoreAcc(x, 0, 4);
                StoreAcc(x, 1, 2);
                StoreAcc(x, 2, 3);
                x.MovdquReg(0, 2);
                x.MovdquReg(1, 3);
                ClampHigh(x, ref op, false);
            });

            // VMADL: ACC += (a * b) >> 16 (unsigned); VD = the low clamp.
            Set(s, OpIndexes.ASM_VMADL, (x, op) =>
            {
                LoadOperands(x, ref op);
                x.MovdquReg(2, 0);
                x.Pmulhuw(2, 1);
                x.PxorXmm(3, 3);
                x.PxorXmm(4, 4);
                AccumulateProduct(x);
                ClampLow(x, ref op);
            });

            // VMADM (signed a, unsigned b): ACC += a * b; VD = clamp(ACC >> 16).
            // VMADN (unsigned a, signed b): ACC += a * b; VD = the low clamp.
            foreach (bool middle in new[] { true, false })
            {
                bool m = middle;
                Set(s, m ? OpIndexes.ASM_VMADM : OpIndexes.ASM_VMADN, (x, op) =>
                {
                    LoadOperands(x, ref op);
                    Products(x, m, !m);
                    x.MovdquReg(4, 3);
                    x.PsrawImm(4, 15);
                    AccumulateProduct(x);
                    if (m) ClampHigh(x, ref op, false);
                    else ClampLow(x, ref op);
                });
            }

            // VMADH: ACC += (a * b) << 16; VD = clamp(ACC >> 16).
            Set(s, OpIndexes.ASM_VMADH, (x, op) =>
            {
                LoadOperands(x, ref op);
                Products(x, true, true);
                x.MovdquReg(4, 3);
                x.MovdquReg(3, 2);
                x.PxorXmm(2, 2);
                AccumulateProduct(x);
                ClampHigh(x, ref op, false);
            });

            // VMULQ: value = a * b (+31 if negative); ACC = value << 16; VD = clamp(value >> 1) & ~15.
            Set(s, OpIndexes.ASM_VMULQ, (x, op) =>
            {
                bool snap = SnapshotVt(x, ref op);
                for (int i = 0; i < 8; i++)
                {
                    LoadA(x, ref op, i, X64Reg.RAX, true);
                    LoadB(x, ref op, snap, i, X64Reg.RCX, true);
                    x.Imul64RegReg(X64Reg.RAX, X64Reg.RCX);
                    x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
                    int notNegative = x.JnsRel32Placeholder();
                    x.Add64Imm(X64Reg.RAX, 31);
                    x.PatchRel32(notNegative, x.Position);
                    x.MovReg64Reg64(X64Reg.R8, X64Reg.RAX);
                    x.Shl64Imm(X64Reg.R8, 16);
                    StoreAcc48(x, i, X64Reg.R8, X64Reg.RDX);
                    x.Sar64Imm(X64Reg.RAX, 1);
                    Clamp64(x, X64Reg.RAX, short.MinValue, short.MaxValue, X64Reg.RDX);
                    x.And32Imm(X64Reg.RAX, ~15);
                    StoreVd(x, ref op, i, X64Reg.RAX);
                }
            });

            // VMACQ: the accumulator alone.
            Set(s, OpIndexes.ASM_VMACQ, (x, op) =>
            {
                for (int i = 0; i < 8; i++)
                {
                    LoadAcc48(x, i, X64Reg.RAX, X64Reg.RDX);
                    x.Test32Imm(X64Reg.RAX, 0x200000);
                    int skip = x.JnzRel32Placeholder();
                    x.MovReg64Reg64(X64Reg.RDX, X64Reg.RAX);
                    x.Sar64Imm(X64Reg.RDX, 21);
                    int skip2 = x.JzRel32Placeholder();
                    x.MovReg64Imm64(X64Reg.RDX, -0x200000L);
                    x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
                    int add = x.JnsRel32Placeholder();
                    x.MovReg64Imm64(X64Reg.RDX, 0x200000L);
                    x.PatchRel32(add, x.Position);
                    x.Add64RegReg(X64Reg.RAX, X64Reg.RDX);
                    x.PatchRel32(skip, x.Position);
                    x.PatchRel32(skip2, x.Position);
                    StoreAcc48(x, i, X64Reg.RAX, X64Reg.RDX);
                    x.Sar64Imm(X64Reg.RAX, 17);
                    Clamp64(x, X64Reg.RAX, short.MinValue, short.MaxValue, X64Reg.RDX);
                    x.And32Imm(X64Reg.RAX, ~15);
                    StoreVd(x, ref op, i, X64Reg.RAX);
                }
            });

            // VRNDP/VRNDN: ACC += (short)b << (16 * (element & 1)) when ACC >= 0 / < 0.
            foreach (bool positive in new[] { true, false })
            {
                bool pos = positive;
                Set(s, pos ? OpIndexes.ASM_VRNDP : OpIndexes.ASM_VRNDN, (x, op) =>
                {
                    bool snap = SnapshotVt(x, ref op);
                    for (int i = 0; i < 8; i++)
                    {
                        LoadAcc48(x, i, X64Reg.RAX, X64Reg.RDX);
                        x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
                        int skip = pos ? x.JlRel32Placeholder() : x.JnsRel32Placeholder();
                        LoadB(x, ref op, snap, i, X64Reg.RCX, true);
                        if ((op.Element & 1) != 0) x.Shl64Imm(X64Reg.RCX, 16);
                        x.Add64RegReg(X64Reg.RAX, X64Reg.RCX);
                        x.PatchRel32(skip, x.Position);
                        StoreAcc48(x, i, X64Reg.RAX, X64Reg.RDX);
                        Sext48(x, X64Reg.RAX);
                        x.Sar64Imm(X64Reg.RAX, 16);
                        Clamp64(x, X64Reg.RAX, short.MinValue, short.MaxValue, X64Reg.RDX);
                        StoreVd(x, ref op, i, X64Reg.RAX);
                    }
                });
            }
        }

        // ---- lane-by-lane helpers (the rare ops above)

        // VT's lanes: VT itself, or its snapshot when VD overwrites it.
        private static bool SnapshotVt(X64Emitter x, ref ICacheEntry op)
        {
            if (op.Vd != op.Vt) return false;
            x.MovdquLoad(0, X64Reg.R14, VectorLane(op.Vt, 0));
            x.MovdquStore(X64Reg.RSP, ChainSnapshotRsp, 0);
            return true;
        }

        private static void LoadB(X64Emitter x, ref ICacheEntry op, bool snapshot, int lane, X64Reg dst, bool signed)
        {
            int t = TargetLane(ref op, lane);
            X64Reg baseReg = snapshot ? X64Reg.RSP : X64Reg.R14;
            int disp = snapshot ? ChainSnapshotRsp + t * 2 : VectorLane(op.Vt, t);
            if (signed) x.Movsx64FromMem16(dst, baseReg, disp);
            else x.Movzx32FromMem16(dst, baseReg, disp);
        }

        private static void LoadA(X64Emitter x, ref ICacheEntry op, int lane, X64Reg dst, bool signed)
        {
            if (signed) x.Movsx64FromMem16(dst, X64Reg.R14, VectorLane(op.Vs, lane));
            else x.Movzx32FromMem16(dst, X64Reg.R14, VectorLane(op.Vs, lane));
        }

        private static void StoreVd(X64Emitter x, ref ICacheEntry op, int lane, X64Reg src) =>
            x.MovMem16FromReg16(X64Reg.R14, VectorLane(op.Vd, lane), src);

        // reg = the lane's accumulator as a sign-extended 48-bit value.
        private static void LoadAcc48(X64Emitter x, int lane, X64Reg reg, X64Reg scratch)
        {
            x.Movsx64FromMem16(reg, X64Reg.R14, StateAccHigh + lane * 2);
            x.Shl64Imm(reg, 32);
            x.Movzx32FromMem16(scratch, X64Reg.R14, StateAccMid + lane * 2);
            x.Shl64Imm(scratch, 16);
            x.Or64RegReg(reg, scratch);
            x.Movzx32FromMem16(scratch, X64Reg.R14, StateAccLow + lane * 2);
            x.Or64RegReg(reg, scratch);
        }

        // The lane's accumulator = reg's low 48 bits (reg kept).
        private static void StoreAcc48(X64Emitter x, int lane, X64Reg reg, X64Reg scratch)
        {
            x.MovMem16FromReg16(X64Reg.R14, StateAccLow + lane * 2, reg);
            x.MovReg64Reg64(scratch, reg);
            x.Shr64Imm(scratch, 16);
            x.MovMem16FromReg16(X64Reg.R14, StateAccMid + lane * 2, scratch);
            x.Shr64Imm(scratch, 16);
            x.MovMem16FromReg16(X64Reg.R14, StateAccHigh + lane * 2, scratch);
        }

        // reg (64-bit) clamped to [low, high]. Clobbers scratch.
        private static void Clamp64(X64Emitter x, X64Reg reg, long low, long high, X64Reg scratch)
        {
            x.MovReg64Imm64(scratch, high);
            x.Cmp64RegReg(reg, scratch);
            x.Cmovg64RegReg(reg, scratch);
            x.MovReg64Imm64(scratch, low);
            x.Cmp64RegReg(reg, scratch);
            x.Cmovl64RegReg(reg, scratch);
        }

        // (x << 16) >> 16: the accumulator's 48-bit sign extension.
        private static void Sext48(X64Emitter x, X64Reg reg)
        {
            x.Shl64Imm(reg, 16);
            x.Sar64Imm(reg, 16);
        }

        // The element's source lane for the single-lane ops (VMOV, VRCP family).
        private static int ElementLane(int element, int lane) =>
            element < 2 ? lane :
            element < 4 ? (lane & 6) | (element & 1) :
            element < 8 ? (lane & 4) | (element & 3) : element & 7;

        private static void RegisterSingleLane(X86InstructionSet s)
        {
            // VMOV: ACC low = VT by element; VD lane = VT's selected lane.
            Set(s, OpIndexes.ASM_VMOV, (x, op) =>
            {
                int lane = op.Vs & 7;
                int element = op.Element;
                x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R14, VectorLane(op.Vt, ElementLane(element, lane)));
                LoadShuffled(x, 0, op.Vt, i => ElementLane(element, i));
                StoreAcc(x, 0, 0);
                x.MovMem16FromReg16(X64Reg.R14, VectorLane(op.Vd, lane), X64Reg.RAX);
            });

            // kind: 0 VRCP, 1 VRCPL, 2 VRSQ, 3 VRSQL.
            int[] low = { OpIndexes.ASM_VRCP, OpIndexes.ASM_VRCPL, OpIndexes.ASM_VRSQ, OpIndexes.ASM_VRSQL };
            for (int k = 0; k < 4; k++)
            {
                int kind = k;
                Set(s, low[k], (x, op) =>
                {
                    int lane = op.Vs & 7;
                    int source = VectorLane(op.Vt, ElementLane(op.Element, lane));
                    bool longForm = kind == 1 || kind == 3;
                    bool root = kind >= 2;
                    // value = (short)vt[lane], or (VRCPL/VRSQL with a high half pending)
                    // DividerInput | (ushort)vt[lane].
                    x.Movsx32FromMem16(X64Reg.RAX, X64Reg.R14, source);
                    if (longForm)
                    {
                        x.CmpMem8Imm8(X64Reg.R14, StateDividerHigh, 0);
                        int noHigh = x.JeRel32Placeholder();
                        x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R14, source);
                        x.Or32(X64Reg.RAX, X64Reg.R14, StateDividerInput);
                        x.PatchRel32(noHigh, x.Position);
                    }
                    x.MovReg32Imm32(X64Reg.RCX, int.MaxValue);
                    x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
                    int zero = x.JzRel32Placeholder();
                    // divisor = |(double)value| (its square root for VRSQ*)
                    x.SseRegReg(0xF2, false, 0x2A, 0, (byte)X64Reg.RAX);          // cvtsi2sd xmm0, eax
                    x.SseRegReg(0x66, true, 0x7E, 0, (byte)X64Reg.RDX);           // movq rdx, xmm0
                    x.Shl64Imm(X64Reg.RDX, 1);
                    x.Shr64Imm(X64Reg.RDX, 1);
                    x.SseRegReg(0x66, true, 0x6E, 0, (byte)X64Reg.RDX);           // movq xmm0, rdx
                    if (root) x.SseRegReg(0xF2, false, 0x51, 0, 0);               // sqrtsd
                    x.MovReg64Imm64(X64Reg.RDX, BitConverter.DoubleToInt64Bits(2147483648.0));
                    x.SseRegReg(0x66, true, 0x6E, 1, (byte)X64Reg.RDX);           // movq xmm1, rdx
                    x.SseRegReg(0xF2, false, 0x5E, 1, 0);                         // divsd xmm1, xmm0
                    x.SseRegReg(0xF2, true, 0x2C, (byte)X64Reg.RCX, 1);           // cvttsd2si rcx, xmm1
                    x.MovReg64Imm64(X64Reg.RDX, int.MaxValue);
                    x.Cmp64RegReg(X64Reg.RCX, X64Reg.RDX);
                    x.Cmovg64RegReg(X64Reg.RCX, X64Reg.RDX);
                    x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
                    int notNegative = x.JnsRel32Placeholder();
                    x.Not32(X64Reg.RCX);
                    x.PatchRel32(notNegative, x.Position);
                    if (!root)
                    {
                        x.Cmp32Imm(X64Reg.RAX, -32768);
                        int notMin = x.JnzRel32Placeholder();
                        x.MovReg32Imm32(X64Reg.RCX, unchecked((int)0xffff0000u));
                        x.PatchRel32(notMin, x.Position);
                    }
                    x.PatchRel32(zero, x.Position);
                    x.MovMem32(X64Reg.R14, StateDividerResult, X64Reg.RCX);
                    x.MovMem8Imm8(X64Reg.R14, StateDividerHigh, 0);
                    x.MovMem16FromReg16(X64Reg.R14, VectorLane(op.Vd, lane), X64Reg.RCX);
                });
            }

            // VRCPH/VRSQH: DividerInput = (short)vt[lane] << 16; VD lane = DividerResult >> 16.
            foreach (int index in new[] { OpIndexes.ASM_VRCPH, OpIndexes.ASM_VRSQH })
            {
                Set(s, index, (x, op) =>
                {
                    int lane = op.Vs & 7;
                    x.Movsx32FromMem16(X64Reg.RAX, X64Reg.R14, VectorLane(op.Vt, ElementLane(op.Element, lane)));
                    x.Shl32Imm(X64Reg.RAX, 16);
                    x.MovMem32(X64Reg.R14, StateDividerInput, X64Reg.RAX);
                    x.MovMem8Imm8(X64Reg.R14, StateDividerHigh, 1);
                    x.Mov32(X64Reg.RAX, X64Reg.R14, StateDividerResult);
                    x.Shr32Imm(X64Reg.RAX, 16);
                    x.MovMem16FromReg16(X64Reg.R14, VectorLane(op.Vd, lane), X64Reg.RAX);
                });
            }
        }
    }
}
