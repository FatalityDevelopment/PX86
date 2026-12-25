using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Code/Assemble. PX86/Assembly's assemblers encode the instructions, one line of the CPU's own
// syntax (what its disassembler prints) at a time. Here is what a source of several lines needs
// around them: labels, constants, expressions, data, and errors by line and column.
//
// One row of Table for an instruction set:
//   Encode: the text of one instruction, its symbols already numbers => its bytes in memory order, or
//     null when the assembler does not take it (throwing is the same).
//   Number: a symbol or expression as the assembler wants it written there. A branch's target
//     becomes the distance or field the instruction has. Too far: throw line.Error.
// Operands without a symbol reach the assembler as they were written.
internal sealed record IsaAssembler(int Alignment, bool BigEndian, Func<string, byte[]?> Encode, Func<SourceAssembler.Symbol, string> Number, int Unit = 1, int WordBytes = 4)
{
    internal static IsaAssembler? For(string isa) => Table.GetValueOrDefault(isa);

    private static readonly Dictionary<string, IsaAssembler> Table = new()
    {
        ["mips-r5900"] = Words(R5900.Assemble, false, Mips),
        ["mips-r3000"] = Words(text => R3000A.Assemble(text) is var word && word != uint.MaxValue ? word : GTE.Assemble(text), false, Mips),
        ["mips-vr4300"] = Words(VR4300.Assemble, true, Mips),
        ["rsp"] = Words(RSP.Assemble, true, Mips),
        ["arm-v5te"] = Words(ARM946ES.Assemble, false, Arm),
        ["arm-v4t"] = Words(ARM7TDMI.Assemble, false, Arm),
        ["arm-v3"] = Words(ARMv3.Assemble, false, Arm),
        ["thumb"] = new(2, false, Thumb, Thumb),
        ["ppc-750cl"] = Words(Gekko.Assemble, true, PowerPC),
        ["sh2"] = new(2, true, text => SH2.Assemble(text) is var word && word != 0 ? Bytes(word, 2, true) : null, SuperH),
        ["sh4"] = new(2, false, text => SH4.Assemble(text) is var word && word != 0 ? Bytes(word, 2, false) : null, SuperH),
        ["sm83"] = new(1, false, text => Packed(SM83.Assemble(text), text, "nop", code => SM83.Fetch((byte)code, (byte)(code >> 8), out var layout) < 0 ? 0 : layout.Width), Sm83),
        ["z80"] = new(1, false, text => Packed(Z80.Assemble(text), text, "nop", Z80Width), Z80Number),
        ["6502"] = new(1, false, text => Packed(M6502.Assemble(text), text, "brk", M6502Width), M6502Number),
        ["65816"] = new(1, false, text => Packed(W65C816.Assemble(text), text, "brk #", code => W65816Width(code, text)), W65816Number),
        ["spc700"] = new(1, false, text => Packed(SPC700.Assemble(text), text, "nop", code => SPC700.DecodeTable[(byte)code].Width), Spc700Number),
        ["gsu"] = new(1, false, SuperFx, SuperFxNumber),
        ["m68000"] = new(2, true, text =>
        {
            byte[] code = new byte[10];
            int size = M68000.Assemble(text, code);
            return size > 0 ? code[..size] : null;
        }, M68000Number, WordBytes: 2),
        ["gc-dsp"] = new(2, true, GcDsp, symbol => "$" + symbol.Within(0, 0xFFFF).ToString("X4"), Unit: 2, WordBytes: 2),
    };

    private static IsaAssembler Words(Func<string, uint> assemble, bool bigEndian, Func<SourceAssembler.Symbol, string> number) =>
        new(4, bigEndian, text => assemble(text) is var word && word != uint.MaxValue ? Bytes(word, 4, bigEndian) : null, number);

    // A word of `size` bytes in memory order.
    internal static byte[] Bytes(ulong value, int size, bool bigEndian)
    {
        byte[] bytes = new byte[size];
        for (int i = 0; i < size; i++) bytes[i] = (byte)(value >> (bigEndian ? size - 1 - i : i) * 8);
        return bytes;
    }

    // -$1C, $1C
    private static string Hex(long value) => (value < 0 ? "-$" : "$") + Math.Abs(value).ToString("X");

    // ---- Symbols as each family writes them ----
    private static string Mips(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name;
        if (name is "j" or "jal")
        {
            uint target = (uint)symbol.Value;
            if ((target & 3) != 0) throw symbol.Error("The jump target is not aligned");
            return "$" + (target & 0x0FFFFFFF).ToString("X8");
        }
        // A branch has the words from its delay slot on.
        if (name[0] == 'b' && name != "break") return "$" + ((ushort)(symbol.Distance(4, 4, 18) >> 2)).ToString("X4");
        // The RSP's vector loads and stores: a signed offset, not 16 bits.
        if (name[0] is 'l' or 's' && name.Length == 3 && name[2] == 'v') return Hex(symbol.Value);
        return "$" + ((ushort)symbol.Within(-0x8000, 0xFFFF)).ToString("X4");
    }

    private static string Arm(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name;
        if (name[0] == 'b' && !name.StartsWith("bic") && !name.StartsWith("bkpt")) return "#" + symbol.Distance(8, name.StartsWith("blx") ? 2 : 4, 26);
        // ldr r0, label: from pc.
        if (name.StartsWith("ldr") || name.StartsWith("str"))
            if (!symbol.Bracketed && !symbol.Hash) return "[pc, " + (symbol.Distance(8, 1, 13) is var distance && distance < 0 ? "-#$" : "#$") + Math.Abs(distance).ToString("X") + "]";
        return "#" + (symbol.Value < 0 ? symbol.Value.ToString() : "$" + symbol.Value.ToString("X"));
    }

