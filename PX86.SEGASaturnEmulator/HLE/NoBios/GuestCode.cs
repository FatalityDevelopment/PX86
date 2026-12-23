using System.Buffers.Binary;

namespace PX86.SEGASaturnEmulator.HLE.NoBios
{
    // Lays out SH-2 source for the replacement BIOS: labels, literal words and data around the
    // instructions the shared SH-2 assembler encodes.
    //   name:                       a label
    //   mov.l =value|label,rN       the word, from the next .pool
    //   bra/bsr/bt/bf label         a branch
    //   .word value|label           data
    //   .space bytes                zeros
    //   .org address                continues there
    //   .pool                       the literals so far (code must not run into it)
    internal sealed class GuestCode(uint origin, int size)
    {
        private readonly byte[] image = new byte[size];
        private readonly Dictionary<string, uint> labels = [];
        private readonly List<(int At, string Target, string? Branch)> references = [];
        private readonly List<(int At, string Value)> literals = [];
        private int position;

        internal uint Address(string label) => labels[label];

        internal void Define(string label, uint address) => labels.Add(label, address);

        internal void Data(string label, ReadOnlySpan<byte> data)
        {
            Align();
            labels.Add(label, origin + (uint)position);
            data.CopyTo(image.AsSpan(position));
            position += data.Length;
            Align();
        }

        internal void Code(string source)
        {
            foreach (string raw in source.Split('\n'))
            {
                int comment = raw.IndexOf(';');
                string line = (comment >= 0 ? raw[..comment] : raw).Trim();
                if (line.Length == 0) continue;
                if (line.EndsWith(':')) { labels.Add(line[..^1], origin + (uint)position); continue; }
                if (line == ".pool") { Pool(); continue; }
                int blank = line.IndexOf(' ');
                string op = blank < 0 ? line : line[..blank];
                string operands = blank < 0 ? string.Empty : line[(blank + 1)..].Trim();
                if (op == ".word") { Word(operands); continue; }
                if (op == ".org")
                {
                    int next = (int)(Convert.ToUInt32(operands, 16) - origin);
                    if (next < position || literals.Count != 0) throw new InvalidOperationException("Misplaced code: " + operands);
                    position = next;
                    continue;
                }
                if (op == ".space") { Align(); position += int.Parse(operands); continue; }
                if (operands.StartsWith('='))
                {
                    int comma = operands.IndexOf(',');
                    literals.Add((position, operands[1..comma]));
                    Emit(Encode($"{op} @(0,pc),{operands[(comma + 1)..]}"));
                    continue;
                }
                if (op is "bra" or "bsr" or "bt" or "bf" or "bt/s" or "bf/s")
                {
                    references.Add((position, operands, op));
                    Emit(0);
                    continue;
                }
                Emit(Encode(line));
            }
        }

        internal byte[] Build()
        {
            Pool();
            foreach (var (at, target, branch) in references)
            {
                uint value = labels[target];
                if (branch == null) BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(at), value);
                else BinaryPrimitives.WriteUInt16BigEndian(image.AsSpan(at), Encode($"{branch} {(int)(value - (origin + (uint)at + 4))}"));
            }
            return image;
        }

        private void Pool()
        {
            Align();
            foreach (var group in literals.GroupBy(entry => entry.Value).ToArray())
            {
                foreach (var (at, _) in group)
                {
                    int words = (position - ((at & ~3) + 4)) / 4;
                    if (words > 255) throw new InvalidOperationException("Literal out of reach: " + group.Key);
                    image[at + 1] = (byte)words;
                }
                Word(group.Key);
            }
            literals.Clear();
        }

        private void Word(string value)
        {
            Align();
            uint word = 0;
            if (char.IsAsciiDigit(value[0]) || value[0] == '-') word = value.StartsWith("0x", StringComparison.Ordinal) ? Convert.ToUInt32(value, 16) : (uint)int.Parse(value);
            else references.Add((position, value, null));
            BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(position), word);
            position += 4;
        }

        private void Align() => position = (position + 3) & ~3;

        private void Emit(ushort word)
        {
            BinaryPrimitives.WriteUInt16BigEndian(image.AsSpan(position), word);
            position += 2;
        }

        private static ushort Encode(string line)
        {
            uint word = PX86.SH2.Assemble(line);
            return word != 0 ? (ushort)word : throw new InvalidOperationException("Not an SH-2 instruction: " + line);
        }
    }
}
