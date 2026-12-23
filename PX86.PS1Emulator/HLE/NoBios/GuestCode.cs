using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PX86.PS1Emulator.HLE.NoBios
{
    // Lays out R3000A source for the replacement BIOS around the instructions the shared assembler
    // encodes. Names (labels and Define'd values, "+n" allowed) stand for numbers in operands.
    //   name:                      a label
    //   branch ... | instruction   the delay slot; without it a nop follows
    //   li / la reg, value         a number / an address
    //   call name                  a function anywhere (t9 when it is out of jal's reach)
    //   enter n[, bytes]           frame that keeps ra and s0..s(n-1), 'bytes' free at 16(sp)
    //   leave n[, bytes]           undoes it and returns
    //   .word / .half / .ascii / .space / .org
    // A load whose register the next line names gets the nop the load delay needs.
    internal sealed partial class GuestCode
    {
        private readonly record struct Section(uint Origin, byte[] Image, List<string> Lines);
        private readonly List<Section> sections = [];
        private readonly Dictionary<string, uint> names = new(StringComparer.Ordinal);
        private readonly Dictionary<string, uint> regions = new(StringComparer.Ordinal);
        private Section current;
        private uint position;
        private bool sizing;
        private string? loaded;

        internal byte[] AddSection(uint origin, int size)
        {
            sections.Add(new Section(origin, new byte[size], []));
            return sections[^1].Image;
        }

        internal void Define(string name, uint value) => names.Add(name, value);

        internal uint Address(string label) => names[label];

        internal void Code(int section, string source)
        {
            foreach (string raw in source.Split('\n'))
            {
                int comment = raw.IndexOf(';');
                string line = (comment >= 0 && !raw.Contains(".ascii") ? raw[..comment] : raw).Trim();
                if (line.Length == 0) continue;
                if (line.EndsWith(':')) regions.Add(line[..^1], sections[section].Origin >> 28);
                sections[section].Lines.Add(line);
            }
        }

        // The first pass finds the labels, the second encodes.
        internal void Build()
        {
            foreach (bool first in (ReadOnlySpan<bool>)[true, false])
                foreach (Section section in sections)
                {
                    sizing = first;
                    current = section;
                    position = section.Origin;
                    loaded = null;
                    foreach (string line in section.Lines) Line(line);
                }
        }

        private void Line(string line)
        {
            if (line.EndsWith(':'))
            {
                if (sizing) names.Add(line[..^1], position);
                return;
            }
            int blank = line.IndexOf(' ');
            string op = blank < 0 ? line : line[..blank];
            string operands = blank < 0 ? string.Empty : line[(blank + 1)..].Trim();
            switch (op)
            {
                case ".org":
                {
                    uint next = Value(operands);
                    if (next < position) throw new InvalidOperationException($"The code before {operands} is {position - next} bytes too long.");
                    position = next;
                    return;
                }
                case ".space": position += Value(operands); return;
                case ".word":
                    foreach (string value in operands.Split(',')) Emit(sizing ? 0 : Value(value.Trim()));
                    return;
                case ".half":
                    foreach (string value in operands.Split(',')) { Store(position, (byte)Value(value.Trim())); Store(position + 1, (byte)(Value(value.Trim()) >> 8)); position += 2; }
                    position = (position + 3) & ~3u;
                    return;
                case ".ascii":
                    foreach (byte letter in Encoding.ASCII.GetBytes(operands[1..^1].Replace("\\n", "\n"))) Store(position++, letter);
                    position = (position + 4) & ~3u;
                    return;
            }

            if (loaded != null && Mentions(line, loaded)) Emit(0);
            loaded = null;
            int slot = line.IndexOf('|');
            if (slot >= 0)
            {
                Instruction(line[..slot].Trim());
                Instruction(line[(slot + 1)..].Trim());
                return;
            }
            Instruction(line);
            if (op is "j" or "jr" or "jal" or "jalr" or "call" or "b" || op[0] == 'b' && op != "break") Emit(0);
            if (op is "lw" or "lh" or "lhu" or "lb" or "lbu" or "lwr" or "mfc0") loaded = operands[..operands.IndexOf(',')];
        }

        private void Instruction(string line)
        {
            int blank = line.IndexOf(' ');
            string op = blank < 0 ? line : line[..blank];
            string[] args = blank < 0 ? [] : line[(blank + 1)..].Split(',', StringSplitOptions.TrimEntries);
            switch (op)
            {
                case "nop": Emit(0); return;
                case "move": Encode($"addu {args[0]}, {args[1]}, zero"); return;
                case "b": Branch("beq zero, zero", args[0]); return;
                case "beqz": Branch($"beq {args[0]}, zero", args[1]); return;
                case "bnez": Branch($"bne {args[0]}, zero", args[1]); return;
                case "beq" or "bne": Branch($"{op} {args[0]}, {args[1]}", args[2]); return;
                case "blez" or "bgtz" or "bltz" or "bgez": Branch($"{op} {args[0]}", args[1]); return;
                case "li":
                {
                    uint value = Value(args[1]);
                    if (value < 0x8000 || value >= 0xFFFF8000) Encode($"addiu {args[0]}, zero, {(short)value}");
                    else if (value < 0x10000) Encode($"ori {args[0]}, zero, {value}");
                    else
                    {
                        Encode($"lui {args[0]}, {value >> 16}");
                        if ((value & 0xFFFF) != 0) Encode($"ori {args[0]}, {args[0]}, {value & 0xFFFF}");
                    }
                    return;
                }
                case "la":
                {
                    uint value = sizing ? 0 : Value(args[1]);
                    Encode($"lui {args[0]}, {value >> 16}");
                    Encode($"ori {args[0]}, {args[0]}, {value & 0xFFFF}");
                    return;
                }
                case "call":
                    if (regions[args[0]] == current.Origin >> 28) { Encode("jal " + args[0]); return; }
                    Instruction("la t9, " + args[0]);
                    Encode("jalr t9");
                    return;
                case "enter":
                {
                    (int saved, int bytes) = Frame(args);
                    Encode($"addiu sp, sp, {-bytes}");
                    Encode($"sw ra, {bytes - 4}(sp)");
                    for (int i = 0; i < saved; i++) Encode($"sw {Saved(i)}, {bytes - 8 - i * 4}(sp)");
                    return;
                }
                case "leave":
                {
                    (int saved, int bytes) = Frame(args);
                    Encode($"lw ra, {bytes - 4}(sp)");
                    for (int i = 0; i < saved; i++) Encode($"lw {Saved(i)}, {bytes - 8 - i * 4}(sp)");
                    if (saved == 0) Emit(0);
                    Encode("jr ra");
                    Encode($"addiu sp, sp, {bytes}");
                    return;
                }
                default: Encode(line); return;
            }
        }

        private (int Saved, int Bytes) Frame(string[] args)
        {
            int saved = (int)Value(args[0]), locals = args.Length > 1 ? (int)Value(args[1]) : 0;
            return (saved, (16 + locals + 4 * (saved + 1) + 7) & ~7);
        }

        private static string Saved(int index) => index == 8 ? "fp" : "s" + index;

        private void Branch(string start, string target)
        {
            int words = sizing ? 0 : (int)(Value(target) - (position + 4)) / 4;
            if (words is < -0x8000 or > 0x7FFF) throw new InvalidOperationException("Branch out of reach: " + target);
            Encode($"{start}, {words}");
        }

        private void Encode(string line)
        {
            if (!sizing)
            {
                int blank = line.IndexOf(' ');
                if (blank >= 0)
                    line = line[..blank] + Name().Replace(line[blank..], match =>
                        names.ContainsKey(match.Groups[1].Value) ? Value(match.Value).ToString(CultureInfo.InvariantCulture) : match.Value);
                uint word = R3000A.Assemble(line);
                if (word == uint.MaxValue || word == 0) throw new InvalidOperationException("Not an R3000A instruction: " + line);
                Emit(word);
            }
            else Emit(0);
        }

        private uint Value(string text)
        {
            if (text.Length == 3 && text[0] == '\'') return text[1];
            Match name = Name().Match(text);
            if (name.Success && name.Index == 0)
            {
                if (!names.TryGetValue(name.Groups[1].Value, out uint value)) throw new InvalidOperationException("Unknown name: " + text);
                return name.Groups[2].Success ? value + Value(name.Groups[2].Value.TrimStart('+')) : value;
            }
            bool negative = text[0] == '-';
            if (negative) text = text[1..];
            uint number = text.StartsWith("0x", StringComparison.Ordinal) ? uint.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : uint.Parse(text, CultureInfo.InvariantCulture);
            return negative ? 0u - number : number;
        }

        private static bool Mentions(string line, string register)
        {
            for (int at = line.IndexOf(register, StringComparison.Ordinal); at >= 0; at = line.IndexOf(register, at + 1, StringComparison.Ordinal))
                if (!Letter(line, at - 1) && !Letter(line, at + register.Length)) return true;
            return false;
            static bool Letter(string text, int index) => index >= 0 && index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] == '_');
        }

        private void Emit(uint word)
        {
            for (int i = 0; i < 4; i++) Store(position + (uint)i, (byte)(word >> (i * 8)));
            position += 4;
        }

        private void Store(uint address, byte value)
        {
            if (sizing) return;
            current.Image[address - current.Origin] = value;
        }

        [GeneratedRegex(@"(?<![\w$])([A-Za-z_]\w*)([+-](?:0x[0-9A-Fa-f]+|\d+))?")]
        private static partial Regex Name();
    }
}