    private static string Thumb(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name;
        if (name is "bl" or "blx") return "#" + (symbol.Value - (long)(name == "bl" ? symbol.Pc + 4 : symbol.Pc + 4 & ~3UL));
        if (name[0] == 'b' && name is not ("bic" or "bkpt")) return "#" + symbol.Distance(4, 2, name.Length == 1 ? 12 : 9);
        if (name == "ldr" && !symbol.Bracketed) return "[pc, #$" + symbol.Within((long)(symbol.Pc + 4 & ~3UL), (long)(symbol.Pc + 4 & ~3UL) + 1020, true).ToString("X") + "]";
        return "#$" + symbol.Within(0, uint.MaxValue).ToString("X");
    }

    // bl and blx to an address are two instructions: the high half of the distance, and the low.
    private static byte[]? Thumb(string text)
    {
        string[] part = text.Split(' ', 2, StringSplitOptions.TrimEntries);
        if (part.Length == 2 && part[0].ToLowerInvariant() is "bl" or "blx" && part[1].StartsWith('#') && int.TryParse(part[1].AsSpan(1), out int distance))
        {
            if (distance is < -0x400000 or > 0x3FFFFE || (distance & 1) != 0) return null;
            uint high = ARM946ES.AssembleThumb($"BL.HI #{distance >> 12 & 0x7FF}"), low = ARM946ES.AssembleThumb($"{part[0]}.LO #{distance >> 1 & 0x7FF}");
            return Bytes(low << 16 | high, 4, false);
        }
        uint word = ARM946ES.AssembleThumb(text);
        return word != ushort.MaxValue ? Bytes(word, 2, false) : null;
    }

    private static string PowerPC(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name;
        if (name[0] == 'b')
        {
            int bits = name.StartsWith("bc") ? 16 : 26;
            return name.EndsWith('a') ? "$" + ((uint)symbol.Value).ToString("X8") : "#" + Hex(symbol.Distance(0, 4, bits));
        }
        return "$" + ((ushort)symbol.Within(-0x8000, 0xFFFF)).ToString("X4");
    }

    private static string SuperH(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name;
        if (name[0] == 'b') return Hex(symbol.Distance(4, 2, name is "bra" or "bsr" ? 13 : 9));
        // mov.l label, r0 and mova label, r0: from pc.
        if (name is "mov.w" or "mov.l" or "mova" && !symbol.Bracketed && !symbol.Hash)
        {
            long from = (long)(name == "mov.w" ? symbol.Pc + 4 : symbol.Pc + 4 & ~3UL);
            return "@(" + Hex(symbol.Within(from, from + (name == "mov.w" ? 510 : 1020), true)) + ",PC)";
        }
        return Hex(symbol.Value);
    }

    // ---- CPUs with instructions of several sizes ----
    // Their assemblers pack the bytes into a number, the first lowest, and return 0 for what they do
    // not take: as an instruction, `zero` is the one whose bytes are all 0.
    private static byte[]? Packed(uint code, string text, string zero, Func<uint, int> width)
    {
        if (code == 0)
        {
            string plain = text.Trim().ToLowerInvariant();
            if (zero[^1] == '#' ? !plain.StartsWith(zero) || plain[zero.Length..].Trim('$', 'x', '0', ' ').Length != 0 : plain != zero) return null;
        }
        return width(code) is > 0 and var size ? Bytes(code, size, false) : null;
    }

    private static int Z80Width(uint code)
    {
        int page = (byte)code switch { 0xCB => 1, 0xED => 2, 0xDD => 3, 0xFD => 4, _ => 0 };
        byte opcode = page == 0 ? (byte)code : (byte)(code >> 8);
        if (page >= 3 && opcode == 0xCB) (page, opcode) = (page + 2, (byte)(code >> 24));
        return Z80.Fetch(page, opcode, out var layout) < 0 ? 0 : layout.Width;
    }

    private static unsafe int M6502Width(uint code)
    {
        M6502.ICacheEntry entry = default;
        int index = M6502.Fetch((byte)code);
        return index < 0 || M6502.FetchRegs(Bytes(code, 4, false), 0, index, &entry) < 0 ? 0 : entry.Width;
    }

    // An accumulator or index immediate is as wide as it is written: #$12 one byte, #$0012 two.
    private static int W65816Width(uint code, string text)
    {
        byte opcode = (byte)code;
        if ((opcode & 0x1F) != 0x09 && opcode is not (0xA0 or 0xA2 or 0xC0 or 0xE0)) return W65C816.DecodeTable[opcode].Width;
        string number = text[(text.IndexOf('#') + 1)..].Trim();
        int digits = number.StartsWith('$') ? number.Length - 1 : number.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? number.Length - 2 : 0;
        return digits > 2 || code >> 8 > 0xFF ? 3 : 2;
    }

    // An instruction of an ALT mode comes with that mode's prefix.
    private static byte[]? SuperFx(string text)
    {
        for (byte alt = 0; alt < 4; alt++)
        {
            uint code = GSU.Assemble(text, alt);
            if (code == uint.MaxValue) continue;
            byte[] bytes = Bytes(code, GSU.DecodeTable[alt << 8 | (byte)code].Width, false);
            return alt == 0 ? bytes : [(byte)(0x3C + alt), .. bytes];
        }
        return null;
    }

