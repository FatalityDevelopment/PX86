namespace PX86.XBOXEmulator.DSP;

internal sealed partial class X64DSPEmitter
{
    internal const int RAX = 0, RCX = 1, RDX = 2, RBX = 3, RSP = 4, RBP = 5, RSI = 6, RDI = 7, R8 = 8, R9 = 9, R10 = 10, R11 = 11, R12 = 12, R13 = 13, R14 = 14, R15 = 15;

    private void Raw(int value)
    {
        if (Length == code.Length) Array.Resize(ref code, code.Length * 2);
        code[Length++] = (byte)value;
    }
    internal void Raw32(int value)
    {
        Raw(value); Raw(value >> 8); Raw(value >> 16); Raw(value >> 24);
    }
    private void Opcode(int op, int reg, int index, int rm, bool wide)
    {
        int rex = 0x40 | (wide ? 8 : 0) | (reg >> 3) << 2 | (index >> 3) << 1 | rm >> 3;
        if (rex != 0x40) Raw(rex);
        if (op > 0xFF) Raw(0x0F);
        Raw(op);
    }
    // Opcodes above 0xFF are the 0F page.
    internal void Op(int op, int reg, int rm, bool wide = true)
    {
        Opcode(op, reg, 0, rm, wide); Raw(0xC0 | (reg & 7) << 3 | rm & 7);
    }
    internal void OpMem(int op, int reg, int from, int displacement, bool wide = false)
    {
        Opcode(op, reg, 0, from, wide);
        bool small = displacement is >= -128 and <= 127;
        Raw((small ? 0x40 : 0x80) | (reg & 7) << 3 | from & 7);
        if ((from & 7) == 4) Raw(0x24);
        if (small) Raw(displacement); else Raw32(displacement);
    }
    // [from + RAX * 4]
    internal void OpIndexed(int op, int reg, int from)
    {
        Opcode(op, reg, 0, from, false); Raw(0x44 | (reg & 7) << 3); Raw(0x80 | from & 7); Raw(0);
    }
    // LEA target,[from + index * scale]
    internal void LeaScaled(int target, int from, int index, int shift)
    {
        Opcode(0x8D, target, index, from, false); Raw(0x44 | (target & 7) << 3); Raw(shift << 6 | (index & 7) << 3 | from & 7); Raw(0);
    }
    // Group 81/83: ADD 0, OR 1, AND 4, SUB 5, CMP 7.
    internal void OpImm(int kind, int rm, int value, bool wide)
    {
        bool small = value is >= -128 and <= 127;
        Opcode(small ? 0x83 : 0x81, 0, 0, rm, wide); Raw(0xC0 | kind << 3 | rm & 7);
        if (small) Raw(value); else Raw32(value);
    }
    internal void OpMemImm(int kind, int from, int displacement, int value)
    {
        bool small = value is >= -128 and <= 127;
        OpMem(small ? 0x83 : 0x81, kind, from, displacement);
        if (small) Raw(value); else Raw32(value);
    }
    internal void MoveMemImm(int from, int displacement, int value) { OpMem(0xC7, 0, from, displacement); Raw32(value); }
    internal void TestMemImm(int from, int displacement, int value) { OpMem(0xF7, 0, from, displacement); Raw32(value); }
    internal void TestImm(int rm, int value) { Opcode(0xF7, 0, 0, rm, false); Raw(0xC0 | rm & 7); Raw32(value); }
    // SHL 4, SHR 5, SAR 7.
    internal void Shift(int kind, int rm, int count, bool wide = true)
    {
        Opcode(0xC1, 0, 0, rm, wide); Raw(0xC0 | kind << 3 | rm & 7); Raw(count);
    }
    internal void NegateHost(int rm) { Opcode(0xF7, 0, 0, rm, true); Raw(0xD8 | rm & 7); }
    internal void ClearBit(int rm, int bit) { Opcode(0x1BA, 0, 0, rm, true); Raw(0xF0 | rm & 7); Raw(bit); }
    internal void MoveImm(int target, long value)
    {
        if (value is >= 0 and <= uint.MaxValue) { if (target > 7) Raw(0x41); Raw(0xB8 | target & 7); Raw32((int)value); }
        else if (value == (int)value) { Opcode(0xC7, 0, 0, target, true); Raw(0xC0 | target & 7); Raw32((int)value); }
        else { Raw(target > 7 ? 0x49 : 0x48); Raw(0xB8 | target & 7); Raw32((int)value); Raw32((int)(value >> 32)); }
    }
    internal int BranchIf(int condition) { Raw(0x0F); Raw(0x80 | condition); Raw32(0); return Length - 4; }
    internal int Branch() { Raw(0xE9); Raw32(0); return Length - 4; }
}
