using PX86;
namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // The FMAC macros of a chain block. A chain block runs under round-toward-zero with FTZ
        // and DAZ, and every operand is clamped: an overflow delivers +/-FLT_MAX and an underflow
        // a zero, so a result is in range as it stands, U and O are never set, and MAC and STATUS
        // are the zero and sign conditions of the written lanes.
        //
        // Registers: XMM0 the result, XMM1-XMM4 scratch, XMM5/XMM7 the sticky conditions of a
        // run (below), XMM8/XMM9/XMM11 clamped VF copies (X64RegPlan.Vu0ClampSlotVf),
        // XMM10/XMM14 the clamp limits, XMM15 zero.
        internal static class MacroArithmetic
        {
            internal enum Kind { Add, Sub, Mul }

            private const int AccRegister = 32;
            private const byte Zero = 15;
            private static readonly byte[] SlotXmm = { 9, 11, 8 };

            private static int RegisterOffset(int reg) =>
                reg == AccRegister ? Vu0RegistersACCOffset : Vu0RegistersVFOffset + reg * 16;

            private static byte Broadcast(int lane) => (byte)(lane * 0x55);

            // dest has x in bit 3; lane masks (MOVMSKPS order) have it in bit 0.
            private static int LaneMask(int dest) =>
                ((dest & 8) >> 3) | ((dest & 4) >> 1) | ((dest & 2) << 1) | ((dest & 1) << 3);

            // ---- operands ----

            // dst = the register's stored bits, clamped where the lanes needed are not all known to
            // be stored so. Returns the lanes of dst that are clamped. A chain block reads a
            // denormal as the zero of its sign, so the clamp is exponent 255 to the largest finite
            // value: signed minimum for the positive patterns, unsigned for the negative ones.
            private static int LoadClamped(X64Emitter x, X64RegPlan p, byte dst, int reg, int need)
            {
                int known = p.Vu0ClampedLanes[reg];
                if ((need & ~known) == 0)
                {
                    x.MovdquLoad(dst, X64Reg.RBP, RegisterOffset(reg));
                    return known;
                }
                if (X64Emitter.UseAvx)
                    x.VpminsdMem(dst, 14, X64Reg.RBP, RegisterOffset(reg));
                else
                {
                    x.MovdquLoad(dst, X64Reg.RBP, RegisterOffset(reg));
                    x.Pminsd(dst, 14);
                }
                x.Pminud(dst, 10);
                return 0xF;
            }

            // The register that holds the clamped bits of VF vf in the lanes needed, broadcast
            // from lane when lane >= 0: XMM0 when the previous macro left them there, a slot when
            // a macro of this run loaded them, else scratch or a slot when a macro ahead reads
            // them again. Only scratch may be written by the caller. keepSlot: a slot register the
            // caller still holds (0 none).
            private static byte Operand(X64Emitter x, X64RegPlan p, byte scratch, int vf, int lane, int need, byte keepSlot)
            {
                if (vf == 0 && lane >= 0)
                {
                    if (lane < 3)
                        return Zero;
                    x.MovdquLoad(scratch, X64Reg.RBP, Vu0NearOne);
                    return scratch;
                }
                if (lane >= 0)
                    need = 1 << lane;
                byte source;
                int slot = System.Array.IndexOf(p.Vu0ClampSlotVf, vf);
                if (p.Vu0Xmm0In == vf && (need & ~p.Vu0Xmm0InLanes) == 0)
                    source = 0;
                else if (slot >= 0)
                {
                    source = SlotXmm[slot];
                    if ((need & ~p.Vu0ClampSlotLanes[slot]) != 0)
                    {
                        x.Pminsd(source, 14);
                        x.Pminud(source, 10);
                        p.Vu0ClampSlotLanes[slot] = 0xF;
                    }
                }
                else if (lane >= 0 && X64Emitter.UseAvx && (need & ~p.Vu0ClampedLanes[vf]) == 0)
                {
                    x.VbroadcastssMem(scratch, X64Reg.RBP, RegisterOffset(vf) + lane * 4);
                    return scratch;
                }
                else
                {
                    source = scratch;
                    if (vf != 0 && (p.Vu0ClampSlotWant & (1u << vf)) != 0)
                    {
                        slot = AllocateSlot(p, vf, keepSlot);
                        if (slot >= 0)
                            source = SlotXmm[slot];
                    }
                    int lanes = LoadClamped(x, p, source, vf, need);
                    if (slot >= 0)
                        p.Vu0ClampSlotLanes[slot] = (byte)lanes;
                }
                if (lane < 0)
                    return source;
                x.Pshufd(scratch, source, Broadcast(lane));
                return scratch;
            }

            // The result lanes in which an operand has a clear sign bit.
            private static int Positive(X64RegPlan p, int vf, int lane)
            {
                int lanes = p.Vu0PositiveLanes[vf];
                return lane < 0 ? lanes : (lanes >> lane & 1) != 0 ? 0xF : 0;
            }

            // The same for the product of fs and (ft | ft.lane): both clear, or a lane's square.
            private static int PositiveProduct(X64RegPlan p, int fs, int ft, int lane) =>
                (Positive(p, fs, -1) & Positive(p, ft, lane)) | (fs != ft ? 0 : lane < 0 ? 0xF : 1 << lane);

            private static int AllocateSlot(X64RegPlan p, int vf, byte keepSlot)
            {
                int[] held = p.Vu0ClampSlotVf;
                for (int i = 0; i < held.Length; i++)
                    if (held[i] < 0) { held[i] = vf; return i; }
                // All taken: replace the copy read furthest ahead (never again first), and only
                // for a register read sooner than that one.
                int slot = -1, far = -1;
                for (int i = 0; i < held.Length; i++)
                {
                    if (SlotXmm[i] == keepSlot)
                        continue;
                    int next = (p.Vu0ClampSlotWant & (1u << held[i])) != 0 ? p.Vu0VfNextRead[held[i]] : int.MaxValue;
                    if (next > far) { far = next; slot = i; }
                }
                if (slot < 0 || p.Vu0VfNextRead[vf] >= far)
                    return -1;
                held[slot] = vf;
                return slot;
            }

            // I or Q in every lane, clamped.
            private static byte ScalarOperand(X64Emitter x, byte scratch, ulong scalarPtr)
            {
                int offset = scalarPtr == NativeVu0I ? Vu0RegistersIOffset : Vu0RegistersQOffset;
                if (X64Emitter.UseAvx)
                    x.VbroadcastssMem(scratch, X64Reg.RBP, offset);
                else
                {
                    x.MovdXmmFromMem32(scratch, X64Reg.RBP, offset);
                    x.Pshufd(scratch, scratch, 0);
                }
                x.Pminsd(scratch, 14);
                x.Pminud(scratch, 10);
                return scratch;
            }

            // The two operands of fs OP (ft | ft.lane | scalar). ft first: it is the one
            // typically reread soonest, so its slot is decided first.
            private static void Operands(X64Emitter x, X64RegPlan p, int fs, int ft, int lane, int need, ulong scalarPtr,
                out byte a, out byte b)
            {
                if (scalarPtr != 0)
                {
                    a = Operand(x, p, 1, fs, -1, need, 0);
                    b = ScalarOperand(x, 2, scalarPtr);
                }
                else if (fs == ft)
                {
                    a = Operand(x, p, 1, fs, -1, lane < 0 ? need : need | 1 << lane, 0);
                    b = a;
                    if (lane >= 0)
                    {
                        x.Pshufd(2, a, Broadcast(lane));
                        b = 2;
                    }
                }
                else
                {
                    b = Operand(x, p, 2, ft, lane, need, 0);
                    a = Operand(x, p, 1, fs, -1, need, b);
                }
            }

            // ---- arithmetic ----

            private static void Arithmetic(X64Emitter x, Kind kind, byte dst, byte a, byte b)
            {
                if (X64Emitter.UseAvx)
                {
                    // The high register in VEX.vvvv takes the shorter encoding.
                    if (kind != Kind.Sub && b >= 8 && a < 8)
                        (a, b) = (b, a);
                    if (kind == Kind.Add) x.Vaddps(dst, a, b);
                    else if (kind == Kind.Sub) x.Vsubps(dst, a, b);
                    else x.Vmulps(dst, a, b);
                    return;
                }
                if (dst == b && dst != a)
                {
                    if (kind == Kind.Sub)
                    {
                        x.MovdquReg(4, b);
                        b = 4;
                    }
                    else
                        (a, b) = (b, a);
                }
                if (dst != a)
                    x.MovdquReg(dst, a);
                if (kind == Kind.Add) x.Addps(dst, b);
                else if (kind == Kind.Sub) x.Subps(dst, b);
                else x.Mulps(dst, b);
            }

            // XMM0 = a + b or a - b through the FMAC's aligned adder (Macros.EmitVu0AlignAddends).
            // XMM1-XMM4 do not survive; other registers do.
            private static void AlignedAdd(X64Emitter x, bool subtract, byte a, byte b)
            {
                if (X64Emitter.UseAvx)
                {
                    byte free = 0;
                    while (free == a || free == b)
                        free++;
                    if (subtract) x.SubAlignedAvx(0, a, b, free, 3, 4, X64Reg.RBP, Vu0NearExponent, Vu0NearAlignShift, Vu0NearShiftMax, 12);
                    else x.AddAlignedAvx(0, a, b, free, 3, 4, X64Reg.RBP, Vu0NearExponent, Vu0NearAlignShift, Vu0NearShiftMax, 12);
                    return;
                }
                // In place: a in XMM0, b in XMM1.
                if (b == 0)
                {
                    x.MovdquReg(3, b);
                    b = 3;
                }
                if (a == 1)
                    x.MovdquReg(0, a);
                if (b != 1)
                    x.MovdquReg(1, b);
                if (a > 1)
                    x.MovdquReg(0, a);
                Instructions.Macros.EmitVu0AlignAddends(x, 0, 1, 2, 3, 4);
                if (subtract) x.Subps(0, 1);
                else x.Addps(0, 1);
            }

            // Two addends without a sign bit add to the same bits aligned or not: the larger is a
            // multiple of its own LSB, so cutting the smaller there and cutting the sum there (round
            // toward zero) agree.
            private static bool AddsPlainly(int positive, int need) => (need & ~positive) == 0;

            internal static void Binary(X64Emitter x, X64RegPlan p, Kind kind, int dest, int fd, int fs, int ft,
                int lane, ulong scalarPtr, bool writeAcc)
            {
                if (dest == 0)
                {
                    // Nothing written, but the instruction still leaves MAC zero.
                    CommitEmptyFlags(x, p);
                    p.Vu0ClampProducer = p.CurrentInstructionIndex;
                    return;
                }
                int need = LaneMask(dest);
                bool ftVector = scalarPtr == 0 && lane < 0;
                int positive = scalarPtr != 0 || kind == Kind.Sub ? 0
                    : kind == Kind.Mul ? PositiveProduct(p, fs, ft, lane)
                    : Positive(p, fs, -1) & Positive(p, ft, lane);
                if (kind == Kind.Mul && scalarPtr == 0 && ft == 0 && lane == 3 && fs != 0)
                {
                    // Times VF00.w: 1.0 (the multiply still makes a denormal the zero of its sign).
                    byte value = Operand(x, p, 1, fs, -1, need, 0);
                    if (X64Emitter.UseAvx)
                        x.VmulpsMem(0, value, X64Reg.RBP, Vu0NearOne);
                    else
                    {
                        if (value != 0) x.MovdquReg(0, value);
                        x.MulpsMem(0, X64Reg.RBP, Vu0NearOne);
                    }
                }
                else if (kind != Kind.Mul && scalarPtr == 0 &&
                    ((ft == 0 && (lane is >= 0 and < 3 || (ftVector && (dest & 1) == 0))) ||
                     (fs == 0 && (dest & 1) == 0)))
                {
                    // One addend is zero in every written lane: aligning changes neither.
                    byte a = fs == 0 && (dest & 1) == 0 ? Zero : Operand(x, p, 1, fs, -1, need, 0);
                    byte b = ftVector && ft == 0 && (dest & 1) == 0 ? Zero : Operand(x, p, 2, ft, lane, need, a);
                    Arithmetic(x, kind, 0, a, b);
                }
                else
                {
                    Operands(x, p, fs, ft, lane, need, scalarPtr, out byte a, out byte b);
                    if (kind == Kind.Mul || AddsPlainly(positive, need)) Arithmetic(x, kind, 0, a, b);
                    else AlignedAdd(x, kind == Kind.Sub, a, b);
                }
                Finish(x, p, dest, writeAcc ? AccRegister : fd, positive);
            }

            // ACC +/- fs * (ft | ft.lane | scalar).
            internal static void MultiplyAdd(X64Emitter x, X64RegPlan p, bool subtract, int dest, int fd, int fs, int ft,
                int lane, ulong scalarPtr, bool writeAcc)
            {
                if (dest == 0)
                {
                    CommitEmptyFlags(x, p);
                    p.Vu0ClampProducer = p.CurrentInstructionIndex;
                    return;
                }
                byte product;
                int need = LaneMask(dest);
                int positive = scalarPtr != 0 ? 0 : PositiveProduct(p, fs, ft, lane);
                if (scalarPtr == 0 && ft == 0 && lane == 3 && fs != 0)
                    // Times VF00.w: 1.0. The adder reads a denormal as zero either way.
                    product = Operand(x, p, 1, fs, -1, need, 0);
                else
                {
                    Operands(x, p, fs, ft, lane, need, scalarPtr, out byte a, out byte b);
                    Arithmetic(x, Kind.Mul, 1, a, b);
                    product = 1;
                }
                positive = subtract ? 0 : positive & p.Vu0PositiveLanes[AccRegister];
                byte acc = Accumulator(x, p, product, need);
                if (AddsPlainly(positive, need)) Arithmetic(x, Kind.Add, 0, acc, product);
                else AlignedAdd(x, subtract, acc, product);
                Finish(x, p, dest, writeAcc ? AccRegister : fd, positive);
            }

            // The register holding ACC, clamped: XMM0 straight from the macro that wrote it.
            private static byte Accumulator(X64Emitter x, X64RegPlan p, byte inUse, int need)
            {
                if (p.Vu0Xmm0In == AccRegister && (need & ~p.Vu0Xmm0InLanes) == 0)
                    return 0;
                byte acc = inUse == 0 ? (byte)2 : (byte)0;
                LoadClamped(x, p, acc, AccRegister, need);
                return acc;
            }

            // VOPMULA / VOPMSUB: x = y * z', y = z * x', z = x * y'; w is not written.
            internal static void OuterProduct(X64Emitter x, X64RegPlan p, bool subtractFromAcc, int fd, int fs, int ft)
            {
                byte b = Operand(x, p, 2, ft, -1, 7, 0);
                byte a = fs == ft ? b : Operand(x, p, 1, fs, -1, 7, b);
                // a may be XMM2 (fs == ft): shuffled out before b's shuffle overwrites it.
                x.Pshufd(1, a, 0xC9);
                x.Pshufd(2, b, 0xD2);
                if (subtractFromAcc)
                {
                    Arithmetic(x, Kind.Mul, 1, 1, 2);
                    AlignedAdd(x, true, Accumulator(x, p, 1, 7), 1);
                }
                else
                    Arithmetic(x, Kind.Mul, 0, 1, 2);
                Finish(x, p, 0xE, subtractFromAcc ? fd : AccRegister, 0);
            }

            // VMAX / VMINI by the raw bits: the signed integer order, reversed where both are
            // negative. scalarI: against I in every lane instead of ft.
            internal static void MaxMin(X64Emitter x, X64RegPlan p, int dest, int fd, int fs, int ft, int lane,
                bool scalarI, bool max)
            {
                int lanes = LaneMask(dest), clamped, positive;
                byte result = 0;
                if (max && !scalarI && fs == 0 && ft == 0 && lane == 3)
                {
                    x.MovdquLoad(0, X64Reg.RBP, Vu0NearOne);
                    clamped = positive = 0xF;
                }
                else
                {
                    byte a = 1, b = 2;
                    int aPositive = Positive(p, fs, -1), bPositive = scalarI ? 0 : Positive(p, ft, lane);
                    if (p.Vu0Xmm0In == fs && p.Vu0Xmm0InWhole) a = 0;
                    else x.MovdquLoad(a, X64Reg.RBP, RegisterOffset(fs));
                    if (scalarI) x.VbroadcastssMem(b, X64Reg.RBP, Vu0RegistersIRawOffset);
                    else if (lane < 0)
                    {
                        if (p.Vu0Xmm0In == ft && p.Vu0Xmm0InWhole) b = 0;
                        else x.MovdquLoad(b, X64Reg.RBP, RegisterOffset(ft));
                    }
                    else if (ft == 0 && lane < 3) b = Zero;
                    else x.VbroadcastssMem(b, X64Reg.RBP, RegisterOffset(ft) + lane * 4);
                    // Never both negative where one of them is known not to be.
                    bool plain = (lanes & ~(aPositive | bPositive)) == 0;
                    byte first = plain ? (byte)0 : (byte)3;
                    if (max) x.Vpmaxsd(first, a, b); else x.Vpminsd(first, a, b);
                    if (!plain)
                    {
                        if (max) x.Vpminsd(4, a, b); else x.Vpmaxsd(4, a, b);
                        x.Vpand(1, a, b);
                        x.Vblendvps(0, 3, 4, 1);
                    }
                    clamped = scalarI ? 0 : p.Vu0ClampedLanes[fs] &
                        (lane < 0 ? p.Vu0ClampedLanes[ft] : (p.Vu0ClampedLanes[ft] >> lane & 1) != 0 ? 0xF : 0);
                    positive = max ? aPositive | bPositive : aPositive & bPositive;
                }
                bool whole = StoreLanes(x, result, dest, RegisterOffset(fd));
                Note(p, fd, lanes, clamped, positive, whole);
            }

            // divider, conversions, clip (chain blocks with AVX)

            private static readonly ulong Constants = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(new uint[]
            {
                0x007FFFFF, 0x007FFFFF, 0x007FFFFF, 0x007FFFFF,     // VCLIP's least threshold
                0x4EFFFFFF, 0x4EFFFFFF, 0x4EFFFFFF, 0x4EFFFFFF,     // the largest float below 2^31
                0x3F800000, 0x41800000, 0x45800000, 0x47000000,     // 1, 2^4, 2^12, 2^15
                0x3F800000, 0x3D800000, 0x39800000, 0x38000000,     // their inverses
            });
            private static readonly ulong ClipBits = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(BuildClipBits());

            // By the lanes above +|w| in bits 0-3 and those below -|w| in bits 4-7: +x -x +y -y +z -z.
            private static byte[] BuildClipBits()
            {
                byte[] table = new byte[256];
                for (int i = 0; i < 256; i++)
                    for (int lane = 0; lane < 3; lane++)
                        table[i] |= (byte)((i >> lane & 1) << (lane * 2) | (i >> (lane + 4) & 1) << (lane * 2 + 1));
                return table;
            }

            private static int Near(ulong address) => (int)(address - NativeVu0Registers);
            private static int Scale(int shift, bool inverse) =>
                Near(Constants) + (inverse ? 48 : 32) + (shift == 0 ? 0 : shift == 4 ? 4 : shift == 12 ? 8 : 12);

            internal enum Divider { Div, Sqrt, Rsqrt }

            // Q = fs.fsLane / ft.ftLane, sqrt(ft.ftLane) or fs.fsLane / sqrt(ft.ftLane) for a
            // divisor (radicand) that is an ordinary number (and positive): D and I are clear and the
            // quotient is in range as it stands (round toward zero, FTZ). Every other goes the
            // whole way out of line. busy: the store that ends the instruction.
            internal static void Divide(X64Emitter x, X64RegPlan p, Divider kind, int fs, int ft, int fsLane, int ftLane,
                System.Action<X64Emitter> whole, System.Action<X64Emitter> busy)
            {
                int divisor = RegisterOffset(ft) + ftLane * 4;
                x.Mov32(X64Reg.RAX, X64Reg.RBP, divisor);
                if (kind == Divider.Div)
                    x.Add32RegReg(X64Reg.RAX, X64Reg.RAX);      // either sign
                x.Sub32Imm(X64Reg.RAX, kind == Divider.Div ? 0x01000000 : 0x00800000);
                x.Cmp32Imm(X64Reg.RAX, kind == Divider.Div ? unchecked((int)0xFE000000) : 0x7F000000);
                int rare = x.JaeRel32Placeholder();
                x.AndMem32Imm32(X64Reg.RBP, Vu0RegistersStatusOffset, 0xFCF);
                if (kind != Divider.Div)
                    x.VsqrtssMem(1, Zero, X64Reg.RBP, divisor);
                if (kind != Divider.Sqrt)
                {
                    x.MovdXmmFromMem32(0, X64Reg.RBP, RegisterOffset(fs) + fsLane * 4);
                    if ((p.Vu0ClampedLanes[fs] >> fsLane & 1) == 0)
                    {
                        x.Pminsd(0, 14);
                        x.Pminud(0, 10);
                    }
                    if (kind == Divider.Div) x.VdivssMem(0, 0, X64Reg.RBP, divisor);
                    else x.Divss(0, 1);
                }
                x.VmovdStore(X64Reg.RBP, Vu0RegistersQOffset, kind == Divider.Sqrt ? (byte)1 : (byte)0);
                busy(x);
                int after = x.Position;
                x.AddColdPath(rare, c =>
                {
                    whole(c);
                    c.PatchRel32(c.JmpRel32Placeholder(), after);
                });
            }

            // XMM0 when it holds the stored bits of vf, else scratch loaded with them.
            private static byte Stored(X64Emitter x, X64RegPlan p, byte scratch, int vf)
            {
                if (p.Vu0Xmm0In == vf && p.Vu0Xmm0InWhole)
                    return 0;
                x.MovdquLoad(scratch, X64Reg.RBP, RegisterOffset(vf));
                return scratch;
            }

            // VFTOI: toward zero, 0x7FFFFFFF from 2^31 up (CVTTPS2DQ's 0x80000000 turned over) and
            // 0x80000000 below -2^31.
            internal static void ToInteger(X64Emitter x, X64RegPlan p, int dest, int ft, int fs, int shift)
            {
                byte value = Stored(x, p, 1, fs);
                if (shift != 0)
                {
                    x.VbroadcastssMem(2, X64Reg.RBP, Scale(shift, false));
                    x.Vmulps(1, value, 2);
                    value = 1;
                }
                x.VpcmpgtdMem(2, value, X64Reg.RBP, Near(Constants) + 16);
                x.Vcvttps2dq(0, value);
                x.Vpxor(0, 0, 2);
                bool whole = StoreLanes(x, 0, dest, RegisterOffset(ft));
                Note(p, ft, LaneMask(dest), 0, 0, whole);
            }

            // VITOF: zero, or 2^-15 to 2^31 in magnitude: in range without a clamp.
            internal static void ToFloat(X64Emitter x, X64RegPlan p, int dest, int ft, int fs, int shift)
            {
                x.Cvtdq2ps(0, Stored(x, p, 0, fs));
                if (shift != 0)
                {
                    x.VbroadcastssMem(1, X64Reg.RBP, Scale(shift, true));
                    x.Mulps(0, 1);
                }
                bool whole = StoreLanes(x, 0, dest, RegisterOffset(ft));
                Note(p, ft, LaneMask(dest), 0xF, 0, whole);
            }

            // VCLIP: x, y, z of fs against +|ft.w| and -|ft.w| by the raw bits, a zero or denormal w
            // as the largest denormal.
            internal static void Clip(X64Emitter x, X64RegPlan p, int fs, int ft)
            {
                byte value = Stored(x, p, 1, fs);
                x.VbroadcastssMem(2, X64Reg.RBP, RegisterOffset(ft) + 12);
                x.Vpandn(2, 13, 2);
                x.VpmaxsdMem(2, 2, X64Reg.RBP, Near(Constants));
                x.Vpcmpgtd(3, value, 2);
                x.Vpxor(4, value, 13);
                x.Vpcmpgtd(4, 4, 2);
                ConditionIndex(x, 3, 4);
                x.Movzx32FromMem8BaseIndexDisp(X64Reg.RDX, X64Reg.RBP, X64Reg.RAX, Near(ClipBits));
                x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersClipOffset);
                x.Shl32Imm(X64Reg.RAX, 6);
                x.Or32RegReg(X64Reg.RAX, X64Reg.RDX);
                x.And32Imm(X64Reg.RAX, 0x00FFFFFF);
                x.MovMem32(X64Reg.RBP, Vu0RegistersClipOffset, X64Reg.RAX);
                p.Vu0ClampProducer = p.CurrentInstructionIndex;
            }

            // ---- result ----

            // Stores the written lanes of XMM0 to reg (a VF or ACC; VF00 keeps its value), then
            // the flags of the result. positive: the lanes known to have a clear sign bit.
            private static void Finish(X64Emitter x, X64RegPlan p, int dest, int reg, int positive)
            {
                bool whole = dest == 0xF;
                if (reg != 0 && !(p.Vu0AccStoreDead && reg == AccRegister))
                    whole |= StoreLanes(x, 0, dest, RegisterOffset(reg));
                Flags(x, p, LaneMask(dest));
                Note(p, reg, LaneMask(dest), 0xF, positive, whole);
            }

            // The current macro wrote these lanes of reg from XMM0, which holds the whole register
            // when whole; clamped and positive: what is known of the lanes written.
            private static void Note(X64RegPlan p, int reg, int lanes, int clamped, int positive, bool whole)
            {
                p.Vu0ClampProducer = p.CurrentInstructionIndex;
                if (reg == 0)
                    return;
                int now = p.Vu0ClampedLanes[reg] & ~lanes | clamped & lanes;
                p.Vu0ClampedLanes[reg] = (byte)now;
                p.Vu0PositiveLanes[reg] = (byte)(p.Vu0PositiveLanes[reg] & ~lanes | positive & lanes);
                p.Vu0Xmm0Reg = reg;
                p.Vu0Xmm0Lanes = whole ? now : clamped & lanes;
                p.Vu0Xmm0Whole = whole;
            }

            // XMM0 holds the stored bits of VF vf.
            internal static void NoteXmm0(X64RegPlan p, int vf)
            {
                p.Vu0Xmm0Reg = vf;
                p.Vu0Xmm0Lanes = p.Vu0ClampedLanes[vf];
                p.Vu0Xmm0Whole = true;
            }

            // The dest lanes of xmm to [RBP + offset]. True when xmm holds the whole stored value
            // afterwards. Several lanes merge into the old value for one 16-byte store, which
            // the next read of the register can forward from; XMM4 is scratch without AVX.
            internal static bool StoreLanes(X64Emitter x, byte xmm, int dest, int offset)
            {
                if (dest == 0xF)
                {
                    x.MovdquStore(X64Reg.RBP, offset, xmm);
                    return true;
                }
                if ((dest & (dest - 1)) == 0 || !X64Emitter.UseAvx)
                {
                    Instructions.Macros.EmitStoreSelectedVectorLanesFromXmm(x, dest, X64Reg.RBP, offset, xmm);
                    return false;
                }
                x.VblendpsMem(xmm, xmm, X64Reg.RBP, offset, (byte)(LaneMask(dest) ^ 0xF));
                x.MovdquStore(X64Reg.RBP, offset, xmm);
                return true;
            }

            // VMOVE / VMR32 (rotated): XMM0 holds what the written lanes got (all of ft when whole).
            internal static void NoteMove(X64RegPlan p, int dest, int ft, int fs, bool rotated, bool whole)
            {
                int clamped = p.Vu0ClampedLanes[fs], positive = p.Vu0PositiveLanes[fs];
                if (rotated)
                {
                    clamped = clamped >> 1 | (clamped & 1) << 3;
                    positive = positive >> 1 | (positive & 1) << 3;
                }
                Note(p, ft, LaneMask(dest), clamped, positive, whole);
            }

            // ---- flags ----
            //
            // Only MAC and STATUS are kept: VU0 does not run while macros execute, and its flag
            // pipe is filled from the two when a program starts or continues. Within a run whose
            // next flag writer follows with nothing between that reads them
            // (X64RegPlan.Vu0FlagsDead), an instruction leaves nothing but its sticky bits.
            // Those collect in XMM5 (zero lanes) and XMM7 (sign bits) for the lanes in
            // X64RegPlan.Vu0StickyLanes, until the next live writer or the end of the run.

            private static void ZeroLanes(X64Emitter x, byte dst)
            {
                if (X64Emitter.UseAvx)
                    x.VcmpeqpsMem(dst, 0, X64Reg.RBP, Vu0NearZero);
                else
                {
                    x.MovdquReg(dst, 0);
                    x.Cmpps(dst, Zero, 0);
                }
            }

            // EAX = the zero lanes in bits 0-3 and the sign lanes in bits 4-7. Both saturating
            // packs keep every lane's sign bit. The zero lanes' register is lost.
            private static void ConditionIndex(X64Emitter x, byte zero, byte sign)
            {
                x.Packssdw(zero, sign);
                x.Packsswb(zero, Zero);
                x.Pmovmskb(X64Reg.RAX, zero);
            }

            private static void Flags(X64Emitter x, X64RegPlan p, int laneMask)
            {
                if (p.Vu0FlagsDead)
                {
                    if (p.Vu0StickyLanes == laneMask)
                    {
                        ZeroLanes(x, 2);
                        x.Orps(5, 2);
                        x.Orps(7, 0);
                    }
                    else if (p.Vu0StickyLanes == 0 && p.Vu0StickyMayCarry)
                    {
                        ZeroLanes(x, 5);
                        x.MovdquReg(7, 0);
                        p.Vu0StickyLanes = laneMask;
                    }
                    else if (p.Vu0StickyLanes != 0 && X64Emitter.UseAvx && MergeSticky(x, p, laneMask))
                    {
                    }
                    else
                    {
                        ZeroLanes(x, 2);
                        ConditionIndex(x, 2, 0);
                        CommitSticky(x, laneMask);
                    }
                    return;
                }
                bool collected = p.Vu0StickyLanes != 0;
                if (collected)
                {
                    ConditionIndex(x, 5, 7);
                    StickyBits(x, X64Reg.RDX, p.Vu0StickyLanes);
                    p.Vu0StickyLanes = 0;
                }
                ZeroLanes(x, 2);
                ConditionIndex(x, 2, 0);
                // STATUS and MAC are neighbours: one load and one store for the pair. STATUS
                // keeps D/I and the sticky bits (0xFF0) and takes the new Z/S.
                x.Mov64BaseIndexScale8Disp32(X64Reg.RAX, X64Reg.RBP, X64Reg.RAX,
                    (int)(Vu0ConditionFlagsNear + (ulong)(laneMask * 256 * 8) - NativeVu0Registers));
                x.Mov32(X64Reg.RCX, X64Reg.RBP, Vu0RegistersStatusOffset);
                x.And32Imm(X64Reg.RCX, ~0xF);
                if (collected)
                    x.Or32RegReg(X64Reg.RCX, X64Reg.RDX);
                x.Or64RegReg(X64Reg.RAX, X64Reg.RCX);
                x.MovMem64(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RAX);
            }

            // Adds the conditions of XMM0's lanes to a collection of other lanes, whose own other
            // lanes hold leftovers. False, with nothing emitted, where storing them is as short.
            private static bool MergeSticky(X64Emitter x, X64RegPlan p, int laneMask)
            {
                int held = p.Vu0StickyLanes;
                if ((held & laneMask) == 0)
                {
                    ZeroLanes(x, 2);
                    x.Vblendps(5, 5, 2, (byte)laneMask);
                    x.Vblendps(7, 7, 0, (byte)laneMask);
                }
                else if ((laneMask & ~held) == 0)
                {
                    // 1.0 where nothing was written: neither zero nor negative.
                    x.VblendpsMem(2, 0, X64Reg.RBP, Vu0NearOne, (byte)(laneMask ^ 0xF));
                    x.Orps(7, 2);
                    x.VcmpeqpsMem(2, 2, X64Reg.RBP, Vu0NearZero);
                    x.Orps(5, 2);
                }
                else if ((held & ~laneMask) == 0)
                {
                    x.Vblendps(5, 5, Zero, (byte)(laneMask ^ held));
                    x.Vblendps(7, 7, Zero, (byte)(laneMask ^ held));
                    ZeroLanes(x, 2);
                    x.Orps(5, 2);
                    x.Orps(7, 0);
                }
                else
                    return false;
                p.Vu0StickyLanes = held | laneMask;
                return true;
            }

            // dst = the sticky STATUS bits of the condition index in EAX.
            private static void StickyBits(X64Emitter x, X64Reg dst, int laneMask) =>
                x.Movzx32FromMem8BaseIndexDisp(dst, X64Reg.RBP, X64Reg.RAX,
                    (int)(Vu0ConditionStickyNear + (ulong)(laneMask * 256) - NativeVu0Registers));

            private static void CommitSticky(X64Emitter x, int laneMask)
            {
                StickyBits(x, X64Reg.RAX, laneMask);
                x.Or32MemReg(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RAX);
            }

            // What the run collected, to STATUS. EAX is scratch.
            internal static void FlushSticky(X64Emitter x, X64RegPlan p)
            {
                if (p.Vu0StickyLanes == 0)
                    return;
                ConditionIndex(x, 5, 7);
                CommitSticky(x, p.Vu0StickyLanes);
                p.Vu0StickyLanes = 0;
            }

            // MAC and the Z/S conditions become zero.
            private static void CommitEmptyFlags(X64Emitter x, X64RegPlan p)
            {
                if (p.Vu0FlagsDead)
                    return;
                FlushSticky(x, p);
                x.Mov32(X64Reg.RAX, X64Reg.RBP, Vu0RegistersStatusOffset);
                x.And32Imm(X64Reg.RAX, ~0xF);
                x.MovMem64(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RAX);
            }

            // Macros that leave XMM5 and XMM7 alone and never run VU0 first where it is known
            // idle: sticky bits may stay collected across one.
            internal static bool KeepsSticky(int macroIndex) => X86BlockBuilder.MacroSupportsFlagStateCache(macroIndex) ||
                macroIndex is global::PX86.OpIndexes.ASM_MACRO_VMOVE or global::PX86.OpIndexes.ASM_MACRO_VMR32 or
                    global::PX86.OpIndexes.ASM_MACRO_VNOP or global::PX86.OpIndexes.ASM_MACRO_QMTC2 or
                    global::PX86.OpIndexes.ASM_MACRO_QMFC2 or global::PX86.OpIndexes.ASM_MACRO_VMTIR or
                    global::PX86.OpIndexes.ASM_MACRO_VMFIR or global::PX86.OpIndexes.ASM_MACRO_VABS or
                    global::PX86.OpIndexes.ASM_MACRO_VMAX or global::PX86.OpIndexes.ASM_MACRO_VMAXi or
                    global::PX86.OpIndexes.ASM_MACRO_VMAXx or global::PX86.OpIndexes.ASM_MACRO_VMAXy or
                    global::PX86.OpIndexes.ASM_MACRO_VMAXz or global::PX86.OpIndexes.ASM_MACRO_VMAXw or
                    global::PX86.OpIndexes.ASM_MACRO_VMINI or global::PX86.OpIndexes.ASM_MACRO_VMINIi or
                    global::PX86.OpIndexes.ASM_MACRO_VMINIx or global::PX86.OpIndexes.ASM_MACRO_VMINIy or
                    global::PX86.OpIndexes.ASM_MACRO_VMINIz or global::PX86.OpIndexes.ASM_MACRO_VMINIw or
                    global::PX86.OpIndexes.ASM_MACRO_VDIV or global::PX86.OpIndexes.ASM_MACRO_VSQRT or
                    global::PX86.OpIndexes.ASM_MACRO_VRSQRT or global::PX86.OpIndexes.ASM_MACRO_VWAITQ or
                    global::PX86.OpIndexes.ASM_MACRO_VCLIP or
                    global::PX86.OpIndexes.ASM_MACRO_VITOF0 or global::PX86.OpIndexes.ASM_MACRO_VITOF4 or
                    global::PX86.OpIndexes.ASM_MACRO_VITOF12 or global::PX86.OpIndexes.ASM_MACRO_VITOF15 ||
                (X64Emitter.UseAvx && macroIndex is      // the form without AVX takes XMM5
                    global::PX86.OpIndexes.ASM_MACRO_VFTOI0 or global::PX86.OpIndexes.ASM_MACRO_VFTOI4 or
                    global::PX86.OpIndexes.ASM_MACRO_VFTOI12 or global::PX86.OpIndexes.ASM_MACRO_VFTOI15);
        }

        // By lane mask (bit 0 = x), then by ZeroLanes | SignLanes << 4: the STATUS conditions with
        // their sticky copies in the low half and MAC in the high half, and the sticky bits alone.
        private static readonly ulong Vu0ConditionFlagsNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(BuildVu0ConditionFlags());
        private static readonly ulong Vu0ConditionStickyNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(
            System.Array.ConvertAll(BuildVu0ConditionFlags(), flags => (byte)(flags & 0xC0)));

        private static ulong[] BuildVu0ConditionFlags()
        {
            ulong[] table = new ulong[16 * 256];
            for (int mask = 0; mask < 16; mask++)
                for (int i = 0; i < 256; i++)
                {
                    uint mac = 0;
                    for (int lane = 0; lane < 4; lane++)
                        if ((mask >> lane & 1) != 0)
                            mac |= (uint)(i >> lane & 1) << (3 - lane) | (uint)(i >> (lane + 4) & 1) << (7 - lane);
                    uint conditions = ((mac & 0x0F) != 0 ? 1u : 0u) | ((mac & 0xF0) != 0 ? 2u : 0u);
                    table[mask * 256 + i] = conditions * 0x41 | (ulong)mac << 32;
                }
            return table;
        }
    }
}
