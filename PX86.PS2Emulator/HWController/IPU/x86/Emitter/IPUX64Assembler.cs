using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.X86
{
    // Purpose-built x64 assembler for the IPU backend.  Builders describe real x64
    // instructions through Op/Operand values; this class encodes them directly into
    // executable bytes and resolves only internal labels.  It never invokes managed
    // callbacks and contains no precompiled/native image payload.
    internal sealed class IPUX64Assembler
    {
        internal enum R : byte
        {
            RAX = 0, RCX = 1, RDX = 2, RBX = 3,
            RSP = 4, RBP = 5, RSI = 6, RDI = 7,
            R8 = 8, R9 = 9, R10 = 10, R11 = 11,
            R12 = 12, R13 = 13, R14 = 14, R15 = 15,
        }

        internal enum Op : byte
        {
            Mov, MovAbs, Lea, Movzx, Movsx, Movsxd, Cdqe, Cwde, Bswap,
            Add, Or, Adc, Sbb, And, Sub, Xor, Cmp, Test,
            Inc, Dec, Not, Neg, Shl, Shr, Sar, Rol, Imul, Bt,
            Ret, Call, Jmp,
            Jo, Jno, Jb, Jae, Je, Jne, Jbe, Ja, Js, Jns, Jp, Jnp, Jl, Jge, Jle, Jg,
            Cmovo, Cmovno, Cmovb, Cmovae, Cmove, Cmovne, Cmovbe, Cmova, Cmovs, Cmovns, Cmovp, Cmovnp, Cmovl, Cmovge, Cmovle, Cmovg,
            Seto, Setno, Setb, Setae, Sete, Setne, Setbe, Seta, Sets, Setns, Setp, Setnp, Setl, Setge, Setle, Setg,
            Push, Pop,
            Movdqa, Movdqu, Movups, Movaps, Movss,
            Paddd, Psubd, Psubb, Pand, Pandn, Por, Pxor, Pcmpeqd, Pcmpgtd,
            Punpcklbw, Punpckhbw, Punpcklwd, Punpckhwd, Punpckldq, Punpckhdq, Punpcklqdq, Punpckhqdq,
            Pmaddwd, Pmuludq, Pmullw, Pmulhuw, Pminsw, Pmaxsw,
            Packssdw, Packsswb, Packuswb, Xorps, Andps, Andnps, Orps,
            Pshufd, Pshuflw, Pshufhw, Pslld, Psrld, Psrad, Movd, Movq,
        }

        internal enum K : byte { None, Reg, Xmm, Mem, Imm, Label }

        internal readonly struct O
        {
            internal readonly K Kind;
            internal readonly int Width;
            internal readonly int Reg;
            internal readonly bool IsHigh8;
            internal readonly long Imm;
            internal readonly int Base;
            internal readonly int Index;
            internal readonly int Scale;
            internal readonly int Disp;
            internal readonly string Label;

            private O(K kind, int width, int reg, bool high8, long imm,
                int @base, int index, int scale, int disp, string label)
            {
                Kind = kind; Width = width; Reg = reg; IsHigh8 = high8; Imm = imm;
                Base = @base; Index = index; Scale = scale; Disp = disp; Label = label;
            }

            internal static O Reg8(R r) => new O(K.Reg, 8, (int)r, false, 0, -1, -1, 1, 0, null);
            internal static O High8(int legacyReg) => new O(K.Reg, 8, legacyReg & 3, true, 0, -1, -1, 1, 0, null);
            internal static O Reg16(R r) => new O(K.Reg, 16, (int)r, false, 0, -1, -1, 1, 0, null);
            internal static O Reg32(R r) => new O(K.Reg, 32, (int)r, false, 0, -1, -1, 1, 0, null);
            internal static O Reg64(R r) => new O(K.Reg, 64, (int)r, false, 0, -1, -1, 1, 0, null);
            internal static O Xmm(int r) => new O(K.Xmm, 128, r, false, 0, -1, -1, 1, 0, null);
            internal static O Mem(int width, R b, int disp = 0) => new O(K.Mem, width, -1, false, 0, (int)b, -1, 1, disp, null);
            internal static O Mem(int width, R b, R index, int scale, int disp = 0) => new O(K.Mem, width, -1, false, 0, (int)b, (int)index, scale, disp, null);
            internal static O MemIndex(int width, R index, int scale, int disp = 0) => new O(K.Mem, width, -1, false, 0, -1, (int)index, scale, disp, null);
            internal static O Rip(int width, string label, int disp = 0) => new O(K.Mem, width, -1, false, 0, -2, -1, 1, disp, label);
            internal static O Imm64(long v) => new O(K.Imm, 0, -1, false, v, -1, -1, 1, 0, null);
            internal static O Lab(string v) => new O(K.Label, 0, -1, false, 0, -1, -1, 1, 0, v);
        }

        private readonly List<byte> code = new List<byte>(65536);
        private readonly Dictionary<string, int> labels = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<Fixup> fixups = new List<Fixup>(2048);

        private readonly struct Fixup
        {
            internal readonly string Label;
            internal readonly int Position;
            internal readonly string BaseLabel;
            internal readonly int Addend;
            internal Fixup(string label, int position, int addend, string baseLabel)
            { Label = label; Position = position; Addend = addend; BaseLabel = baseLabel; }
        }

        internal int Position => code.Count;
        internal void Label(string name)
        {
            if (!labels.TryAdd(name, Position)) throw new InvalidOperationException("Duplicate IPU x64 label: " + name);
        }
        internal int OffsetOf(string name)
        {
            if (!labels.TryGetValue(name, out int p)) throw new InvalidOperationException("Missing IPU x64 label: " + name);
            return p;
        }
        internal void Align(int alignment, byte fill = 0x90)
        {
            if (alignment <= 0 || (alignment & (alignment - 1)) != 0) throw new ArgumentOutOfRangeException(nameof(alignment));
            while ((Position & (alignment - 1)) != 0) U8(fill);
        }
        internal void U8(byte v) => code.Add(v);
        internal void U16(ushort v) { U8((byte)v); U8((byte)(v >> 8)); }
        internal void U32(uint v) => I32(unchecked((int)v));
        internal void U64(ulong v) => I64(unchecked((long)v));
        internal void I32(int v)
        {
            unchecked { U8((byte)v); U8((byte)(v >> 8)); U8((byte)(v >> 16)); U8((byte)(v >> 24)); }
        }
        internal void I64(long v)
        {
            unchecked
            {
                U8((byte)v); U8((byte)(v >> 8)); U8((byte)(v >> 16)); U8((byte)(v >> 24));
                U8((byte)(v >> 32)); U8((byte)(v >> 40)); U8((byte)(v >> 48)); U8((byte)(v >> 56));
            }
        }
        internal void Zero(int count) { while (count-- > 0) U8(0); }
        internal void Rel32(string target, string baseLabel)
        {
            int p = Position; I32(0); fixups.Add(new Fixup(target, p, 0, baseLabel));
        }
        internal void Bytes(params byte[] values)
        {
            for (int i = 0; i < values.Length; i++) U8(values[i]);
        }
        internal byte[] ToArray()
        {
            PatchAll();
            return code.ToArray();
        }

        private static bool Hi(int r) => r >= 8;
        private static int Lo(int r) => r & 7;
        private static int EncReg(O o) => o.IsHigh8 ? o.Reg + 4 : o.Reg;

        private int ReserveI32() { int p = Position; I32(0); return p; }
        private void PatchI32(int p, int v)
        {
            unchecked
            {
                code[p] = (byte)v; code[p + 1] = (byte)(v >> 8); code[p + 2] = (byte)(v >> 16); code[p + 3] = (byte)(v >> 24);
            }
        }
        private void AddRelFixup(string label, int p, int addend = 0) => fixups.Add(new Fixup(label, p, addend, null));
        private void PatchAll()
        {
            for (int i = 0; i < fixups.Count; i++)
            {
                Fixup f = fixups[i];
                if (!labels.TryGetValue(f.Label, out int target)) throw new InvalidOperationException("Unresolved IPU x64 label: " + f.Label);
                int value;
                if (f.BaseLabel == null) value = checked(target + f.Addend - (f.Position + 4));
                else
                {
                    if (!labels.TryGetValue(f.BaseLabel, out int b)) throw new InvalidOperationException("Unresolved IPU x64 base label: " + f.BaseLabel);
                    value = checked(target + f.Addend - b);
                }
                PatchI32(f.Position, value);
            }
        }

        private void Rex(bool w, int reg = -1, int index = -1, int rm = -1, bool force = false)
        {
            byte x = 0x40;
            if (w) x |= 0x08;
            if (reg >= 8) x |= 0x04;
            if (index >= 8) x |= 0x02;
            if (rm >= 8) x |= 0x01;
            if (x != 0x40 || force) U8(x);
        }
        private void ModRmReg(int reg, int rm) => U8((byte)(0xC0 | ((reg & 7) << 3) | (rm & 7)));
        private static int ScaleBits(int scale) => scale switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new InvalidOperationException("Invalid x64 scale") };
        private void ModRm(int reg, O o)
        {
            if (o.Kind == K.Reg || o.Kind == K.Xmm) { ModRmReg(reg, EncReg(o)); return; }
            if (o.Kind != K.Mem) throw new InvalidOperationException("Expected x64 r/m operand");
            if (o.Base == -2)
            {
                U8((byte)(((reg & 7) << 3) | 5)); int p = ReserveI32(); AddRelFixup(o.Label, p, o.Disp); return;
            }
            if (o.Base < 0)
            {
                U8((byte)(((reg & 7) << 3) | 4));
                U8((byte)((ScaleBits(o.Scale) << 6) | ((o.Index & 7) << 3) | 5));
                I32(o.Disp); return;
            }
            int bl = o.Base & 7;
            bool sib = o.Index >= 0 || bl == 4;
            int mod;
            if (o.Disp == 0 && bl != 5) mod = 0;
            else if (o.Disp >= sbyte.MinValue && o.Disp <= sbyte.MaxValue) mod = 1;
            else mod = 2;
            U8((byte)((mod << 6) | ((reg & 7) << 3) | (sib ? 4 : bl)));
            if (sib)
            {
                int idx = o.Index < 0 ? 4 : (o.Index & 7);
                U8((byte)((ScaleBits(o.Scale) << 6) | (idx << 3) | bl));
            }
            if (mod == 1) U8(unchecked((byte)(sbyte)o.Disp));
            else if (mod == 2 || (mod == 0 && bl == 5)) I32(o.Disp);
        }
        private void RexRm(bool w, int regField, O o, bool force = false)
        {
            if (o.Kind == K.Reg || o.Kind == K.Xmm) Rex(w, regField, -1, EncReg(o), force);
            else if (o.Kind == K.Mem) Rex(w, regField, o.Index, o.Base >= 0 ? o.Base : -1, force);
            else throw new InvalidOperationException("Expected x64 r/m operand");
        }

        private static int JccCode(Op op) => op switch
        {
            Op.Jo or Op.Cmovo or Op.Seto => 0, Op.Jno or Op.Cmovno or Op.Setno => 1,
            Op.Jb or Op.Cmovb or Op.Setb => 2, Op.Jae or Op.Cmovae or Op.Setae => 3,
            Op.Je or Op.Cmove or Op.Sete => 4, Op.Jne or Op.Cmovne or Op.Setne => 5,
            Op.Jbe or Op.Cmovbe or Op.Setbe => 6, Op.Ja or Op.Cmova or Op.Seta => 7,
            Op.Js or Op.Cmovs or Op.Sets => 8, Op.Jns or Op.Cmovns or Op.Setns => 9,
            Op.Jp or Op.Cmovp or Op.Setp => 10, Op.Jnp or Op.Cmovnp or Op.Setnp => 11,
            Op.Jl or Op.Cmovl or Op.Setl => 12, Op.Jge or Op.Cmovge or Op.Setge => 13,
            Op.Jle or Op.Cmovle or Op.Setle => 14, Op.Jg or Op.Cmovg or Op.Setg => 15,
            _ => throw new InvalidOperationException("Not a condition-code op: " + op),
        };

        internal void I(Op op) => Emit(op, default, default, default, 0);
        internal void I(Op op, O a) => Emit(op, a, default, default, 1);
        internal void I(Op op, O a, O b) => Emit(op, a, b, default, 2);
        internal void I(Op op, O a, O b, O c) => Emit(op, a, b, c, 3);

        private void Emit(Op op, O a, O b, O c, int n)
        {
            if (op == Op.Ret) { U8(0xC3); return; }
            if (op == Op.Call) { U8(0xE8); int p = ReserveI32(); AddRelFixup(a.Label, p); return; }
            if (op == Op.Jmp)
            {
                if (a.Kind == K.Label) { U8(0xE9); int p = ReserveI32(); AddRelFixup(a.Label, p); return; }
                if (a.Kind == K.Reg) { Rex(false, -1, -1, a.Reg); U8(0xFF); ModRmReg(4, a.Reg); return; }
            }
            if ((int)op >= (int)Op.Jo && (int)op <= (int)Op.Jg)
            {
                U8(0x0F); U8((byte)(0x80 + JccCode(op))); int p = ReserveI32(); AddRelFixup(a.Label, p); return;
            }
            if (op == Op.Push || op == Op.Pop)
            {
                if (a.Reg >= 8) U8(0x41); U8((byte)((op == Op.Push ? 0x50 : 0x58) + (a.Reg & 7))); return;
            }
            if (op == Op.Mov || op == Op.MovAbs)
            {
                if (a.Kind == K.Reg && b.Kind == K.Reg)
                {
                    if (a.Width == 16) U8(0x66);
                    Rex(a.Width == 64, EncReg(b), -1, EncReg(a), a.Width == 8 && !a.IsHigh8 && !b.IsHigh8 && (a.Reg >= 4 || b.Reg >= 4));
                    U8((byte)(a.Width == 8 ? 0x88 : 0x89)); ModRmReg(EncReg(b), EncReg(a)); return;
                }
                if (a.Kind == K.Reg && b.Kind == K.Mem)
                {
                    if (a.Width == 16) U8(0x66);
                    RexRm(a.Width == 64, EncReg(a), b, a.Width == 8 && !a.IsHigh8 && a.Reg >= 4);
                    U8((byte)(a.Width == 8 ? 0x8A : 0x8B)); ModRm(EncReg(a), b); return;
                }
                if (a.Kind == K.Mem && b.Kind == K.Reg)
                {
                    if (a.Width == 16) U8(0x66);
                    RexRm(b.Width == 64, EncReg(b), a, b.Width == 8 && !b.IsHigh8 && b.Reg >= 4);
                    U8((byte)(a.Width == 8 ? 0x88 : 0x89)); ModRm(EncReg(b), a); return;
                }
                if (a.Kind == K.Reg && b.Kind == K.Imm)
                {
                    if (a.Width == 64 && op == Op.MovAbs) { Rex(true, -1, -1, a.Reg); U8((byte)(0xB8 + (a.Reg & 7))); I64(b.Imm); return; }
                    if (a.Width == 64)
                    {
                        if (b.Imm >= int.MinValue && b.Imm <= int.MaxValue) { Rex(true, -1, -1, a.Reg); U8(0xC7); ModRmReg(0, a.Reg); I32((int)b.Imm); return; }
                        Rex(true, -1, -1, a.Reg); U8((byte)(0xB8 + (a.Reg & 7))); I64(b.Imm); return;
                    }
                    if (a.Width == 32) { if (a.Reg >= 8) U8(0x41); U8((byte)(0xB8 + (a.Reg & 7))); I32((int)b.Imm); return; }
                    if (a.Width == 16) { U8(0x66); if (a.Reg >= 8) U8(0x41); U8((byte)(0xB8 + (a.Reg & 7))); U16((ushort)b.Imm); return; }
                    if (a.Width == 8)
                    {
                        Rex(false, -1, -1, a.Reg, a.Reg >= 4 && !a.IsHigh8);
                        U8((byte)(0xB0 + (a.IsHigh8 ? ((a.Reg + 4) & 7) : (a.Reg & 7)))); U8((byte)b.Imm); return;
                    }
                }
                if (a.Kind == K.Mem && b.Kind == K.Imm)
                {
                    if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, 0, a);
                    if (a.Width == 8) { U8(0xC6); ModRm(0, a); U8((byte)b.Imm); return; }
                    U8(0xC7); ModRm(0, a); if (a.Width == 16) U16((ushort)b.Imm); else I32((int)b.Imm); return;
                }
            }
            if (op == Op.Lea)
            {
                RexRm(a.Width == 64, a.Reg, b); U8(0x8D); ModRm(a.Reg, b); return;
            }
            if (op == Op.Movzx || op == Op.Movsx)
            {
                int movExtendOpcode = op == Op.Movzx ? (b.Width == 8 ? 0xB6 : 0xB7) : (b.Width == 8 ? 0xBE : 0xBF);
                if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, a.Reg, b, b.Width == 8 && b.Kind == K.Reg && b.Reg >= 4 && !b.IsHigh8);
                U8(0x0F); U8((byte)movExtendOpcode); ModRm(a.Reg, b); return;
            }
            if (op == Op.Movsxd) { RexRm(true, a.Reg, b); U8(0x63); ModRm(a.Reg, b); return; }
            if (op == Op.Cdqe) { U8(0x48); U8(0x98); return; }
            if (op == Op.Cwde) { U8(0x98); return; }
            if (op == Op.Bswap) { Rex(a.Width == 64, -1, -1, a.Reg); U8(0x0F); U8((byte)(0xC8 + (a.Reg & 7))); return; }

            if (op is Op.Add or Op.Or or Op.Adc or Op.Sbb or Op.And or Op.Sub or Op.Xor or Op.Cmp)
            {
                int store = op switch { Op.Add => 0x01, Op.Or => 0x09, Op.Adc => 0x11, Op.Sbb => 0x19, Op.And => 0x21, Op.Sub => 0x29, Op.Xor => 0x31, _ => 0x39 };
                int load = store + 2;
                int ext = op switch { Op.Add => 0, Op.Or => 1, Op.Adc => 2, Op.Sbb => 3, Op.And => 4, Op.Sub => 5, Op.Xor => 6, _ => 7 };
                if (b.Kind == K.Imm)
                {
                    if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, ext, a, a.Width == 8 && a.Kind == K.Reg && !a.IsHigh8 && a.Reg >= 4);
                    if (a.Width == 8) { U8(0x80); ModRm(ext, a); U8((byte)b.Imm); return; }
                    if (b.Imm >= sbyte.MinValue && b.Imm <= sbyte.MaxValue) { U8(0x83); ModRm(ext, a); U8(unchecked((byte)(sbyte)b.Imm)); return; }
                    U8(0x81); ModRm(ext, a); if (a.Width == 16) U16((ushort)b.Imm); else I32((int)b.Imm); return;
                }
                if (a.Kind == K.Reg && b.Kind == K.Reg)
                {
                    if (a.Width == 16) U8(0x66);
                    Rex(a.Width == 64, EncReg(b), -1, EncReg(a), a.Width == 8 && !a.IsHigh8 && !b.IsHigh8 && (a.Reg >= 4 || b.Reg >= 4));
                    U8((byte)(a.Width == 8 ? store - 1 : store)); ModRmReg(EncReg(b), EncReg(a)); return;
                }
                if (a.Kind == K.Reg && b.Kind == K.Mem)
                {
                    if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, EncReg(a), b, a.Width == 8 && !a.IsHigh8 && a.Reg >= 4);
                    U8((byte)(a.Width == 8 ? load - 1 : load)); ModRm(EncReg(a), b); return;
                }
                if (a.Kind == K.Mem && b.Kind == K.Reg)
                {
                    if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, EncReg(b), a, a.Width == 8 && !b.IsHigh8 && b.Reg >= 4);
                    U8((byte)(a.Width == 8 ? store - 1 : store)); ModRm(EncReg(b), a); return;
                }
            }
            if (op == Op.Test)
            {
                if (b.Kind == K.Imm)
                {
                    if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, 0, a, a.Width == 8 && a.Kind == K.Reg && !a.IsHigh8 && a.Reg >= 4);
                    if (a.Width == 8) { U8(0xF6); ModRm(0, a); U8((byte)b.Imm); }
                    else { U8(0xF7); ModRm(0, a); if (a.Width == 16) U16((ushort)b.Imm); else I32((int)b.Imm); }
                    return;
                }
                if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, EncReg(b), a, a.Width == 8 && !b.IsHigh8 && !(a.Kind == K.Reg && a.IsHigh8) && (b.Reg >= 4 || (a.Kind == K.Reg && a.Reg >= 4)));
                U8((byte)(a.Width == 8 ? 0x84 : 0x85)); ModRm(EncReg(b), a); return;
            }
            if (op is Op.Inc or Op.Dec or Op.Not or Op.Neg)
            {
                int ext = op switch { Op.Inc => 0, Op.Dec => 1, Op.Not => 2, _ => 3 };
                if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, ext, a, a.Width == 8 && a.Kind == K.Reg && !a.IsHigh8 && a.Reg >= 4);
                U8((byte)(op is Op.Inc or Op.Dec ? (a.Width == 8 ? 0xFE : 0xFF) : (a.Width == 8 ? 0xF6 : 0xF7))); ModRm(ext, a); return;
            }
            if (op is Op.Shl or Op.Shr or Op.Sar or Op.Rol)
            {
                int ext = op switch { Op.Rol => 0, Op.Shl => 4, Op.Shr => 5, _ => 7 };
                if (a.Width == 16) U8(0x66); RexRm(a.Width == 64, ext, a);
                if (n == 1) { U8((byte)(a.Width == 8 ? 0xD0 : 0xD1)); ModRm(ext, a); return; }
                if (b.Kind == K.Imm)
                {
                    if (b.Imm == 1) { U8((byte)(a.Width == 8 ? 0xD0 : 0xD1)); ModRm(ext, a); return; }
                    U8((byte)(a.Width == 8 ? 0xC0 : 0xC1)); ModRm(ext, a); U8((byte)b.Imm); return;
                }
                U8((byte)(a.Width == 8 ? 0xD2 : 0xD3)); ModRm(ext, a); return;
            }
            if (op == Op.Imul)
            {
                if (n == 2) { RexRm(a.Width == 64, a.Reg, b); U8(0x0F); U8(0xAF); ModRm(a.Reg, b); return; }
                RexRm(a.Width == 64, a.Reg, b); U8(0x69); ModRm(a.Reg, b); I32((int)c.Imm); return;
            }
            if (op == Op.Bt)
            {
                if (b.Kind == K.Reg) { RexRm(a.Width == 64, b.Reg, a); U8(0x0F); U8(0xA3); ModRm(b.Reg, a); return; }
                RexRm(a.Width == 64, 4, a); U8(0x0F); U8(0xBA); ModRm(4, a); U8((byte)b.Imm); return;
            }
            if ((int)op >= (int)Op.Cmovo && (int)op <= (int)Op.Cmovg)
            {
                RexRm(a.Width == 64, a.Reg, b); U8(0x0F); U8((byte)(0x40 + JccCode(op))); ModRm(a.Reg, b); return;
            }
            if ((int)op >= (int)Op.Seto && (int)op <= (int)Op.Setg)
            {
                RexRm(false, 0, a, a.Kind == K.Reg && !a.IsHigh8 && a.Reg >= 4); U8(0x0F); U8((byte)(0x90 + JccCode(op))); ModRm(0, a); return;
            }

            if (op is Op.Movdqa or Op.Movdqu or Op.Movups or Op.Movaps)
            {
                byte prefix = op switch { Op.Movdqa => 0x66, Op.Movdqu => 0xF3, _ => 0 };
                byte load = op switch { Op.Movdqa => 0x6F, Op.Movdqu => 0x6F, Op.Movups => 0x10, _ => 0x28 };
                byte store = op switch { Op.Movdqa => 0x7F, Op.Movdqu => 0x7F, Op.Movups => 0x11, _ => 0x29 };
                if (a.Kind == K.Xmm) SseRm(prefix, load, a.Reg, b);
                else { if (prefix != 0) U8(prefix); RexRm(false, b.Reg, a); U8(0x0F); U8(store); ModRm(b.Reg, a); }
                return;
            }

            if (op == Op.Movss)
            {
                if (a.Kind == K.Xmm) SseRm(0xF3, 0x10, a.Reg, b);
                else { U8(0xF3); RexRm(false, b.Reg, a); U8(0x0F); U8(0x11); ModRm(b.Reg, a); }
                return;
            }

            if (TrySseBinary(op, out byte pre, out byte sseOpcode)) { SseRm(pre, sseOpcode, a.Reg, b); return; }
            if (op is Op.Pshufd or Op.Pshuflw or Op.Pshufhw)
            {
                byte pre2 = op == Op.Pshufd ? (byte)0x66 : op == Op.Pshuflw ? (byte)0xF2 : (byte)0xF3;
                SseRm(pre2, 0x70, a.Reg, b); U8((byte)c.Imm); return;
            }
            if (op is Op.Pslld or Op.Psrld or Op.Psrad)
            {
                if (b.Kind == K.Xmm) { SseRm(0x66, op == Op.Pslld ? (byte)0xF2 : op == Op.Psrld ? (byte)0xD2 : (byte)0xE2, a.Reg, b); return; }
                int ext = op == Op.Pslld ? 6 : op == Op.Psrld ? 2 : 4;
                U8(0x66); if (a.Reg >= 8) U8(0x41); U8(0x0F); U8(0x72); ModRmReg(ext, a.Reg); U8((byte)b.Imm); return;
            }
            if (op == Op.Movd)
            {
                if (a.Kind == K.Xmm)
                {
                    U8(0x66); RexRm(false, a.Reg, b); U8(0x0F); U8(0x6E); ModRm(a.Reg, b); return;
                }
                U8(0x66); RexRm(false, b.Reg, a); U8(0x0F); U8(0x7E); ModRm(b.Reg, a); return;
            }
            if (op == Op.Movq)
            {
                if (a.Kind == K.Xmm)
                {
                    if (b.Kind == K.Reg)
                    {
                        U8(0x66); RexRm(true, a.Reg, b); U8(0x0F); U8(0x6E); ModRm(a.Reg, b); return;
                    }
                    SseRm(0xF3, 0x7E, a.Reg, b); return;
                }
                if (a.Kind == K.Reg)
                {
                    U8(0x66); RexRm(true, b.Reg, a); U8(0x0F); U8(0x7E); ModRm(b.Reg, a); return;
                }
                U8(0x66); RexRm(false, b.Reg, a); U8(0x0F); U8(0xD6); ModRm(b.Reg, a); return;
            }
            throw new InvalidOperationException("Unsupported IPU x64 emitter operation: " + op);
        }

        private void SseRm(byte prefix, byte opcode, int dst, O src)
        {
            if (prefix != 0) U8(prefix); RexRm(false, dst, src); U8(0x0F); U8(opcode); ModRm(dst, src);
        }
        private static bool TrySseBinary(Op op, out byte prefix, out byte opcode)
        {
            prefix = 0x66;
            opcode = op switch
            {
                Op.Paddd => 0xFE, Op.Psubd => 0xFA, Op.Psubb => 0xF8,
                Op.Pand => 0xDB, Op.Pandn => 0xDF, Op.Por => 0xEB, Op.Pxor => 0xEF,
                Op.Pcmpeqd => 0x76, Op.Pcmpgtd => 0x66,
                Op.Punpcklbw => 0x60, Op.Punpckhbw => 0x68, Op.Punpcklwd => 0x61, Op.Punpckhwd => 0x69,
                Op.Punpckldq => 0x62, Op.Punpckhdq => 0x6A, Op.Punpcklqdq => 0x6C, Op.Punpckhqdq => 0x6D,
                Op.Pmaddwd => 0xF5, Op.Pmuludq => 0xF4, Op.Pmullw => 0xD5, Op.Pmulhuw => 0xE4,
                Op.Pminsw => 0xEA, Op.Pmaxsw => 0xEE,
                Op.Packssdw => 0x6B, Op.Packsswb => 0x63, Op.Packuswb => 0x67,
                Op.Xorps => 0x57, Op.Andps => 0x54, Op.Andnps => 0x55, Op.Orps => 0x56,
                _ => 0,
            };
            if (op is Op.Xorps or Op.Andps or Op.Andnps or Op.Orps) prefix = 0;
            return opcode != 0;
        }
    }
}
