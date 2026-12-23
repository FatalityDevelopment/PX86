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

            // dst = the register's stored bits, clamped unless known to be stored so. A chain
            // block reads a denormal as the zero of its sign, so the clamp is exponent 255 to the
            // largest finite value: signed minimum for the positive patterns, unsigned for the
            // negative ones.
            private static void LoadClamped(X64Emitter x, X64RegPlan p, byte dst, int reg)
            {
                bool clamped = reg == 0 || (reg == AccRegister ? p.Vu0ClampedAcc : ((p.Vu0ClampedVf >> reg) & 1u) != 0);
                if (clamped)
                {
                    x.MovdquLoad(dst, X64Reg.RBP, RegisterOffset(reg));
                    return;
                }
                if (X64Emitter.UseAvx)
                    x.VpminsdMem(dst, 14, X64Reg.RBP, RegisterOffset(reg));
                else
                {
                    x.MovdquLoad(dst, X64Reg.RBP, RegisterOffset(reg));
                    x.Pminsd(dst, 14);
                }
                x.Pminud(dst, 10);
            }

            // The register that holds the clamped bits of VF vf, broadcast from lane when
            // lane >= 0: XMM0 when the previous macro left them there, a slot when a macro of
            // this run clamped them, else scratch or a slot when a macro ahead reads them again.
            // Only scratch may be written by the caller. keepSlot: a slot register the caller
            // still holds (0 none).
            private static byte Operand(X64Emitter x, X64RegPlan p, byte scratch, int vf, int lane, byte keepSlot)
            {
                if (vf == 0 && lane is >= 0 and < 3)
                    return Zero;
                byte source;
                int slot = System.Array.IndexOf(p.Vu0ClampSlotVf, vf);
                if (p.Vu0Xmm0In == vf)
                    source = 0;
                else if (slot >= 0)
                    source = SlotXmm[slot];
                else
                {
                    source = scratch;
                    if (vf != 0 && (p.Vu0ClampSlotWant & (1u << vf)) != 0)
                    {
                        slot = AllocateSlot(p, vf, keepSlot);
                        if (slot >= 0)
                            source = SlotXmm[slot];
                    }
                    LoadClamped(x, p, source, vf);
                }
                if (lane < 0)
                    return source;
                x.Pshufd(scratch, source, Broadcast(lane));
                return scratch;
            }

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
            private static void Operands(X64Emitter x, X64RegPlan p, int fs, int ft, int lane, ulong scalarPtr,
                out byte a, out byte b)
            {
                if (scalarPtr != 0)
                {
                    a = Operand(x, p, 1, fs, -1, 0);
                    b = ScalarOperand(x, 2, scalarPtr);
                }
                else if (fs == ft)
                {
                    a = Operand(x, p, 1, fs, -1, 0);
                    b = a;
                    if (lane >= 0)
                    {
                        x.Pshufd(2, a, Broadcast(lane));
                        b = 2;
                    }
                }
                else
                {
                    b = Operand(x, p, 2, ft, lane, 0);
                    a = Operand(x, p, 1, fs, -1, b);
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
                    if (subtract) x.SubAlignedAvx(0, a, b, free, 3, 4, X64Reg.RBP, Vu0NearExponent, Vu0NearMinusOne, Vu0NearShiftMax);
                    else x.AddAlignedAvx(0, a, b, free, 3, 4, X64Reg.RBP, Vu0NearExponent, Vu0NearMinusOne, Vu0NearShiftMax);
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
                bool ftVector = scalarPtr == 0 && lane < 0;
                if (kind == Kind.Mul && scalarPtr == 0 && ft == 0 && lane == 3 && fs != 0)
                {
                    // Times VF00.w: 1.0 (the multiply still makes a denormal the zero of its sign).
                    byte value = Operand(x, p, 1, fs, -1, 0);
                    if (X64Emitter.UseAvx)
                        x.VmulpsMem(0, value, X64Reg.RBP, Vu0NearOne);
                    else
                    {
                        if (value != 0) x.MovdquReg(0, value);
                        x.MulpsMem(0, X64Reg.RBP, Vu0NearOne);
                    }
                }
                else if (kind != Kind.Mul && fs != ft && scalarPtr == 0 &&
                    ((ft == 0 && (lane is >= 0 and < 3 || (ftVector && (dest & 1) == 0))) ||
                     (fs == 0 && (dest & 1) == 0)))
                {
                    // One addend is zero in every written lane: aligning changes neither.
                    byte a = fs == 0 ? Zero : Operand(x, p, 1, fs, -1, 0);
                    byte b = ft == 0 ? Zero : Operand(x, p, 2, ft, lane, 0);
                    Arithmetic(x, kind, 0, a, b);
                }
                else
                {
                    Operands(x, p, fs, ft, lane, scalarPtr, out byte a, out byte b);
                    if (kind == Kind.Mul) Arithmetic(x, kind, 0, a, b);
                    else AlignedAdd(x, kind == Kind.Sub, a, b);
                }
                Finish(x, p, dest, writeAcc ? AccRegister : fd);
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
                if (scalarPtr == 0 && ft == 0 && lane == 3 && fs != 0)
                    // Times VF00.w: 1.0. The adder reads a denormal as zero either way.
                    product = Operand(x, p, 1, fs, -1, 0);
                else
                {
                    Operands(x, p, fs, ft, lane, scalarPtr, out byte a, out byte b);
                    Arithmetic(x, Kind.Mul, 1, a, b);
                    product = 1;
                }
                AlignedAdd(x, subtract, Accumulator(x, p, product), product);
                Finish(x, p, dest, writeAcc ? AccRegister : fd);
            }

            // The register holding ACC, clamped: XMM0 straight from the macro that wrote it.
            private static byte Accumulator(X64Emitter x, X64RegPlan p, byte inUse)
            {
                if (p.Vu0Xmm0In == AccRegister)
                    return 0;
                byte acc = inUse == 0 ? (byte)2 : (byte)0;
                LoadClamped(x, p, acc, AccRegister);
                return acc;
            }

            // VOPMULA / VOPMSUB: x = y * z', y = z * x', z = x * y'; w is not written.
            internal static void OuterProduct(X64Emitter x, X64RegPlan p, bool subtractFromAcc, int fd, int fs, int ft)
            {
                byte b = Operand(x, p, 2, ft, -1, 0);
                byte a = fs == ft ? b : Operand(x, p, 1, fs, -1, b);
                // a may be XMM2 (fs == ft): shuffled out before b's shuffle overwrites it.
                x.Pshufd(1, a, 0xC9);
                x.Pshufd(2, b, 0xD2);
                if (subtractFromAcc)
                {
                    Arithmetic(x, Kind.Mul, 1, 1, 2);
                    AlignedAdd(x, true, Accumulator(x, p, 1), 1);
                }
                else
                    Arithmetic(x, Kind.Mul, 0, 1, 2);
                Finish(x, p, 0xE, subtractFromAcc ? fd : AccRegister);
            }

            // ---- result ----

            // Stores the written lanes of XMM0 to reg (a VF or ACC; VF00 keeps its value), then
            // the flags of the result.
            private static void Finish(X64Emitter x, X64RegPlan p, int dest, int reg)
            {
                bool whole = dest == 0xF;
                if (reg != 0 && !(p.Vu0AccStoreDead && reg == AccRegister))
                    whole |= StoreLanes(x, 0, dest, RegisterOffset(reg));
                Flags(x, p, LaneMask(dest));
                // XMM0 is the register's value where all of it is known clamped: a whole write,
                // or lanes merged into a register that was.
                bool clamped = dest == 0xF ||
                    (reg == AccRegister ? p.Vu0ClampedAcc : ((p.Vu0ClampedVf >> reg) & 1u) != 0);
                if (reg != 0 && clamped)
                {
                    if (reg == AccRegister) p.Vu0ClampedAcc = true;
                    else p.Vu0ClampedVf |= 1u << reg;
                    if (whole)
                        p.Vu0Xmm0Reg = reg;
                }
                p.Vu0ClampProducer = p.CurrentInstructionIndex;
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

            // VMOVE / VMR32: XMM0 holds what the written lanes got (all of ft when whole).
            internal static void NoteMove(X64RegPlan p, int dest, int ft, int fs, bool whole)
            {
                bool clamped = (fs == 0 || ((p.Vu0ClampedVf >> fs) & 1u) != 0) &&
                    (dest == 0xF || ((p.Vu0ClampedVf >> ft) & 1u) != 0);
                p.Vu0ClampedVf = p.Vu0ClampedVf & ~(1u << ft) | (clamped ? 1u << ft : 0u);
                if (clamped && whole)
                    p.Vu0Xmm0Reg = ft;
                p.Vu0ClampProducer = p.CurrentInstructionIndex;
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

            // EAX = the zero lanes in bits 0-3 and the sign lanes in bits 4-7. ECX is scratch.
            private static void ConditionIndex(X64Emitter x, byte zero, byte sign)
            {
                x.Movmskps(X64Reg.RAX, zero);
                x.Movmskps(X64Reg.RCX, sign);
                x.Shl32Imm(X64Reg.RCX, 4);
                x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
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

            // dst = the sticky STATUS bits of the condition index in EAX.
            private static void StickyBits(X64Emitter x, X64Reg dst, int laneMask) =>
                x.Movzx32FromMem8BaseIndexDisp(dst, X64Reg.RBP, X64Reg.RAX,
                    (int)(Vu0ConditionStickyNear + (ulong)(laneMask * 256) - NativeVu0Registers));

            private static void CommitSticky(X64Emitter x, int laneMask)
            {
                StickyBits(x, X64Reg.RAX, laneMask);
                x.Or32MemReg(X64Reg.RBP, Vu0RegistersStatusOffset, X64Reg.RAX);
            }

            // What the run collected, to STATUS. EAX and ECX are scratch.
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
                    global::PX86.OpIndexes.ASM_MACRO_VMFIR or global::PX86.OpIndexes.ASM_MACRO_VABS;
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
