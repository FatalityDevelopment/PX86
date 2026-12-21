using System;
using System.Text;

namespace PX86
{
    public static partial class M68000
    {
        public static string SelfTest()
        {
            StringBuilder errors = new();
            for (int opcode = 0; opcode < 65536; opcode++)
            {
                int index = Fetch((ushort)opcode, out DecodeEntry layout);
                if (index < 0)
                    continue;
                if (index >= InstructionCount || layout.Width < 2 || layout.Width > 10 || (layout.Width & 1) != 0)
                {
                    errors.AppendLine($"Table mismatch: {opcode:X4}");
                    continue;
                }
                UInt128 bits = (UInt128)(uint)opcode << ((layout.Width - 2) * 8);
                int form = FormTable[opcode >> 8][opcode & 255];
                if (form >= Instructions[index].Syntaxes.Length)
                {
                    errors.AppendLine($"Syntax index mismatch: {opcode:X4}");
                    continue;
                }
                AssemblyForm syntax = Instructions[index].Syntaxes[form];
                if (syntax.Length != layout.Width || (bits & syntax.u128Mask) != syntax.u128Value)
                    errors.AppendLine($"Syntax mismatch: {opcode:X4}");
                FetchRegs(bits, index, in layout, out ICacheEntry instruction);
                if (instruction.Index != index || instruction.Form != layout.Form || instruction.Width != layout.Width || instruction.Raw128 != bits)
                    errors.AppendLine($"Cache mismatch: {opcode:X4}");
            }
            (byte[] Bytes, string Text)[] cases =
            [
                ([0x4E, 0x71], "nop"),
                ([0x70, 0xFF], "moveq #-$1,d0"),
                ([0x20, 0x3C, 0x12, 0x34, 0x56, 0x78], "move.l #$12345678,d0"),
                ([0x33, 0xFC, 0x12, 0x34, 0x00, 0xFF, 0x00, 0x00], "move.w #$1234,($00ff0000).l"),
                ([0x23, 0xF9, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0], "move.l ($12345678).l,($9abcdef0).l"),
            ];
            Span<byte> encoded = stackalloc byte[10];
            foreach (var test in cases)
            {
                string text = Disassemble(test.Bytes, 0);
                if (text != test.Text)
                    errors.AppendLine($"Disassembly: {Convert.ToHexString(test.Bytes)} = {text}, expected {test.Text}");
                int width = Assemble(test.Text, encoded);
                if (width != test.Bytes.Length || !encoded[..width].SequenceEqual(test.Bytes))
                    errors.AppendLine($"Assembly: {test.Text}");
            }
            int moveIndex = Fetch(0x23F9, out DecodeEntry moveLayout);
            UInt128 moveBits = ((UInt128)0x23F9u << 64) | 0x123456789ABCDEF0UL;
            FetchRegs(moveBits, moveIndex, in moveLayout, out ICacheEntry move);
            if (moveIndex != OpIndexes.ASM_MOVE || move.Form != 4 || move.Width != 10 ||
                move.Reg0 != 57u || move.Reg1 != 0x12345678u || move.Reg2 != 15u || move.Reg3 != 0x9ABCDEF0u)
                errors.AppendLine("MOVE.L absolute-long operand cache mismatch");

            if (Fetch(0xA000, out _) != OpIndexes.ASM_LINEA || Fetch(0xF000, out _) != OpIndexes.ASM_LINEF)
                errors.AppendLine("Reserved line A/F opcode mismatch");

            return errors.ToString();
        }
    }
}
