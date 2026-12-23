namespace PX86.NDSEmulator.HLE.NoBios
{
    // Lays out ARM source for the replacement BIOS: labels, literal words and data around the
    // instructions the shared ARM assembler encodes.
    //   name:                  a label
    //   ldr rX, =value|label   the word, from the next .pool
    //   b/bl label             a branch (with a condition)
    //   .word value|label      data
    //   .pool                  the literals so far (code must not run into it)
    internal sealed class GuestCode(uint origin, int size, Func<string, uint> assemble)
    {
        private static readonly string[] Conditions = ["eq", "ne", "cs", "cc", "mi", "pl", "vs", "vc", "hi", "ls", "ge", "lt", "gt", "le", ""];
        private readonly byte[] image = new byte[size];
        private readonly Dictionary<string, uint> labels = [];
        private readonly List<(int At, string Target, int Kind)> references = [];
        private readonly List<(int At, string Value)> literals = [];
        private int position;

        internal void Seek(int offset) => position = offset;

        internal void Label(string name) => labels.Add(name, origin + (uint)position);

        internal void Data(ReadOnlySpan<byte> data)
        {
            data.CopyTo(image.AsSpan(position));
            position = (position + data.Length + 3) & ~3;
        }

        internal void Code(string source)
        {
            foreach (string raw in source.Split('\n'))
            {
                int comment = raw.IndexOf(';');
                string line = (comment >= 0 ? raw[..comment] : raw).Trim();
                if (line.Length == 0) continue;
                if (line.EndsWith(':')) { Label(line[..^1]); continue; }
                if (line == ".pool") { Pool(); continue; }
                int blank = line.IndexOf(' ');
                string op = blank < 0 ? line : line[..blank];
                string operands = blank < 0 ? string.Empty : line[(blank + 1)..].Trim();
                if (op == ".word") { Reference(operands, 0); continue; }
                int literal = operands.IndexOf('=');
                if (op.StartsWith("ldr", StringComparison.Ordinal) && literal > 0)
                {
                    literals.Add((position, operands[(literal + 1)..].Trim()));
                    Emit(assemble($"{op} {operands[..literal]}[pc, #0]"), line);
                    continue;
                }
                int condition = -1;
                bool link = false;
                if (op[0] == 'b')
                {
                    condition = Array.IndexOf(Conditions, op[1..]);
                    if (condition < 0 && op.StartsWith("bl", StringComparison.Ordinal))
                    {
                        condition = Array.IndexOf(Conditions, op[2..]);
                        link = condition >= 0;
                    }
                }
                if (condition >= 0)
                {
                    references.Add((position, operands, 1));
                    Emit((assemble(link ? "bl #0" : "b #0") & 0x0FFFFFFF) | (uint)condition << 28, line);
                    continue;
                }
                Emit(assemble(line), line);
            }
        }

        internal byte[] Build()
        {
            Pool();
            foreach (var (at, target, kind) in references)
            {
                uint value = labels[target];
                if (kind == 1)
                    value = BitConverter.ToUInt32(image, at) | ((value - (origin + (uint)at + 8)) >> 2 & 0xFFFFFF);
                BitConverter.TryWriteBytes(image.AsSpan(at), value);
            }
            return image;
        }

        private void Pool()
        {
            foreach (var group in literals.GroupBy(entry => entry.Value).ToArray())
            {
                foreach (var (at, _) in group)
                {
                    int offset = position - (at + 8);
                    if (offset is < 0 or > 4095) throw new InvalidOperationException("Literal out of reach: " + group.Key);
                    BitConverter.TryWriteBytes(image.AsSpan(at), BitConverter.ToUInt32(image, at) | (uint)offset);
                }
                Reference(group.Key, 0);
            }
            literals.Clear();
        }

        private void Reference(string value, int kind)
        {
            if (char.IsAsciiDigit(value[0]))
                Emit(value.StartsWith("0x", StringComparison.Ordinal) ? Convert.ToUInt32(value, 16) : uint.Parse(value), value);
            else
            {
                references.Add((position, value, kind));
                Emit(0, value);
            }
        }

        private void Emit(uint word, string line)
        {
            if (word == uint.MaxValue) throw new InvalidOperationException("Not an ARM instruction: " + line);
            BitConverter.TryWriteBytes(image.AsSpan(position), word);
            position += 4;
        }
    }
}
