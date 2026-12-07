using System;
using System.Collections.Generic;

namespace PX86.GCEmulator.DSP
{
    // DSP direct machine-code emitter. This is byte-level x86-64 emission,
    // not DynamicMethod, ILGenerator, or an interpreter callback table.
    public sealed partial class X64DspEmitter
    {
        // Host-only emission bytes. The compiler supplies its reusable buffers;
        // chain initialization owns a separate buffer until publication.
        private byte[] code;
        private int length;
        public X64DspEmitter(byte[]? storage = null) { code = storage ?? new byte[2048]; }
        public int Length => length;
        public ReadOnlySpan<byte> Code => code.AsSpan(0, length);
        public void Byte(byte value)
        {
            if (length == code.Length) Array.Resize(ref code, code.Length * 2);
            code[length++] = value;
        }
        public void Bytes(params ReadOnlySpan<byte> values)
        {
            if (values.Length > code.Length - length)
                Array.Resize(ref code, Math.Max(code.Length * 2, length + values.Length));
            values.CopyTo(code.AsSpan(length));
            length += values.Length;
        }
        public void Word(int value) { Byte((byte)value); Byte((byte)(value >> 8)); }
        public void Dword(int value)
        {
            if (code.Length - length < 4) Array.Resize(ref code, code.Length * 2);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(length), value);
            length += 4;
        }
        public void Qword(long value) { Dword((int)value); Dword((int)(value >> 32)); }
        public int Jmp()
        {
            Byte(0xE9); int offset = Length; Dword(0); return offset;
        }
        public int Jcc(int condition)
        {
            Bytes(0x0F, (byte)(0x80 + condition));
            int offset = Length; Dword(0); return offset;
        }
        public void Patch(int operandOffset, int targetOffset)
        {
            int relative = targetOffset - operandOffset - 4;
            for (int i = 0; i < 4; i++) code[operandOffset + i] = (byte)(relative >> (i * 8));
        }