    private static unsafe byte[]? GcDsp(string text)
    {
        uint code = DSP16.Assemble(text);
        if (code == uint.MaxValue) return null;
        byte[] first = Bytes((ushort)code, 2, true);
        return DSP16.NativeWidthTable[(ushort)code] == 2 ? [.. first, .. Bytes(code >> 16, 2, true)] : first;
    }

    // +$05, -$1C
    private static string Signed(long value) => (value < 0 ? "-$" : "+$") + Math.Abs(value).ToString("X2");

    // A decimal number fits a field of either size.
    private static string Sm83(SourceAssembler.Symbol symbol) => symbol.Name switch
    {
        "jr" => Signed(symbol.Distance(2, 1, 8)),
        "rst" => symbol.Within(0, 0x38).ToString("X2") + "h",
        "ldh" => "$" + (symbol.Value is >= 0xFF00 and <= 0xFFFF ? symbol.Value & 0xFF : symbol.Within(0, 0xFF)).ToString("X2"),
        _ => symbol.Within(0, 0xFFFF).ToString()
    };

    private static string Z80Number(SourceAssembler.Symbol symbol) =>
        symbol.Name is "jr" or "djnz" ? Signed(symbol.Distance(2, 1, 8)) : symbol.Within(0, 0xFFFF).ToString();

    private static string M6502Number(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name;
        if (name[0] == 'b' && name is not ("bit" or "brk")) return Signed(symbol.Distance(2, 1, 8));
        if (symbol.Hash) return "$" + ((byte)symbol.Within(-0x80, 0xFF)).ToString("X2");
        long value = symbol.Within(0, 0xFFFF);
        // JMP and JSR have no short address, and only these index a zero page address by Y.
        bool absolute = name is "jmp" or "jsr" || IndexedByY(symbol) && name is not ("ldx" or "stx" or "lax" or "sax");
        return absolute ? "$" + value.ToString("X4") : symbol.Digits(value);
    }

    private static bool IndexedByY(SourceAssembler.Symbol symbol) => symbol.After.Replace(" ", "").StartsWith(",y", StringComparison.OrdinalIgnoreCase);

    private static string W65816Number(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name;
        if (name is "brl" or "per") return Signed(symbol.Distance(3, 1, 16));
        if (name[0] == 'b' && name is not ("bit" or "brk")) return Signed(symbol.Distance(2, 1, 8));
        if (symbol.Hash) return symbol.Digits(symbol.Value < 0 ? (ushort)symbol.Within(-0x8000, 0) : symbol.Within(0, 0xFFFF));
        if (name is "jsl" || name is "jml" && !symbol.Before.TrimEnd().EndsWith('[')) return "$" + symbol.Within(0, 0xFFFFFF).ToString("X6");
        // In the bank the instruction is in.
        if (name is "jmp" or "jsr" && !symbol.Before.TrimEnd().EndsWith('(') && symbol.Final && symbol.Value >> 16 == (long)(symbol.Pc >> 16)) return "$" + (symbol.Value & 0xFFFF).ToString("X4");
        if (name is "jmp" or "jsr" or "jml" or "pea" || IndexedByY(symbol) && symbol.Value <= 0xFF && name is not ("ldx" or "stx")) return "$" + symbol.Within(0, 0xFFFF).ToString("X4");
        return symbol.Digits(symbol.Within(0, 0xFFFFFF));
    }

    private static string Spc700Number(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name, after = symbol.After.Replace(" ", "").ToLowerInvariant(), before = symbol.Before.Replace(" ", "").ToLowerInvariant();
        // The target is the last operand, after the one it tests.
        bool tests = name is "bbc" or "bbs" or "cbne" or "dbnz";
        if (tests ? before.Contains(',') : name[0] == 'b' && name != "brk") return Signed(symbol.Distance(tests && before != "y," ? 3 : 2, 1, 8));
        if (symbol.Hash) return "$" + ((byte)symbol.Within(-0x80, 0xFF)).ToString("X2");
        if (name == "tcall") return symbol.Within(0, 15).ToString();
        long value = symbol.Within(0, 0xFFFF);
        // Only MOV to and from X indexes a direct page address by Y.
        bool absolute = name is "jmp" or "call" or "tset1" or "tclr1" || after.StartsWith("+y") && !(name == "mov" && (before == "x," || after == "+y,x"));
        return absolute ? "$" + value.ToString("X4") : symbol.Digits(value);
    }

    private static string SuperFxNumber(SourceAssembler.Symbol symbol) =>
        symbol.Name is "bra" or "bge" or "blt" or "bne" or "beq" or "bpl" or "bmi" or "bcc" or "bcs" or "bvc" or "bvs" ? symbol.Distance(2, 1, 8).ToString()
        : "$" + symbol.Within(0, 0xFFFF).ToString("X");

