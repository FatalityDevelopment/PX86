using System;
using System.Text;

namespace PX86
{
    public static partial class Z80
    {
        public static string SelfTest()
        {
            StringBuilder errors = new();
            for (int page = 0; page < OpcodeTable.Length; page++)
            {
                for (int opcode = 0; opcode < 256; opcode++)
                {
                    int index = Fetch(page, (byte)opcode, out DecodeEntry layout);
                    if (index < 0)
                        continue;
                    if (index >= InstructionCount || layout.Width < 1 || layout.Width > 4)
                    {
                        errors.AppendLine($"Table mismatch: {page}:{opcode:X2}");
                        continue;
                    }
                    byte prefix = page switch
                    {
                        1 => 0xCB, 2 => 0xED, 3 or 5 => 0xDD, 4 or 6 => 0xFD, _ => (byte)opcode
                    };
                    uint bits = page >= 5 ? (uint)(prefix | 0xCB << 8 | opcode << 24)
                        : page == 0 ? (uint)opcode : (uint)(prefix | opcode << 8);
                    int form = FormTable[page][opcode];
                    if (form >= Instructions[index].Syntaxes.Length)
                    {
                        errors.AppendLine($"Syntax index mismatch: {page}:{opcode:X2}");
                        continue;
                    }
                    AssemblyForm syntax = Instructions[index].Syntaxes[form];
                    if (syntax.Length != layout.Width || (bits & syntax.u32Mask) != syntax.u32Value)
                        errors.AppendLine($"Syntax mismatch: {page}:{opcode:X2}");
                    FetchRegs(bits, index, in layout, out ICacheEntry instruction);
                    if (instruction.Index != index || instruction.Form != layout.Form || instruction.Width != layout.Width || instruction.Raw32 != bits)
                        errors.AppendLine($"Cache mismatch: {page}:{opcode:X2}");
                }
            }
            (byte[] Bytes, string Text)[] cases =
            [
                ([0x00], "nop"),
                ([0x21, 0x34, 0x12], "ld hl,$1234"),
                ([0xCB, 0x7E], "bit 7,(hl)"),
                ([0xED, 0x4B, 0x34, 0x12], "ld bc,($1234)"),
                ([0xDD, 0x36, 0xFE, 0x42], "ld (ix-$2),$42"),
                ([0xFD, 0xCB, 0x05, 0x86], "res 0,(iy+$5)"),
            ];
            foreach (var test in cases)
            {
                string text = Disassemble(test.Bytes, 0);
                if (text != test.Text)
                    errors.AppendLine($"Disassembly: {Convert.ToHexString(test.Bytes)} = {text}, expected {test.Text}");
                uint encoded = Assemble(test.Text);
                uint expected = 0;
                for (int i = 0; i < test.Bytes.Length; i++)
                    expected |= (uint)test.Bytes[i] << (i * 8);
                if (encoded != expected)
                    errors.AppendLine($"Assembly: {test.Text}");
            }
            if (Disassemble([0xDD, 0xFD, 0x21, 0x34, 0x12], 0) != "ld iy,$1234" ||
                Disassemble([0xFD, 0xDD, 0x21, 0x34, 0x12], 0) != "ld ix,$1234" ||
                Disassemble([0xDD, 0xED, 0x44], 0) != "neg" ||
                Disassemble([0xED, 0x00], 0) != "nop")
                errors.AppendLine("Ignored prefix disassembly mismatch");

            int loadIndex = Fetch(3, 0x36, out DecodeEntry loadLayout);
            FetchRegs(0x42FE36DDu, loadIndex, in loadLayout, out ICacheEntry load);
            if (loadIndex != OpIndexes.ASM_LD || load.Width != 4 ||
                load.Reg0 != 6u || load.Reg1 != 0xFEu || load.Reg2 != 0x42u)
                errors.AppendLine("Indexed immediate load operand cache mismatch");

            return errors.ToString();
        }
    }
}
