using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PX86.Grpc;

// Symbols from the files a developer has beside the game: "game.elf", "game.map" and "game.sym" next
// to "game.iso". ELF32 symbol tables, CodeWarrior and GNU ld maps, and lists of "address name"
// (no$, nm) or "bank:address name" (RGBDS). Their addresses are the first CPU's.
internal static class SymbolMaps
{
    private const long MostBytes = 256L << 20;
    private static readonly string[] Extensions = [".elf", ".map", ".sym"];
    private static readonly object gate = new();
    private static GrpcAdapter? owner;
    private static (string Path, DateTime Time)[] files = [];
    private static IReadOnlyList<ConsoleSymbol> symbols = [];

    // The files there are for the active game (an ELF that is the game itself is the console's to read).
    private static IEnumerable<string> Files(GrpcAdapter target)
    {
        string game = target.GamePath;
        if (game.Length == 0 || target.Spaces.Length == 0) yield break;
        foreach (string extension in Extensions)
        {
            string path = Path.ChangeExtension(game, extension);
            if (!(target.SupportsSymbols && path.Equals(game, StringComparison.OrdinalIgnoreCase)) && File.Exists(path)) yield return path;
        }
    }

    internal static bool Any(GrpcAdapter target) => Files(target).Any();

    // Read once, and again when a file changes.
    internal static IReadOnlyList<ConsoleSymbol> Of(GrpcAdapter target)
    {
        var now = Files(target).Select(path => (path, File.GetLastWriteTimeUtc(path))).ToArray();
        lock (gate)
        {
            if (owner == target && now.SequenceEqual(files)) return symbols;
            List<ConsoleSymbol> read = new();
            foreach (var (path, _) in now)
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length > MostBytes) continue;
                    byte[] data = File.ReadAllBytes(path);
                    string name = Path.GetFileName(path);
                    if (data.AsSpan().StartsWith("\u007fELF"u8)) ReadElf(target, data, "elf:" + name, read);
                    else if (!path.EndsWith(".elf", StringComparison.OrdinalIgnoreCase)) ReadText(target, data, "map:" + name, read);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // being written: its time will change
            // A map and an ELF of one build name the same places.
            symbols = read.DistinctBy(s => (s.Space, s.Address, s.Name)).OrderBy(s => (s.Space, s.Address)).ToArray();
            (owner, files) = (target, now);
            return symbols;
        }
    }

    // A CPU address (sign-extended ones too) as the first CPU's bus has it.
    private static void Add(GrpcAdapter target, List<ConsoleSymbol> read, string name, ulong address, ulong size, ConsoleSymbolKind kind, string source)
    {
        int bus = target.BusSpace(0);
        if (bus < 0 || name.Length == 0 || address >> 32 is not (0 or 0xFFFFFFFF)) return;
        ulong offset = (uint)address;
        if (offset < target.Spaces[bus].Size) read.Add(new ConsoleSymbol(name, bus, offset, size, kind, source));
    }

    private static void ReadElf(GrpcAdapter target, ReadOnlySpan<byte> file, string source, List<ConsoleSymbol> read)
    {
        // 32-bit, linked (an object file's symbols have no addresses yet).
        if (file.Length < 52 || file[4] != 1 || file[5] is not (1 or 2)) return;
        bool big = file[5] == 2;
        if (Half(file, 16) == 1) return;
        bool arm = Half(file, 18) == 40;
        uint table = Word(file, 32);
        int entry = Half(file, 46), count = Half(file, 48);
        if (entry < 40 || (ulong)table + (ulong)entry * (uint)count > (ulong)file.Length) return;
        for (int i = 0; i < count; i++)
        {
            var section = file.Slice((int)table + i * entry, entry);
            if (Word(section, 4) != 2) continue; // SHT_SYMTAB
            uint link = Word(section, 24);
            if (link >= (uint)count) continue;
            var entries = Contents(file, section);
            var names = Contents(file, file.Slice((int)table + (int)link * entry, entry));
            for (; entries.Length >= 16; entries = entries[16..])
            {
                uint at = Word(entries, 0), value = Word(entries, 4);
                int type = entries[12] & 15, index = Half(entries, 14);
                // Named places in a section: functions, objects, labels.
                if (type > 2 || index == 0 || index >= 0xFF00 || at >= (uint)names.Length) continue;
                var text = names[(int)at..];
                int end = text.IndexOf((byte)0);
                if (end <= 0) continue;
                string name = Encoding.UTF8.GetString(text[..end]);
                if (name[0] == '$' || name.StartsWith(".L")) continue; // the assembler's own
                if (arm && type == 2) value &= ~1u; // the thumb bit
                Add(target, read, name, value, Word(entries, 8),
                    type switch { 1 => ConsoleSymbolKind.Data, 2 => ConsoleSymbolKind.Function, _ => ConsoleSymbolKind.Label }, source);
            }
        }

        ushort Half(ReadOnlySpan<byte> data, int at) => big ? BinaryPrimitives.ReadUInt16BigEndian(data[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
        uint Word(ReadOnlySpan<byte> data, int at) => big ? BinaryPrimitives.ReadUInt32BigEndian(data[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
        ReadOnlySpan<byte> Contents(ReadOnlySpan<byte> file, ReadOnlySpan<byte> section)
        {
            uint offset = Word(section, 16), size = Word(section, 20);
            return (ulong)offset + size <= (ulong)file.Length ? file.Slice((int)offset, (int)size) : default;
        }
    }

    // A line at a time: which kind of list it is shows in what came before.
    private static void ReadText(GrpcAdapter target, byte[] data, string source, List<ConsoleSymbol> read)
    {
        bool codeWarrior = false, gnu = false, over = false;
        string section = "";
        using var lines = new StreamReader(new MemoryStream(data), Encoding.UTF8);
        while (lines.ReadLine() is { } line)
        {
            if (line.Contains('\0')) return; // not text
            if (line.EndsWith(" section layout"))
            {
                codeWarrior = true;
                over = false;
                section = line[..line.IndexOf(' ')];
                continue;
            }
            if (line.StartsWith("Linker script and memory map")) { gnu = true; continue; }
            string[] words = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            if (codeWarrior)
            {
                if (line.Trim() == "Memory map:") over = true;
                if (!over) CodeWarriorLine(words);
            }
            else if (gnu) GnuLine(line, words);
            else PlainLine(line, words);
        }

        // "00000000 0000a4 80003100 [00000100]  4 main 	main.o": offset, size, address, (place in the
        // file), alignment; an entry inside a function has no alignment. Unused ones have no address.
        void CodeWarriorLine(string[] words)
        {
            if (words.Length < 4 || words[2].Length != 8 || !Hex(words[0], out _) || !Hex(words[1], out ulong size) || !Hex(words[2], out ulong address)) return;
            int at = 3;
            if (words.Length > at + 1 && words[at].Length == 8 && Hex(words[at], out _)) at++;
            if (words.Length > at + 1 && words[at].All(char.IsAsciiDigit)) at++;
            string name = words[at];
            if (name[0] is '.' or '*' || size == 0 && !words.Contains("(entry")) return;
            Add(target, read, name, address, size, KindOf(section), source);
        }

        // " .text.main  0x80001000  0x100 main.o" is a piece of a section; "  0x80001000  main" a symbol
        // in it, "  0x80001000  _end = ." one the script sets.
        void GnuLine(string line, string[] words)
        {
            if (words[0][0] == '.')
            {
                section = words[0];
                return;
            }
            if (!char.IsWhiteSpace(line[0]) || words.Length < 2 || !words[0].StartsWith("0x") || !Hex(words[0], out ulong address)) return;
            bool set = words.Length > 2 && words[2] == "=";
            // At 0 are the sections left out and the debug information.
            if (words.Length != 2 && !set || address == 0 || words[1].StartsWith("0x") || words[1][0] is '.' or '(' or '*') return;
            Add(target, read, words[1], address, 0, set ? ConsoleSymbolKind.Label : KindOf(section), source);
        }

        void PlainLine(string line, string[] words)
        {
            if (words.Length < 2 || line[0] is ';' or '#' or '[') return;
            string name = words[1], place = words[0];
            var kind = ConsoleSymbolKind.Label;
            // nm: "80001000 T main".
            if (words.Length > 2 && name.Length == 1 && char.IsAsciiLetter(name[0]) && words[2][0] != ';')
            {
                kind = char.ToLowerInvariant(name[0]) switch
                {
                    't' => ConsoleSymbolKind.Function, 'd' or 'b' or 'r' or 's' or 'g' => ConsoleSymbolKind.Data, _ => ConsoleSymbolKind.Label
                };
                name = words[2];
            }
            else if (words.Length > 2 && words[2][0] != ';') return;
            if (name[0] is '.' or ';') return; // no$'s ".dbl:0010" says what data is
            int colon = place.IndexOf(':');
            if (colon > 0)
            {
                if (Hex(place[..colon], out ulong bank) && Hex(place[(colon + 1)..], out ulong address)) Banked(name, bank, address);
            }
            else if (place.TrimStart('$').Length >= 4 && Hex(place, out ulong address)) Add(target, read, name, address, 0, kind, source);
        }

        // Where a bank's address is in its memory, for the consoles whose banks are of one size.
        void Banked(string name, ulong bank, ulong address)
        {
            string isa = target.Processors[0].Isa;
            if (isa == "65816" && address < 0x10000 && bank < 0x100) Add(target, read, name, bank << 16 | address, 0, ConsoleSymbolKind.Label, source);
            if (isa != "sm83" || address >= 0x10000 || bank >= 0x1000) return;
            var (memory, offset) = address switch
            {
                < 0x4000 => ("rom", address), < 0x8000 => ("rom", bank * 0x4000 + (address & 0x3FFF)),
                >= 0xA000 and < 0xC000 => ("sram", bank * 0x2000 + (address & 0x1FFF)),
                >= 0xC000 and < 0xD000 => ("wram", address & 0xFFF), >= 0xD000 and < 0xE000 => ("wram", Math.Max(1, bank) * 0x1000 + (address & 0xFFF)),
                _ => ("", address)
            };
            int space = Array.FindIndex(target.Spaces, s => !s.Bus && s.Id == memory);
            if (memory.Length == 0) Add(target, read, name, address, 0, ConsoleSymbolKind.Label, source);
            else if (space >= 0 && offset < target.Spaces[space].Size)
                read.Add(new ConsoleSymbol(name, space, offset, 0, ConsoleSymbolKind.Label, source));
        }
    }

    private static ConsoleSymbolKind KindOf(string section) =>
        section.StartsWith(".text") || section.StartsWith(".init") || section.StartsWith(".fini") ? ConsoleSymbolKind.Function
        : section.StartsWith(".data") || section.StartsWith(".bss") || section.StartsWith(".rodata") || section.StartsWith(".sdata") || section.StartsWith(".sbss") ? ConsoleSymbolKind.Data
        : ConsoleSymbolKind.Label;

    private static bool Hex(string text, out ulong value) => ulong.TryParse(
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text.AsSpan(2) : text[0] == '$' ? text.AsSpan(1) : text,
        NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
}