    private static string M68000Number(SourceAssembler.Symbol symbol)
    {
        string name = symbol.Name, plain = name.Split('.')[0], after = symbol.After.Replace(" ", "").ToLowerInvariant();
        bool bytes = name.EndsWith(".b") || name.EndsWith(".s");
        if (plain.StartsWith("db") || plain.Length == 3 && plain[0] == 'b') return Signed(symbol.Distance(2, 1, bytes ? 8 : 16));
        // From its own word, which follows MOVEM's register list and an immediate.
        if (after.StartsWith("(pc")) return Signed(symbol.Distance(plain == "movem" || symbol.Before.Contains('#') ? 4 : 2, 1, 16));
        if (after.StartsWith("(") || plain is "moveq" or "link") return Signed(symbol.Within(-0x8000, 0x7FFF));
        // A short address is sign-extended to the 24 bits there are.
        if (after.StartsWith(").w")) return symbol.Value is >= 0xFF8000 and <= 0xFFFFFF ? "$" + (symbol.Value & 0xFFFF).ToString("X4") : "$" + symbol.Within(0, 0x7FFF).ToString("X4");
        long mask = !symbol.Hash || name.EndsWith(".l") ? 0xFFFFFFFF : bytes ? 0xFF : 0xFFFF;
        return "$" + (symbol.Within(-(mask >> 1) - 1, mask) & mask).ToString("X");
    }
}

internal static partial class Cdp
{
    private static V1.AssembleReply Assemble(V1.AssembleRequest request, CancellationToken cancel)
    {
        IsaAssembler isa = IsaAssembler.For(request.Isa) ?? throw RpcError.Unsupported();
        var output = new SourceAssembler(isa).Assemble(request.Source, request.Address, request.Symbols, cancel);
        var reply = new V1.AssembleReply { Data = output.Data };
        foreach (var mistake in output.Mistakes)
            reply.Errors.Add(new V1.AssembleError { Line = (uint)mistake.Line, Column = (uint)mistake.Column, Message = mistake.Message });
        foreach (var (line, address) in output.LineAddresses) reply.LineAddresses[line] = address;
        return reply;
    }
}

// The lines of a source: one statement each, "label:" before it or alone. Comments: ; and //.
// Numbers in expressions: 12, 0x1F, $1F, 1Fh, 0b101, %101, 'A'; . and $ alone are the statement's
// address. Expressions: + - * / & | ^ ~ << >> and parentheses. Constants: name = value,
// name equ value, .set/.equ name, value. Numeric labels: 1: with 1b and 1f.
// Data: .byte .half .word .long .dword .ascii .asciiz .space, .align n (to 2^n bytes), .balign n.
internal sealed class SourceAssembler(IsaAssembler isa)
{
    // A symbol or expression in an instruction. Bracketed: inside brackets with something else.
    // Before, After: the operands as written, left and right of it. Least: the digits it must have.
    internal readonly record struct Symbol(string Name, long Value, ulong Pc, bool Bracketed, bool Hash, bool Final, int Column, string Before, string After, int Least)
    {
        internal SourceException Error(string message) => new(Column, message);
        // From `origin` bytes past the instruction, to be a multiple of `step` in `bits` bits. While
        // the addresses still move, any.
        internal long Distance(int origin, int step, int bits)
        {
            long distance = (int)((uint)Value - (uint)Pc - (uint)origin), reach = 1L << bits - 1;
            if (!Final) return 0;
            if (distance % step != 0) throw Error("The target is not aligned");
            return distance >= -reach && distance < reach ? distance : throw Error("The target is too far");
        }
        // While the addresses still move, the nearest there is: the size of an instruction can depend on it.
        internal long Within(long least, long most, bool from = false)
        {
            if (Final && (Value < least || Value > most)) throw Error(from ? "The address is too far" : $"{Value} is out of range ({least} to {most})");
            return Math.Clamp(Value, least, most) - (from ? least : 0);
        }
        // Two, four or six digits: the size of the address in the instruction.
        internal string Digits(long value) => "$" + value.ToString("X" + Math.Max(Least, value > 0xFFFF ? 6 : value > 0xFF ? 4 : 2));
    }

    internal readonly record struct Operand(string Text, int Column);
    internal readonly record struct Mistake(int Line, int Column, string Message);
    internal sealed record Output(byte[] Data, List<Mistake> Mistakes, Dictionary<uint, ulong> LineAddresses);

    internal sealed class SourceException(int column, string message) : Exception(message)
    {
        internal int Column => column;
    }

    private const int MaxBytes = 16 << 20, MaxMistakes = 1000, MaxPasses = 40, FreePasses = 10;

    // One statement.
    internal sealed class Line
    {
        internal int Number, MnemonicColumn, OperandColumn;
        internal string Mnemonic = "", Written = "", OperandText = ""; // Written: the mnemonic, its case kept
        internal Operand[] Operands = [];
        internal ulong Pc;
        internal string? Label;   // placed here
        internal string? Constant; // name = OperandText
        internal int Length;      // bytes, as of the last pass
        internal Dictionary<int, int>? Digits; // of its numbers by column, as of the last pass
        internal Symbols Names = null!;

        internal long Value(Operand operand) => new Expression(operand.Text, operand.Column, this).Evaluate();
        internal long Value(string text, int column) => new Expression(text, column, this).Evaluate();
        internal long Value(Operand operand, long min, long max)
        {
            long value = Value(operand);
            return value >= min && value <= max ? value : throw Error(operand, $"{value} is out of range ({min} to {max})");
        }
        internal SourceException Error(Operand operand, string message) => new(operand.Column, message);
        internal SourceException Error(int column, string message) => new(column, message);
        internal SourceException Error(string message) => new(MnemonicColumn, message);
    }

    // The names of one source, as of the current pass.
    internal sealed class Symbols
    {
        internal readonly Dictionary<string, long> Values = new();
        internal readonly List<(int Number, int Line, long Value)> Numeric = new();
        internal bool Final;
        internal bool Growing; // Sizes that follow each other in a circle only settle when none shrinks again.

