using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace PX86
{
    // Code lists as text: reading them, and turning the formats that cheat devices use into the
    // lines the cheat engines run (AAAAAAAA DDDDDDDD).
    internal static class CheatText
    {
        private const int MaxLines = 4096; // Of one code, after its repeats are written out.

        // Why the engine cannot run a code, or null.
        internal static string? Problem(string code)
        {
            string[] lines = code.Split('\n');
            for (int i = 0; i < lines.Length; i++)
                if (!EngineLine(lines[i], out _, out _))
                    return lines[i].AsSpan().IndexOfAny('?', '[') >= 0
                        ? $"Line {i + 1} needs a value in place of {lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries).First(word => word.AsSpan().IndexOfAny('?', '[') >= 0)}."
                        : $"PX86 cannot run line {i + 1}: {lines[i].Trim()}";
            Dictionary<uint, string> errors = new();
            Grpc.Cdp.ReadCodes(code, "raw", errors);
            return errors.Count == 0 ? null : errors.MinBy(error => error.Key) is var first ? $"Line {first.Key}: {first.Value}." : null;
        }

        private static bool Hex(ReadOnlySpan<char> text, out uint value) =>
            uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);

        private static bool EngineLine(string line, out uint address, out uint data)
        {
            string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            address = data = 0;
            return words.Length == 2 && words[0].Length == 8 && words[1].Length == 8 && Hex(words[0], out address) && Hex(words[1], out data);
        }

        // One line of a code, tidied, or null when it is something else, such as a name.
        internal static string? CodeLine(string line)
        {
            line = line.Trim();
            if (line.Length is 12 or 16 && line.All(char.IsAsciiHexDigit) && line.Any(char.IsAsciiDigit))
                return line[..8].ToUpperInvariant() + " " + line[8..].ToUpperInvariant();
            string[] words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool ram = words.Length == 1 && line.IndexOf(':') == 6;
            if (ram) words = line.Split(':');
            if (words.Length != 2 || words[0].Length != (ram ? 6 : 8) || !words[0].All(CodeCharacter) || !words[0].Any(char.IsAsciiDigit)) return null;
            bool blank = words[1].Contains('[') && words[1].EndsWith(']');
            if (!blank && (words[1].Length is not (4 or 8) && !(ram && words[1].Length == 2) || !words[1].All(CodeCharacter))) return null;
            return (words[0] + (ram ? ":" : " ") + words[1]).ToUpperInvariant();
        }

        // Published codes mark a value to fill in with these.
        private static bool CodeCharacter(char c) => char.IsAsciiHexDigit(c) || c is '?' or 'X' or 'x' or 'Y' or 'y' or 'Z' or 'z';

        // Names, each with its code lines beneath it. A blank line or the next name ends a code; a
        // name without code is a heading.
        internal static List<PatchFile.Entry> Read(string text, Consoles type)
        {
            List<PatchFile.Entry> entries = new();
            string? name = null;
            List<string> code = new();
            void Finish()
            {
                if (name != null || code.Count != 0)
                    entries.Add(new PatchFile.Entry { Name = name ?? "Unnamed Code", Code = ToEngine(type, string.Join('\n', code)) });
                name = null;
                code.Clear();
            }
            foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = raw.Trim('\uFEFF', ' ', '\t');
                if (line.StartsWith("//")) continue;
                if (line.Length == 0) Finish();
                else if (CodeLine(line) is { } tidy) code.Add(tidy);
                else
                {
                    if (name != null || code.Count != 0) Finish();
                    name = Name(line);
                }
            }
            Finish();
            return CodeListArchive.Join(entries);
        }

        internal static string Name(string text)
        {
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length > CodeListArchive.MaxCodeName ? text[..CodeListArchive.MaxCodeName].TrimEnd() : text;
        }

        // True when two codes test the same place for different values, such as two buttons: one of
        // them turns the effect on and the other off while both run.
        internal static bool ButtonPair(string on, string off)
        {
            if (!EngineLine(on.Split('\n')[0], out uint test, out uint value) || !EngineLine(off.Split('\n')[0], out uint offTest, out uint offValue)) return false;
            return (test >> 28, offTest >> 28) switch
            {
                (0xE, 0xE) => value == offValue && (test & 0xFFFF) != (offTest & 0xFFFF),
                (0xD, 0xD) => test == offTest && value != offValue,
                _ => false
            };
        }

        internal static string Write(IEnumerable<CodeListArchive.Code> codes)
        {
            StringBuilder text = new();
            foreach (PatchFile.Entry code in CodeListArchive.Split(codes))
            {
                text.Append(code.Name).Append("\r\n");
                if (code.Code.Length != 0) text.Append(code.Code.Replace("\n", "\r\n")).Append("\r\n");
                text.Append("\r\n");
            }
            return text.ToString();
        }

        // Null when the file is not one of code lists.
        internal static List<PatchFile.Entry>? Import(string path, Consoles type)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (PX86File.TypeOf(bytes) is { } kind)
            {
                using BinaryReader reader = new(new MemoryStream(bytes));
                List<PatchFile.Entry> patches = new();
                return kind switch
                {
                    PX86FileType.PatchCodes => PX86File.Read(reader, kind, file => PX86File.ReadGame(file), file => patches.Add(PatchFile.ReadEntry(file))) ? patches : null,
                    PX86FileType.CodeLibrary => CodeLibrary.ReadEntries(reader),
                    PX86FileType.CodeList => CodeListArchive.ReadEntries(reader),
                    _ => null
                };
            }
            if (!bytes.AsSpan().StartsWith("CheatersLounge\0"u8))
                return bytes.AsSpan().IndexOf((byte)0) >= 0 ? null : Read(Encoding.UTF8.GetString(bytes), type);

            // A .CLB list: a header of 32 bytes; line count and position of every code, up to an
            // empty pair; the lines; then the names, each ended by a zero.
            List<(int Lines, int Position)> codes = new();
            int at = 32;
            uint Word()
            {
                if (at > bytes.Length - 4) throw new InvalidDataException();
                at += 4;
                return BitConverter.ToUInt32(bytes, at - 4);
            }
            for (; ; )
            {
                uint count = Word(), position = Word();
                if (count == 0 && position == 0) break;
                if (count > MaxLines || position > bytes.Length) throw new InvalidDataException();
                codes.Add(((int)count, (int)position));
            }
            List<PatchFile.Entry> entries = new();
            StringBuilder text = new();
            List<string> texts = new();
            foreach (var (count, position) in codes)
            {
                text.Clear();
                at = position;
                for (int i = 0; i < count; i++) text.Append(i == 0 ? "" : "\n").Append($"{Word():X8} {Word():X8}");
                texts.Add(text.ToString());
            }
            at += 4;
            foreach (string code in texts)
            {
                int end = Array.IndexOf(bytes, (byte)0, Math.Min(at, bytes.Length));
                if (end < 0) end = bytes.Length;
                string name = Name(Encoding.Latin1.GetString(bytes, Math.Min(at, bytes.Length), Math.Max(0, end - at)));
                entries.Add(new PatchFile.Entry { Name = name.Length == 0 ? "Unnamed Code" : name, Code = code });
                at = end + 1;
            }
            return entries;
        }

        // The engine's lines for a code in the format of the console's cheat devices. One that is
        // the engine's already, or that has no equal there, is returned as it is.
        internal static string ToEngine(Consoles type, string code, string device = "")
        {
            if (code.Length == 0) return code;
            string[] lines = code.Split('\n');
            List<string>? converted = type switch
            {
                Consoles.PS1 => FromPS1(lines),
                Consoles.GBA => FromGBA(lines),
                Consoles.Sega => FromGenesis(lines),
                Consoles.NDS when device == "Action Replay" => FromNDS(lines),
                _ => null
            };
            return converted is { Count: > 0 } ? string.Join('\n', converted) : code;
        }

        private static string Compare(uint test, uint address, uint value, int lines, bool wide = true) =>
            wide ? $"E0{lines:X2}{value & 0xFFFF:X4} {test:X}{address & 0x0FFFFFFF:X7}" : $"E1{lines:X2}00{value & 0xFF:X2} {test:X}{address & 0x0FFFFFFF:X7}";

        // AAAAAAAA DDDD
        private static bool ShortLines(string[] lines, out uint[] address, out uint[] value)
        {
            address = new uint[lines.Length];
            value = new uint[lines.Length];
            for (int i = 0; i < lines.Length; i++)
            {
                string[] words = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length != 2 || words[0].Length != 8 || words[1].Length != 4 || !Hex(words[0], out address[i]) || !Hex(words[1], out value[i])) return false;
            }
            return true;
        }

        // A compare holds for the next line only, so it needs to know how many that becomes.
        private static List<string>? FromPS1(string[] lines)
        {
            if (!ShortLines(lines, out uint[] address, out uint[] value)) return null;
            List<string> output = new();
            int compare = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                uint type = address[i] >> 24, a = address[i] & 0x1FFFFF, d = value[i];
                int start = output.Count, held = compare;
                compare = -1;
                switch (type)
                {
                    case 0x30: output.Add($"0{a:X7} 000000{d & 0xFF:X2}"); break;
                    case 0x80: output.Add($"1{a:X7} 0000{d:X4}"); break;
                    case 0x10: output.Add($"3020{d:X4} 0{a:X7}"); break;
                    case 0x11: output.Add($"3030{d:X4} 0{a:X7}"); break;
                    case 0x20: output.Add($"300000{d & 0xFF:X2} 0{a:X7}"); break;
                    case 0x21: output.Add($"301000{d & 0xFF:X2} 0{a:X7}"); break;
                    case 0x50: // 5000nnss vvvv, then the first write: n of them, s bytes apart, v more each time
                    {
                        uint count = (address[i] >> 8) & 0xFF, step = address[i] & 0xFF;
                        if (++i >= lines.Length || address[i] >> 24 is not (0x30 or 0x80)) return null;
                        bool wide = address[i] >> 24 == 0x80;
                        for (uint n = 0; n < count; n++)
                        {
                            uint to = ((address[i] & 0x1FFFFF) + n * step) & 0x1FFFFF, v = value[i] + n * d;
                            output.Add(wide ? $"1{to:X7} 0000{v & 0xFFFF:X4}" : $"0{to:X7} 000000{v & 0xFF:X2}");
                        }
                        break;
                    }
                    case 0xC2: // C2ssssss nnnn, 80dddddd 0000: copy n bytes
                        if (++i >= lines.Length || address[i] >> 24 != 0x80) return null;
                        output.Add($"5{a:X7} {d:X8}");
                        output.Add($"{address[i] & 0x1FFFFF:X8} 00000000");
                        break;
                    case >= 0xD0 and <= 0xD3 or >= 0xE0 and <= 0xE3:
                        compare = output.Count;
                        output.Add(Compare(type & 3, a, d, 1, type < 0xE0));
                        break;
                    default: return null;
                }
                if (held >= 0 && !Hold(output, held, output.Count - start)) return null;
            }
            return output;
        }

        private static List<string>? FromGBA(string[] lines)
        {
            if (!ShortLines(lines, out uint[] address, out uint[] value)) return null;
            List<string> output = new();
            int compare = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                uint a = address[i] & 0x0FFFFFFF, d = value[i];
                int start = output.Count, held = compare;
                compare = -1;
                if (a >> 24 is not (2 or 3)) return null;
                switch (address[i] >> 28)
                {
                    case 0x2: output.Add($"7{a:X7} 0010{d:X4}"); break;
                    case 0x3: output.Add($"0{a:X7} 000000{d & 0xFF:X2}"); break;
                    case 0x4: // 4aaaaaaa vvvv, iiiinnnn ssss: n writes, s bytes apart, i more each time
                    {
                        if (++i >= lines.Length || (address[i] & 0xFFFF) > MaxLines) return null;
                        for (uint n = 0; n < (address[i] & 0xFFFF); n++)
                            output.Add($"1{(a + n * value[i]) & 0x0FFFFFFF:X7} 0000{(d + n * (address[i] >> 16)) & 0xFFFF:X4}");
                        break;
                    }
                    case 0x6: output.Add($"7{a:X7} 0030{d:X4}"); break;
                    case 0x8: output.Add($"1{a:X7} 0000{d:X4}"); break;
                    case 0xE: output.Add($"3020{d:X4} 0{a:X7}"); break;
                    case 0x7 or 0xA or 0xB or 0xC or 0xF:
                        compare = output.Count;
                        output.Add(Compare((address[i] >> 28) switch { 0x7 => 0u, 0xA => 1, 0xB => 3, 0xC => 2, _ => 7 }, a, d, 1));
                        break;
                    default: return null;
                }
                if (held >= 0 && !Hold(output, held, output.Count - start)) return null;
            }
            return output;
        }

        private static bool Hold(List<string> output, int compare, int lines)
        {
            if (lines is 0 or > 0xFF) return false;
            output[compare] = output[compare][..2] + lines.ToString("X2") + output[compare][4..];
            return true;
        }

        // AAAAAA:DD and AAAAAA:DDDD, in work RAM.
        private static List<string>? FromGenesis(string[] lines)
        {
            List<string> output = new();
            foreach (string line in lines)
            {
                string[] words = line.Split(':');
                if (words.Length != 2 || words[0].Length != 6 || words[1].Length is not (2 or 4) || !Hex(words[0], out uint a) || !Hex(words[1], out uint d) ||
                    a < 0xE00000 || words[1].Length == 4 && (a & 1) != 0) return null;
                output.Add(words[1].Length == 4 ? $"1{a | 0xFF0000:X7} 0000{d:X4}" : $"0{a | 0xFF0000:X7} 000000{d:X2}");
            }
            return output;
        }

        private static List<string>? FromNDS(string[] lines)
        {
            List<string> output = new();
            Stack<int> open = new();
            uint offset = 0;
            bool rest = false; // A 32-bit compare holds for the rest of the code: nothing may follow its end.
            bool Close()
            {
                int compare = open.Pop();
                return output[compare][0] == 'C' ? rest = true : Hold(output, compare, output.Count - compare - 1);
            }
            for (int i = 0; i < lines.Length; i++)
            {
                if (!EngineLine(lines[i], out uint address, out uint data)) return null;
                uint type = address >> 28, a = (address + offset) & 0x0FFFFFFF;
                if (type is 0 or 1 or 2 or 5 or >= 7 and <= 0xA or 0xE && (a >> 24 != 2 || rest)) return null;
                switch (type)
                {
                    case 0x0: output.Add($"2{a:X7} {data:X8}"); break;
                    case 0x1: output.Add($"1{a:X7} 0000{data & 0xFFFF:X4}"); break;
                    case 0x2: output.Add($"0{a:X7} 000000{data & 0xFF:X2}"); break;
                    case 0x5:
                        if (open.Count != 0) return null;
                        open.Push(output.Count);
                        output.Add($"C{a:X7} {data:X8}");
                        break;
                    case >= 0x7 and <= 0xA: // With a mask the engine has no equal.
                        if (data >> 16 != 0) return null;
                        open.Push(output.Count);
                        output.Add(Compare(type switch { 0x7 => 2u, 0x8 => 3, 0x9 => 0, _ => 1 }, a, data, 0));
                        break;
                    case 0xE: // n bytes, eight to a line
                        if (data == 0 || data > MaxLines * 4) return null;
                        for (uint n = 0; n < data; n += 8)
                        {
                            if (++i >= lines.Length || !EngineLine(lines[i], out uint low, out uint high)) return null;
                            for (uint b = 0; b < Math.Min(8, data - n);)
                            {
                                uint word = b < 4 ? low : high, to = a + n + b;
                                if (data - n - b >= 4) { output.Add($"2{to:X7} {word:X8}"); b += 4; }
                                else { output.Add($"0{to:X7} 000000{(word >> (int)(b % 4 * 8)) & 0xFF:X2}"); b++; }
                            }
                        }
                        break;
                    case 0xD when address == 0xD0000000 && open.Count != 0:
                        if (!Close()) return null;
                        break;
                    case 0xD when address == 0xD2000000:
                        while (open.Count != 0) if (!Close()) return null;
                        offset = 0;
                        break;
                    case 0xD when address == 0xD3000000: offset = data; break;
                    case 0xD when address == 0xDC000000: offset += data; break;
                    default: return null;
                }
            }
            while (open.Count != 0) if (!Close()) return null;
            return output;
        }
    }
}