        // Encoding primitives share exactly the same x64 addressing rules for
        // all primary and parallel DSP opcodes. Only volatile x64 registers are
        // used for individual DSP instructions; the native chain owns the frame.
        private void Rex(bool w, int r = 0, int x = 0, int b = 0)
        {
            byte rex = (byte)(0x40 | (w ? 8 : 0) | ((r >> 3 & 1) << 2) |
                ((x >> 3 & 1) << 1) | (b >> 3 & 1));
            if (rex != 0x40) Byte(rex);
        }
        private void Modrm(int mode, int reg, int rm)
            => Byte((byte)((mode << 6) | ((reg & 7) << 3) | (rm & 7)));
        private void MemoryModrm(int reg, int baseReg, int displacement)
        {
            // disp8 whenever possible; 32-bit displacement otherwise.
            bool small = displacement >= sbyte.MinValue && displacement <= sbyte.MaxValue;
            int mode = small ? 1 : 2;
            int rm = (baseReg & 7) == 4 ? 4 : baseReg & 7;
            Modrm(mode, reg, rm);
            if (rm == 4) Byte((byte)(0x20 | (baseReg & 7)));
            if (small) Byte((byte)displacement); else Dword(displacement);
        }
        private void RegReg(byte opcode, int dst, int src, bool wide = false)
        {
            Rex(wide, dst, 0, src);
            Byte(opcode); Modrm(3, dst, src);
        }
        private void RegMemory(byte opcode, int dst, int baseReg, int disp, bool wide = false)
        {
            Rex(wide, dst, 0, baseReg);
            Byte(opcode); MemoryModrm(dst, baseReg, disp);
        }
        private void MemoryReg(byte opcode, int baseReg, int disp, int src, bool wide = false)
        {
            Rex(wide, src, 0, baseReg);
            Byte(opcode); MemoryModrm(src, baseReg, disp);
        }
        // WR0..WR3 (DSP registers 8..11) are known to be 0xFFFF in this
        // variant (checked at entry): AR steps are plain 16-bit adds. Any
        // store into those registers makes them unknown again.
        internal bool WrapKnown;
        private void NoteWrite(int baseReg, int disp, int width)
        {
            if (baseReg == 12 && WrapKnown && disp < 24 && 16 < disp + width) WrapKnown = false;
            if (baseReg != 12 || cachedAccumulators == 0) return;
            // PRODL..PRODM2 (registers 20..23): the product is no longer the
            // block's own normalized store.
            if (disp < 48 && 40 < disp + width) cachedAccumulators &= ~ProductNormalized;
            for (int ac = 0; ac < 2; ac++)
            {
                int high = (16 + ac) * 2, low = (28 + ac) * 2, middle = (30 + ac) * 2;
                if ((disp < high + 2 && high < disp + width) ||
                    (disp < low + 2 && low < disp + width) ||
                    (disp < middle + 2 && middle < disp + width))
                    cachedAccumulators &= ~(1u << ac);
            }
        }
        public void Cmp64MinusOneMemory(int baseReg, int disp)
        {
            Rex(true, 0, 0, baseReg);
            Byte(0x83); MemoryModrm(7, baseReg, disp); Byte(0xFF);
        }
        // add/sub/inc/dec word [R12 + register*2]
        private void StepRegister16(int register, int kind, int stepRegister)
        {
            SRAccess(12, register * 2, 2, 0xFFFF, false);
            NoteWrite(12, register * 2, 2);
            if (kind is 0 or 1)
            {
                Byte(0x66); Rex(false, 0, 0, 12);
                Byte(0xFF); MemoryModrm(kind, 12, register * 2);
                return;
            }
            Load16(0, 12, stepRegister * 2);
            Byte(0x66); MemoryReg(kind == 2 ? (byte)0x01 : (byte)0x29, 12, register * 2, 0);
        }
        public void Mov32(int dst, int src) => RegReg(0x8B, dst, src);
        public void Mov64(int dst, int src) => RegReg(0x8B, dst, src, true);
        // MOVSXD r64,r32. Unlike a SHL/SAR pair, this neither needs a
        // second temporary nor changes the architectural result.
        public void SignExtend32To64(int dst, int src)
        {
            Rex(true, dst, 0, src);
            Byte(0x63); Modrm(3, dst, src);
        }
        public void Load32(int dst, int baseReg, int disp) { SRAccess(baseReg, disp, 4, 0xFFFF, false); RegMemory(0x8B, dst, baseReg, disp); }
        public void Load64(int dst, int baseReg, int disp) { SRAccess(baseReg, disp, 8, 0xFFFF, false); RegMemory(0x8B, dst, baseReg, disp, true); }
        public void Store32(int baseReg, int disp, int src) { SRAccess(baseReg, disp, 4, 0xFFFF, disp <= DSP.SR * 2); NoteWrite(baseReg, disp, 4); MemoryReg(0x89, baseReg, disp, src); }
        public void Store64(int baseReg, int disp, int src) { SRAccess(baseReg, disp, 8, 0xFFFF, disp <= DSP.SR * 2); NoteWrite(baseReg, disp, 8); MemoryReg(0x89, baseReg, disp, src, true); }
        // Compare the hardware-loop endpoint in pinned DSP registers directly.
        // A DSP instruction always retires exactly one cycle. Increment the
        // 64-bit runtime counter in place instead of loading, adding and storing.
        public void Inc64Memory(int baseReg, int displacement)
        {
            SRAccess(baseReg, displacement, 8, 0xFFFF, false);
            NoteWrite(baseReg, displacement, 8);
            Rex(true, 0, 0, baseReg);
            Byte(0xFF);
            MemoryModrm(0, baseReg, displacement);
        }
        // Fold a consecutive run of safe guest DSP instructions into one
        // exact cycle retirement. Small immediates use ADD qword [mem], imm8.
        public void Add64ImmediateMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 8, 0xFFFF, false);
            NoteWrite(baseReg, displacement, 8);
            if (value == 0) return;
            Rex(true, 0, 0, baseReg);
            if (value <= sbyte.MaxValue)
            {
                Byte(0x83); MemoryModrm(0, baseReg, displacement); Byte((byte)value);
            }
            else
            {
                Byte(0x81); MemoryModrm(0, baseReg, displacement); Dword(value);
            }
        }
        public void Cmp16ImmMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 2, 0xFFFF, false);
            Byte(0x66);
            Rex(false, 0, 0, baseReg);
            Byte(0x81);
            MemoryModrm(7, baseReg, displacement);
            Word(value);
        }
        // Direct memory tests avoid materializing unchanged flags and data
        // in EAX at every native DSP instruction boundary.
        public void Cmp32ZeroMemory(int baseReg, int displacement)
        {
            SRAccess(baseReg, displacement, 4, 0xFFFF, false);
            Rex(false, 0, 0, baseReg);
            Byte(0x83); MemoryModrm(7, baseReg, displacement); Byte(0);
        }
        public void Cmp8ZeroMemory(int baseReg, int displacement)
        {
            SRAccess(baseReg, displacement, 1, 0xFFFF, false);
            Rex(false, 0, 0, baseReg);
            Byte(0x80); MemoryModrm(7, baseReg, displacement); Byte(0);
        }
        public void Cmp8ImmMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 1, 0xFFFF, false);
            Rex(false, 0, 0, baseReg);
            Byte(0x80); MemoryModrm(7, baseReg, displacement); Byte((byte)value);
        }
        public void Or16ImmMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 2, value, false);
            NoteWrite(baseReg, displacement, 2);
            Byte(0x66); Rex(false, 0, 0, baseReg);
            Byte(0x81); MemoryModrm(1, baseReg, displacement); Word(value);
        }
        public void Add32ImmediateMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 4, 0xFFFF, false);
            NoteWrite(baseReg, displacement, 4);
            Rex(false, 0, 0, baseReg);
            Byte(0x81); MemoryModrm(0, baseReg, displacement); Dword(value);
        }
        public void And16ImmMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 2, ~value, false);
            NoteWrite(baseReg, displacement, 2);
            Byte(0x66); Rex(false, 0, 0, baseReg);
            Byte(0x81); MemoryModrm(4, baseReg, displacement); Word(value);
        }
        public void Xor16ImmMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 2, value, false);
            NoteWrite(baseReg, displacement, 2);
            Byte(0x66); Rex(false, 0, 0, baseReg);
            Byte(0x81); MemoryModrm(6, baseReg, displacement); Word(value);
        }
        public void Not16Memory(int baseReg, int displacement)
        {
            SRAccess(baseReg, displacement, 2, 0xFFFF, false);
            NoteWrite(baseReg, displacement, 2);
            Byte(0x66); Rex(false, 0, 0, baseReg);
            Byte(0xF7); MemoryModrm(2, baseReg, displacement);
        }
        public void And16RegMemory(int baseReg, int displacement, int source)
        {
            SRAccess(baseReg, displacement, 2, 0xFFFF, false);
            NoteWrite(baseReg, displacement, 2);
            Byte(0x66); MemoryReg(0x21, baseReg, displacement, source);
        }
        public void Or16RegMemory(int baseReg, int displacement, int source)
        {
            SRAccess(baseReg, displacement, 2, 0xFFFF, false);
            NoteWrite(baseReg, displacement, 2);
            Byte(0x66); MemoryReg(0x09, baseReg, displacement, source);
        }
        public void Xor16RegMemory(int baseReg, int displacement, int source)
        {
            SRAccess(baseReg, displacement, 2, 0xFFFF, false);
            NoteWrite(baseReg, displacement, 2);
            Byte(0x66); MemoryReg(0x31, baseReg, displacement, source);
        }
        public void Test16ImmMemory(int baseReg, int displacement, int value)
        {
            SRAccess(baseReg, displacement, 2, value, false);
            Byte(0x66); Rex(false, 0, 0, baseReg);
            Byte(0xF7); MemoryModrm(0, baseReg, displacement); Word(value);
        }
        public void Mov32Imm(int dst, int value)
        {
            Rex(false, 0, 0, dst);
            Byte((byte)(0xB8 + (dst & 7))); Dword(value);
        }
        public void Mov64Imm(int dst, long value)
        {
            Rex(true, 0, 0, dst);
            Byte((byte)(0xB8 + (dst & 7))); Qword(value);
        }
        public void Store32Imm(int baseReg, int disp, int value)
        {
            SRAccess(baseReg, disp, 4, 0xFFFF, disp <= DSP.SR * 2);
            NoteWrite(baseReg, disp, 4);
            Rex(false, 0, 0, baseReg);
            Byte(0xC7); MemoryModrm(0, baseReg, disp); Dword(value);
        }
        public void Store16Imm(int baseReg, int disp, int value)
        {
            SRAccess(baseReg, disp, 2, 0xFFFF, disp <= DSP.SR * 2);
            NoteWrite(baseReg, disp, 2);
            Byte(0x66); Rex(false, 0, 0, baseReg);
            Byte(0xC7); MemoryModrm(0, baseReg, disp); Word(value);
        }
        public void Load16(int dst, int baseReg, int disp, bool signed = false)
        {
            SRAccess(baseReg, disp, 2, 0xFFFF, false);
            Rex(false, dst, 0, baseReg);
            Bytes(0x0F, signed ? (byte)0xBF : (byte)0xB7);
            MemoryModrm(dst, baseReg, disp);
        }
        public void Load16Sx64(int dst, int baseReg, int disp)
        {
            SRAccess(baseReg, disp, 2, 0xFFFF, false);
            Rex(true, dst, 0, baseReg);
            Bytes(0x0F, 0xBF);
            MemoryModrm(dst, baseReg, disp);
        }
        public void Load8(int dst, int baseReg, int disp, bool signed = false)
        {
            SRAccess(baseReg, disp, 1, 0xFFFF, false);
            Rex(false, dst, 0, baseReg);
            Bytes(0x0F, signed ? (byte)0xBE : (byte)0xB6);
            MemoryModrm(dst, baseReg, disp);
        }
        public void Store16(int baseReg, int disp, int src)
        {
            SRAccess(baseReg, disp, 2, 0xFFFF, disp <= DSP.SR * 2);
            NoteWrite(baseReg, disp, 2);
            Byte(0x66); MemoryReg(0x89, baseReg, disp, src);
        }
        public void Store8(int baseReg, int disp, int src)
        {
            SRAccess(baseReg, disp, 1, 0xFFFF, true);
            NoteWrite(baseReg, disp, 1);
            Rex(false, src, 0, baseReg);
            Byte(0x88); MemoryModrm(src, baseReg, disp);
        }
        public void And32(int dst, int src) => RegReg(0x23, dst, src);
        public void Or32(int dst, int src) => RegReg(0x0B, dst, src);
        public void Xor32(int dst, int src) => RegReg(0x33, dst, src);
        public void Add32(int dst, int src) => RegReg(0x03, dst, src);
        public void Sub32(int dst, int src) => RegReg(0x2B, dst, src);
        public void Cmp32(int dst, int src) => RegReg(0x3B, dst, src);
        public void Add64(int dst, int src) => RegReg(0x03, dst, src, true);
        public void Sub64(int dst, int src) => RegReg(0x2B, dst, src, true);
        public void And64(int dst, int src) => RegReg(0x23, dst, src, true);
        public void Or64(int dst, int src) => RegReg(0x0B, dst, src, true);
        public void Xor64(int dst, int src) => RegReg(0x33, dst, src, true);
        public void Cmp64(int dst, int src) => RegReg(0x3B, dst, src, true);
        public void Cmp64Memory(int dst, int baseReg, int displacement)
        {
            SRAccess(baseReg, displacement, 8, 0xFFFF, false);
            RegMemory(0x3B, dst, baseReg, displacement, true);
        }
        private void GroupImmediate(int reg, int group, int immediate, bool wide)
        {
            Rex(wide, 0, 0, reg);
            if (immediate >= -128 && immediate <= 127)
            {
                Byte(0x83); Modrm(3, group, reg); Byte((byte)immediate);
            }
            else
            {
                Byte(0x81); Modrm(3, group, reg); Dword(immediate);
            }
        }
        public void AddImm(int reg, int value, bool wide = false) => GroupImmediate(reg, 0, value, wide);
        public void OrImm(int reg, int value, bool wide = false) => GroupImmediate(reg, 1, value, wide);
        public void AndImm(int reg, int value, bool wide = false) => GroupImmediate(reg, 4, value, wide);
        public void SubImm(int reg, int value, bool wide = false) => GroupImmediate(reg, 5, value, wide);
        public void XorImm(int reg, int value, bool wide = false) => GroupImmediate(reg, 6, value, wide);
        public void CmpImm(int reg, int value, bool wide = false) => GroupImmediate(reg, 7, value, wide);
        public void ShlImm(int reg, int shift, bool wide = false) => ShiftImm(reg, 4, shift, wide);
        public void ShrImm(int reg, int shift, bool wide = false) => ShiftImm(reg, 5, shift, wide);
        public void SarImm(int reg, int shift, bool wide = false) => ShiftImm(reg, 7, shift, wide);
        private void ShiftImm(int reg, int group, int shift, bool wide)
        {
            Rex(wide, 0, 0, reg);
            Byte(0xC1); Modrm(3, group, reg); Byte((byte)shift);
        }
        public void ShlCl(int reg, bool wide = false) => ShiftCl(reg, 4, wide);
        public void ShrCl(int reg, bool wide = false) => ShiftCl(reg, 5, wide);
        public void SarCl(int reg, bool wide = false) => ShiftCl(reg, 7, wide);
        private void ShiftCl(int reg, int group, bool wide)
        {
            Rex(wide, 0, 0, reg);
            Byte(0xD3); Modrm(3, group, reg);
        }
        public void Neg64(int reg) { Rex(true, 0, 0, reg); Byte(0xF7); Modrm(3, 3, reg); }
        public void Neg32(int reg) { Rex(false, 0, 0, reg); Byte(0xF7); Modrm(3, 3, reg); }
        public void Not32(int reg) { Rex(false, 0, 0, reg); Byte(0xF7); Modrm(3, 2, reg); }
        public void Imul32(int dst, int src)
        {
            Rex(false, dst, 0, src); Bytes(0x0F, 0xAF); Modrm(3, dst, src);
        }
        public void Imul64(int dst, int src)
        {
            Rex(true, dst, 0, src); Bytes(0x0F, 0xAF); Modrm(3, dst, src);
        }
        public void Setcc(int condition, int reg)
        {
            // All generated SETcc destinations are low bytes of volatile regs.
            Rex(false, 0, 0, reg);
            Bytes(0x0F, (byte)(0x90 + condition)); Modrm(3, 0, reg);
        }
        public void MovzxLow8(int dst, int src)
        {
            Rex(false, dst, 0, src); Bytes(0x0F, 0xB6); Modrm(3, dst, src);
        }
        public void Cmov32(int condition, int dst, int src)
        {
            Rex(false, dst, 0, src); Bytes(0x0F, (byte)(0x40 + condition)); Modrm(3, dst, src);
        }
        public void Test32(int dst, int src) { Rex(false, src, 0, dst); Byte(0x85); Modrm(3, src, dst); }
        public void TestImm(int reg, int mask)
        {
            Rex(false, 0, 0, reg); Byte(0xF7); Modrm(3, 0, reg); Dword(mask);
        }
        // Shared SIB encoding for indexed guest register, stack and DRAM
        // accesses. Almost all guest offsets are zero or fit in signed 8 bits.
        // A disp32 on EVERY indexed operation wastes four native-code bytes
        // and puts unnecessary pressure on the x86 instruction cache.
        private void IndexedModrm(int operand, int baseReg, int indexReg, int scale, int displacement)
        {
            int mode;
            if (displacement == 0 && (baseReg & 7) != 5) mode = 0;
            else if (displacement >= sbyte.MinValue && displacement <= sbyte.MaxValue) mode = 1;
            else mode = 2;
            Modrm(mode, operand, 4);
            Byte((byte)((scale << 6) | ((indexReg & 7) << 3) | (baseReg & 7)));
            if (mode == 1) Byte((byte)displacement);
            else if (mode == 2) Dword(displacement);
        }
        public void Load16Indexed(int dst, int baseReg, int indexReg, int scale, int displacement = 0)
        {
            SRIndexedAccess(baseReg);
            Rex(false, dst, indexReg, baseReg);
            Bytes(0x0F, 0xB7);
            IndexedModrm(dst, baseReg, indexReg, scale, displacement);
        }
        public void Load8Indexed(int dst, int baseReg, int indexReg, int scale, int displacement = 0)
        {
            SRIndexedAccess(baseReg);
            Rex(false, dst, indexReg, baseReg);
            Bytes(0x0F, 0xB6);
            IndexedModrm(dst, baseReg, indexReg, scale, displacement);
        }
        public void Store16Indexed(int baseReg, int indexReg, int scale, int src, int displacement = 0)
        {
            SRIndexedAccess(baseReg);
            if (baseReg == 12) WrapKnown = false;   // run-time register index
            Byte(0x66); Rex(false, src, indexReg, baseReg);
            Byte(0x89);
            IndexedModrm(src, baseReg, indexReg, scale, displacement);
        }
        public void Load32Indexed(int dst, int baseReg, int indexReg, int scale, int displacement = 0)
        {
            SRIndexedAccess(baseReg);
            Rex(false, dst, indexReg, baseReg);
            Byte(0x8B);
            IndexedModrm(dst, baseReg, indexReg, scale, displacement);
        }
        public void Store32Indexed(int baseReg, int indexReg, int scale, int src, int displacement = 0)
        {
            SRIndexedAccess(baseReg);
            if (baseReg == 12) WrapKnown = false;   // run-time register index
            Rex(false, src, indexReg, baseReg);
            Byte(0x89);
            IndexedModrm(src, baseReg, indexReg, scale, displacement);
        }
        public void ImulImm(int register, int value)
        {
            Rex(false, register, 0, register);
            Byte(0x69); Modrm(3, register, register); Dword(value);
        }
        public void StoreReg16(int number, int valueReg) => Store16(12, number * 2, valueReg);
        public void LoadReg16(int dstReg, int number, bool signed = false) => Load16(dstReg, 12, number * 2, signed);
        public void StoreReg32(int number, int valueReg) => Store32(12, number * 2, valueReg);
        public void PushNative(int reg) { Rex(false, 0, 0, reg); Byte((byte)(0x50 + (reg & 7))); }
        public void PopNative(int reg) { Rex(false, 0, 0, reg); Byte((byte)(0x58 + (reg & 7))); }
        public void Ret() => Byte(0xC3);
        public void JmpReg(int reg) { Rex(false, 0, 0, reg); Byte(0xFF); Modrm(3, 4, reg); }
        public void CallReg(int reg) { Rex(false, 0, 0, reg); Byte(0xFF); Modrm(3, 2, reg); }
    }
}