        internal long Find(string name, int column, Line line) => Values.TryGetValue(name, out long value) ? value
            : Final ? throw new SourceException(column, $"Unknown symbol '{name}'") : (long)line.Pc;

        // 1b, 1f: the nearest label of that number before (or on) this line, or after it.
        internal bool FindNumeric(int number, bool forward, int from, out long value)
        {
            value = 0;
            bool found = false;
            foreach (var label in Numeric)
            {
                if (label.Number != number || (forward ? label.Line <= from : label.Line > from)) continue;
                (value, found) = (label.Value, true);
                if (forward) break;
            }
            return found;
        }
    }

    internal Output Assemble(string source, ulong address, IEnumerable<KeyValuePair<string, ulong>> known, CancellationToken cancel = default)
    {
        List<Mistake> mistakes = new();
        List<Line> lines = new();
        Symbols names = new();
        HashSet<string> labels = new();
        foreach (var (name, value) in known) names.Values[name] = (long)value;

        string[] text = source.Split('\n');
        for (int i = 0; i < text.Length && mistakes.Count < MaxMistakes; i++)
        {
            try { Parse(text[i], i + 1, lines); }
            catch (SourceException error) { mistakes.Add(new(i + 1, error.Column, error.Message)); }
        }
        foreach (var line in lines)
        {
            line.Names = names;
            if (line.Label is not { } label) continue;
            if (char.IsAsciiDigit(label[0])) names.Numeric.Add((int.Parse(label), line.Number, (long)address));
            else if (!labels.Add(label))
            {
                mistakes.Add(new(line.Number, line.MnemonicColumn, $"'{label}' is already defined"));
                line.Label = null;
            }
            else names.Values.Remove(label); // the source's own wins over a known one
        }

        Dictionary<uint, ulong> addresses = new();
        List<byte> data = new();
        for (int pass = 0; ; pass++)
        {
            if (pass == MaxPasses)
            {
                mistakes.Add(new(1, 1, "The addresses do not settle"));
                break;
            }
            bool moved = false;
            names.Growing = pass >= FreePasses;
            ulong at = 0; // bytes
            int numeric = 0;
            data.Clear();
            foreach (var line in lines)
            {
                cancel.ThrowIfCancellationRequested();
                line.Pc = address + at / (uint)isa.Unit;
                try
                {
                    if (line.Label is { } label)
                    {
                        if (char.IsAsciiDigit(label[0]))
                        {
                            var old = names.Numeric[numeric];
                            moved |= old.Value != (long)line.Pc;
                            names.Numeric[numeric++] = old with { Value = (long)line.Pc };
                        }
                        else moved |= Define(names, label, (long)line.Pc);
                    }
                    if (line.Constant is { } constant)
                    {
                        moved |= Define(names, constant, line.Value(line.OperandText, line.OperandColumn));
                        continue;
                    }
                    if (line.Mnemonic.Length == 0) continue;
                    byte[] bytes = line.Mnemonic[0] == '.' ? Data(line, at) : Instruction(line, at);
                    if (at + (ulong)bytes.Length > MaxBytes) throw line.Error("The output is too long");
                    if (bytes.Length != line.Length)
                    {
                        // The labels behind it would be wrong.
                        if (names.Final) throw line.Error("The length of the instruction does not settle");
                        moved = true;
                        line.Length = bytes.Length;
                    }
                    if (names.Final) data.AddRange(bytes);
                }
                catch (SourceException error) when (names.Final)
                {
                    if (mistakes.Count < MaxMistakes) mistakes.Add(new(line.Number, Math.Max(1, error.Column), error.Message));
                }
                catch (SourceException) { line.Length = Math.Max(line.Length, line.Mnemonic.Length != 0 && line.Mnemonic[0] != '.' ? isa.Alignment : 0); } // the size it had before, or the least
                at += (uint)line.Length;
            }
            if (names.Final) break;
            if (!moved && pass > 0) names.Final = true;
        }
        foreach (var line in lines) addresses.TryAdd((uint)line.Number, line.Pc);
        mistakes.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Column.CompareTo(b.Column));
        return new Output(mistakes.Count == 0 ? data.ToArray() : [], mistakes, addresses);
    }

    // Whether the name's value changed.
    private static bool Define(Symbols names, string name, long value)
    {
        bool same = names.Values.TryGetValue(name, out long old) && old == value;
        names.Values[name] = value;
        return !same;
    }

    private byte[] Instruction(Line line, ulong at)
    {
        if (at % (uint)isa.Alignment != 0 || line.Pc * (uint)isa.Unit % (uint)isa.Alignment != 0)
            throw line.Error($"An instruction must be aligned to {isa.Alignment} bytes");
        string text = line.OperandText.Length == 0 ? line.Written : line.Written + " " + Resolve(line);
        try { return isa.Encode(text) ?? throw line.Error($"The assembler does not take '{text}'"); }
        catch (Exception error) when (error is not SourceException) { throw line.Error($"The assembler does not take '{text}'"); }
    }

    // ---- Symbols in operands ----
    private static readonly Regex Name = new(@"(?<![\w$.@?])(?:[A-Za-z_.@?][\w.$@?]*|\d+[bf]|\$)(?!\w)", RegexOptions.CultureInvariant);

    private static bool Mentions(string text, Line line)
    {
        foreach (Match match in Name.Matches(text))
        {
            string name = match.Value;
            if (name is "." or "$" || line.Names.Values.ContainsKey(name) ||
                char.IsAsciiDigit(name[0]) && int.TryParse(name.AsSpan(0, name.Length - 1), out int number) && line.Names.Numeric.Exists(l => l.Number == number)) return true;
        }
        return false;
    }

    // The operands with each piece that has a symbol replaced by its number. Pieces are what
    // commas and brackets separate; what is around the expression in one, #label+4(a0), stays.
    private string Resolve(Line line)
    {
        string text = line.OperandText;
        if (!Mentions(text, line)) return text;
        StringBuilder result = new();
        for (int start = 0; start <= text.Length; start++)
        {
            int end = start;
            for (; end < text.Length && ",[]{}".IndexOf(text[end]) < 0; end++)
                if (text[end] is '"' or '\'' && QuoteEnd(text, end) is >= 0 and var close) end = close;
            string piece = text[start..end];
            if (Mentions(piece, line))
            {
                int first = 0, last = piece.TrimEnd().Length;
                while (char.IsWhiteSpace(piece[first])) first++;
                bool hash = piece[first] == '#', bracketed = start > 0 && text[start - 1] == '[' || end < text.Length && text[end] == ']';
                // Parentheses closed in another piece: @(label,pc), (label,x).
                List<int> open = new();
                for (int i = first; i < last; i++)
                {
                    if (piece[i] == '(') open.Add(i);
                    else if (piece[i] == ')')
                    {
                        if (open.Count == 0) { last = i; bracketed = true; }
                        else
                        {
                            int from = open[^1];
                            open.RemoveAt(open.Count - 1);
                            // offset(register); a whole (label).
                            if (i == last - 1 && open.Count == 0 && from > first && !Mentions(piece[from..i], line)) last = from;
                            // (address).w and (address).l: the size of a 68000's address.
                            else if ((i == last - 1 || piece[(i + 1)..last].ToLowerInvariant() is ".w" or ".l") && open.Count == 0 && from == first) { first++; last = i; bracketed = true; }
                        }
                    }
                }
                if (open.Count != 0 && open[^1] >= first) { first = open[^1] + 1; bracketed = true; }
                // table+x: an index register, not a symbol.
                string index = piece[first..last].TrimEnd();
                if (index.Length > 2 && index[^1] is 'x' or 'X' or 'y' or 'Y' && index[..^1].TrimEnd() is [.., '+'] left && !Mentions(index[^1..], line)) last = first + left.Length - 1;
                int column = line.OperandColumn + start + first;
                long value = line.Value(piece[first..last], column);
                string number = isa.Number(new(line.Mnemonic, value, line.Pc, bracketed, hash, line.Names.Final, column, text[..(start + first)], text[(start + last)..],
                    line.Names.Growing ? line.Digits?.GetValueOrDefault(column) ?? 0 : 0));
                if (number[0] == '$') (line.Digits ??= new())[column] = number.Length - 1;
                piece = piece[..first] + (hash && !number.StartsWith('#') ? "#" : "") + number + piece[last..];
            }
            result.Append(piece);
            if (end < text.Length) result.Append(text[end]);
            start = end;
        }
        return result.ToString();
    }

    // ---- Lines ----
    private static bool NameStart(char c) => char.IsAsciiLetter(c) || c is '_' or '.' or '@' or '?';
    private static bool NamePart(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '$' or '@' or '?';

    private void Parse(string text, int number, List<Line> lines)
    {
        string code = text[..CommentStart(text)].TrimEnd();
        int at = 0;
        void Skip() { while (at < code.Length && char.IsWhiteSpace(code[at])) at++; }
        Skip();
        // Labels. Several on a line: a statement of their own each.
        while (at < code.Length)
        {
            int end = at;
            if (char.IsAsciiDigit(code[at])) while (end < code.Length && char.IsAsciiDigit(code[end])) end++;
            else if (NameStart(code[at])) while (end < code.Length && NamePart(code[end])) end++;
            if (end == at || end >= code.Length || code[end] != ':') break;
            if (char.IsAsciiDigit(code[at]) && end - at > 9) throw new SourceException(at + 1, "Bad label");
            lines.Add(new Line { Number = number, Label = code[at..end], MnemonicColumn = at + 1 });
            at = end + 1;
            Skip();
        }
        if (at >= code.Length) return;

        int start = at;
        while (at < code.Length && !char.IsWhiteSpace(code[at]) && code[at] != '=') at++;
        string word = code[start..at];
        Skip();
        // name = value, name equ value, .set name, value
        if (at < code.Length && code[at] == '=' && word.Length > 0 && NameStart(word[0]) && word.All(NamePart))
        {
            at++;
            Skip();
            lines.Add(new Line { Number = number, Constant = word, OperandText = code[at..], OperandColumn = at + 1, MnemonicColumn = start + 1 });
            return;
        }
        while (at < code.Length && !char.IsWhiteSpace(code[at - 1]) && !char.IsWhiteSpace(code[at])) at++; // a mnemonic may hold a '='
        word = code[start..at].TrimEnd();
        Skip();
        string rest = code[at..];
        if (rest.StartsWith("equ ", StringComparison.OrdinalIgnoreCase) && NameStart(word[0]) && word.All(NamePart))
        {
            lines.Add(new Line { Number = number, Constant = word, OperandText = rest[4..], OperandColumn = at + 5, MnemonicColumn = start + 1 });
            return;
        }
        var line = new Line
        {
            Number = number, Mnemonic = word.ToLowerInvariant(), Written = word, MnemonicColumn = start + 1, OperandText = rest, OperandColumn = at + 1,
            Operands = Split(rest, at + 1)
        };
        if (line.Mnemonic is ".set" or ".equ" && line.Operands.Length == 2)
        {
            if (line.Operands[0].Text is not { Length: > 0 } name || !NameStart(name[0]) || !name.All(NamePart)) throw line.Error(line.Operands[0], "Bad name");
            line.Constant = name;
            (line.OperandText, line.OperandColumn) = (line.Operands[1].Text, line.Operands[1].Column);
        }
        lines.Add(line);
    }

    // The index of the closing quote of a string or character at `at`; -1 when that is no quote
    // (the prime of ex af,af') or it is not closed.
    private static int QuoteEnd(string text, int at)
    {
        char quote = text[at];
        if (quote == '\'' && at > 0 && char.IsAsciiLetterOrDigit(text[at - 1])) return -1;
        for (int i = at + 1; i < text.Length; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == quote) return quote == '\'' && i - at > 5 ? -1 : i;
        }
        return -1;
    }

    private static int CommentStart(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '"' or '\'')
            {
                int end = QuoteEnd(text, i);
                if (end >= 0) i = end;
            }
            else if (c == ';' || c == '/' && i + 1 < text.Length && text[i + 1] == '/') return i;
        }
        return text.Length;
    }

    // At the commas outside brackets and quotes.
    internal static Operand[] Split(string text, int column)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        List<Operand> parts = new();
        int depth = 0, start = 0;
        void Add(int end)
        {
            int first = start;
            while (first < end && char.IsWhiteSpace(text[first])) first++;
            parts.Add(new(text[first..end].TrimEnd(), column + first));
        }
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '"' or '\'')
            {
                int end = QuoteEnd(text, i);
                if (end >= 0) i = end;
            }
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            else if (c == ',' && depth <= 0)
            {
                Add(i);
                start = i + 1;
            }
        }
        Add(text.Length);
        return parts.ToArray();
    }

    // ---- Directives ----
    private byte[] Data(Line line, ulong at)
    {
        switch (line.Mnemonic)
        {
            case ".byte" or ".db" or ".dc.b": return Values(line, 1);
            case ".half" or ".hword" or ".short" or ".2byte" or ".dc.w": return Values(line, 2);
            case ".word" or ".dw": return Values(line, isa.WordBytes);
            case ".long" or ".int" or ".4byte" or ".dc.l": return Values(line, 4);
            case ".dword" or ".quad" or ".8byte": return Values(line, 8);
            case ".ascii": return Text(line, false);
            case ".asciiz" or ".asciz" or ".string": return Text(line, true);
            case ".space" or ".skip" or ".zero" or ".fill":
            {
                if (line.Operands.Length is not (1 or 2)) throw line.Error("A size (and a fill value) is needed");
                byte[] bytes = new byte[line.Value(line.Operands[0], 0, MaxBytes)];
                if (line.Operands.Length == 2) bytes.AsSpan().Fill((byte)line.Value(line.Operands[1], -128, 255));
                return bytes;
            }
            case ".align" or ".p2align" or ".balign":
            {
                if (line.Operands.Length != 1) throw line.Error("One operand is needed");
                ulong to = line.Mnemonic == ".balign" ? (ulong)line.Value(line.Operands[0], 1, 1 << 16) : 1UL << (int)line.Value(line.Operands[0], 0, 16);
                ulong here = line.Pc * (uint)isa.Unit + at % (uint)isa.Unit;
                return new byte[(to - here % to) % to];
            }
            // What says nothing here: there is one section, and nothing is reordered.
            case ".set" when line.Operands is [{ Text: "noreorder" or "reorder" or "noat" or "at" or "nomacro" or "macro" or "push" or "pop" }]: return [];
            case ".text" or ".globl" or ".global" or ".ent" or ".end" or ".type" or ".size" or ".syntax": return [];
            default: throw line.Error($"Unknown directive '{line.Mnemonic}'");
        }
    }

    private byte[] Values(Line line, int size)
    {
        if (line.Operands.Length == 0) throw line.Error("A value is needed");
        List<byte> bytes = new();
        foreach (var operand in line.Operands)
        {
            if (size == 1 && operand.Text.StartsWith('"'))
            {
                bytes.AddRange(Quoted(line, operand));
                continue;
            }
            long value = size == 8 ? line.Value(operand) : line.Value(operand, -1L << size * 8 - 1, (1L << size * 8) - 1);
            Append(bytes, (ulong)value, size);
        }
        return bytes.ToArray();
    }

    private byte[] Text(Line line, bool terminated)
    {
        if (line.Operands.Length == 0) throw line.Error("A string is needed");
        List<byte> bytes = new();
        foreach (var operand in line.Operands)
        {
            bytes.AddRange(Quoted(line, operand));
            if (terminated) bytes.Add(0);
        }
        return bytes.ToArray();
    }

    private static byte[] Quoted(Line line, Operand operand)
    {
        string text = operand.Text;
        if (text.Length < 2 || text[0] != '"' || QuoteEnd(text, 0) != text.Length - 1) throw line.Error(operand, "A quoted string is needed");
        List<byte> bytes = new();
        for (int i = 1; i < text.Length - 1;)
        {
            if (text[i] == '\\')
            {
                bytes.Add((byte)Escape(text, ref i, operand.Column));
                continue;
            }
            int run = i;
            while (i < text.Length - 1 && text[i] != '\\') i++;
            bytes.AddRange(Encoding.UTF8.GetBytes(text[run..i]));
        }
        return bytes.ToArray();
    }

    // \n \t \0 \x1F \\ \" \' at text[i] (the backslash); i moves past it.
    private static int Escape(string text, ref int i, int column)
    {
        int at = i++;
        char c = i < text.Length ? text[i++] : '\0';
        switch (c)
        {
            case 'n': return 10;
            case 'r': return 13;
            case 't': return 9;
            case 'e': return 27;
            case '0': return 0;
            case '\\' or '"' or '\'': return c;
            case 'x':
                int value = 0, digits = 0;
                for (; digits < 2 && i < text.Length && char.IsAsciiHexDigit(text[i]); digits++) value = value * 16 + Convert.ToInt32(text[i++].ToString(), 16);
                if (digits > 0) return value;
                break;
        }
        throw new SourceException(column + at, "Bad escape");
    }

    private void Append(List<byte> bytes, ulong value, int size)
    {
        for (int i = 0; i < size; i++) bytes.Add((byte)(value >> (isa.BigEndian ? size - 1 - i : i) * 8));
    }

    // ---- Expressions ----
    private ref struct Expression(string text, int column, Line line)
    {
        private int at, depth;

        internal long Evaluate()
        {
            Skip();
            if (at < text.Length && text[at] == '#') at++;
            long value = Binary(0);
            Skip();
            return at == text.Length ? value : throw Error($"Unexpected '{text[at..]}'");
        }

        private readonly SourceException Error(string message) => new(column + Math.Min(at, text.Length), message);
        private void Skip() { while (at < text.Length && char.IsWhiteSpace(text[at])) at++; }

        // | ^ & (<< >>) (+ -) (* /), loosest first.
        private long Binary(int level)
        {
            if (level == 6) return Unary();
            long value = Binary(level + 1);
            while (true)
            {
                Skip();
                char c = at < text.Length ? text[at] : '\0', next = at + 1 < text.Length ? text[at + 1] : '\0';
                bool here = level switch
                {
                    0 => c == '|', 1 => c == '^', 2 => c == '&', 3 => c == '<' && next == '<' || c == '>' && next == '>', 4 => c is '+' or '-', _ => c is '*' or '/'
                };
                if (!here) return value;
                at += level == 3 ? 2 : 1;
                long right = Binary(level + 1);
                if (c == '/' && right == 0) return line.Names.Final ? throw Error("Division by zero") : 0;
                value = c switch
                {
                    '|' => value | right, '^' => value ^ right, '&' => value & right, '<' => value << (int)right, '>' => value >> (int)right,
                    '+' => value + right, '-' => value - right, '*' => value * right, _ => right == -1 ? -value : value / right
                };
            }
        }

        private long Unary()
        {
            if (++depth > 100) throw Error("The expression is too deep");
            Skip();
            char c = at < text.Length ? text[at] : '\0';
            long value;
            switch (c)
            {
                case '-': at++; value = -Unary(); break;
                case '+': at++; value = Unary(); break;
                case '~': at++; value = ~Unary(); break;
                case '(':
                    at++;
                    value = Binary(0);
                    Skip();
                    if (at >= text.Length || text[at] != ')') throw Error("')' is missing");
                    at++;
                    break;
                default: value = Atom(c); break;
            }
            depth--;
            return value;
        }

        private long Atom(char c)
        {
            int start = at;
            if (c == '\0') throw Error("A value is missing");
            if (c == '\'')
            {
                at++;
                int value = at >= text.Length ? throw Error("A character is missing") : text[at] == '\\' ? Escape(text, ref at, column) : text[at++];
                if (at >= text.Length || text[at++] != '\'') throw Error("' is missing");
                return value;
            }
            if (c == '$')
            {
                at++;
                int digits = at;
                while (at < text.Length && NamePart(text[at])) at++;
                return at == digits ? (long)line.Pc : Digits(text[digits..at], 16, start);
            }
            if (c == '%')
            {
                at++;
                int digits = at;
                while (at < text.Length && NamePart(text[at])) at++;
                return Digits(text[digits..at], 2, start);
            }
            while (at < text.Length && NamePart(text[at])) at++;
            string word = text[start..at];
            if (word.Length == 0) throw Error($"Unexpected '{text[at..]}'");
            if (word == ".") return (long)line.Pc;
            if (!char.IsAsciiDigit(c)) return line.Names.Find(word, column + start, line);
            if (word.Length > 2 && word[0] == '0' && word[1] is 'x' or 'X') return Digits(word[2..], 16, start);
            char last = word[^1];
            if (last is 'h' or 'H') return Digits(word[..^1], 16, start);
            if (last is 'b' or 'f' && int.TryParse(word[..^1], NumberStyles.None, null, out int number) &&
                line.Names.FindNumeric(number, last == 'f', line.Number, out long near))
                return near;
            if (word.Length > 2 && word[0] == '0' && word[1] is 'b' or 'B') return Digits(word[2..], 2, start);
            return Digits(word, 10, start);
        }

        private readonly long Digits(string digits, int radix, int start)
        {
            ulong value = 0;
            bool good = digits.Length > 0;
            foreach (char c in digits)
            {
                int digit = char.IsAsciiHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : 99;
                if (c == '_' && good) continue;
                if (digit >= radix || value > (ulong.MaxValue - (ulong)digit) / (ulong)radix) { good = false; break; }
                value = value * (ulong)radix + (ulong)digit;
            }
            return good ? (long)value : throw new SourceException(column + start, $"Bad number '{text[start..at]}'");
        }
    }
}
