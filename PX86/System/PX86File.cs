using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PX86
{
    // Every type of px86 file. A new one gets its number here.
    internal enum PX86FileType : byte
    {
        // 0x0_: session recorder
        SessionLog = 0x01,

        // 0x1_: libraries
        ConsoleLibrary = 0x10,
        GameLibrary = 0x11,

        // 0x2_: codes
        PatchCodes = 0x20,       // .pcf: the patches of a game
        CodeLibrary = 0x21,      // .clb: the codes of a game that were added from a search
        CodeList = 0x22,         // .clb: codes a player put together
        CodeListArchive = 0x23,  // .clb: the code lists of a console
        CodeArchive = 0x24       // .clb: the code libraries of a console
    }

    // What a code file says about its game.
    internal readonly record struct CodeGameInfo(string Title, string Details, string File);

    // A px86 file starts with ".px86" and its type. The code files go on with the console's number,
    // what describes the whole file, the number of entries, the position of each, and the entries.
    // An entry may grow at its end: what is not known there is passed over.
    internal static class PX86File
    {
        private const int MaxEntries = 100_000, MaxTextBytes = 1024 * 1024, MaxCodeLines = 64 * 1024;

        internal enum Result { Read, Missing, Unreadable }

        internal static byte[] Magic => ".px86"u8.ToArray();

        internal static void WriteHeader(BinaryWriter writer, PX86FileType type)
        {
            writer.Write(".px86"u8);
            writer.Write((byte)type);
        }

        internal static bool ReadHeader(BinaryReader reader, PX86FileType type) =>
            reader.ReadBytes(5).AsSpan().SequenceEqual(".px86"u8) && reader.ReadByte() == (byte)type;

        // The type of a file's contents, or null when they are not a px86 file.
        internal static PX86FileType? TypeOf(ReadOnlySpan<byte> file) =>
            file.Length > 5 && file.StartsWith(".px86"u8) ? (PX86FileType)file[5] : null;

        internal static bool Save(string path, PX86FileType type, Consoles console, Action<BinaryWriter> describe, int count, Action<BinaryWriter, int> entry)
        {
            using MemoryStream contents = new();
            using BinaryWriter writer = new(contents, Encoding.UTF8);
            WriteHeader(writer, type);
            writer.Write((byte)console);
            describe(writer);
            writer.Write((uint)count);
            long table = contents.Position;
            writer.Seek(count * 4, SeekOrigin.Current);
            uint[] positions = new uint[count];
            for (int i = 0; i < count; i++)
            {
                positions[i] = (uint)contents.Position;
                entry(writer, i);
            }
            contents.Position = table;
            foreach (uint position in positions) writer.Write(position);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temporary = path + ".tmp";
                File.WriteAllBytes(temporary, contents.ToArray());
                File.Move(temporary, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        // Without `entry` only the description is read.
        internal static Result Load(string path, PX86FileType type, Action<BinaryReader> describe, Action<BinaryReader>? entry)
        {
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using BinaryReader reader = new(file, Encoding.UTF8);
                return Read(reader, type, describe, entry) ? Result.Read : Result.Unreadable;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Result.Missing; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return Result.Unreadable; }
        }

        internal static bool Read(BinaryReader reader, PX86FileType type, Action<BinaryReader> describe, Action<BinaryReader>? entry)
        {
            if (!ReadHeader(reader, type)) return false;
            reader.ReadByte();
            describe(reader);
            if (entry == null) return true;
            Stream file = reader.BaseStream;
            uint count = reader.ReadUInt32();
            if (count > MaxEntries || count > (file.Length - file.Position) / 4) return false;
            uint[] positions = new uint[count];
            for (int i = 0; i < positions.Length; i++) positions[i] = reader.ReadUInt32();
            foreach (uint position in positions)
            {
                if (position >= file.Length) return false;
                file.Position = position;
                entry(reader);
            }
            return true;
        }

        internal static void Write(BinaryWriter writer, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }

        internal static string ReadText(BinaryReader reader)
        {
            uint length = reader.ReadUInt32();
            if (length > MaxTextBytes) throw new InvalidDataException();
            byte[] bytes = reader.ReadBytes((int)length);
            if (bytes.Length != length) throw new InvalidDataException();
            return Encoding.UTF8.GetString(bytes);
        }

        internal static void Write(BinaryWriter writer, CodeGameInfo game)
        {
            Write(writer, game.Title);
            Write(writer, game.Details);
            Write(writer, game.File);
        }

        internal static CodeGameInfo ReadGame(BinaryReader reader) => new(ReadText(reader), ReadText(reader), ReadText(reader));

        // The lines of a code.
        private enum CodeForm : byte
        {
            Raw = 0,     // an address and a value of 32 bits each
            Open = 1,    // the same, with digits a player has to fill in
            Foreign = 2  // characters that are no numbers, kept as they are
        }

        private readonly record struct OpenLine(byte AddressDigits, byte ValueDigits, uint Address, uint Value, uint AddressOpen, uint ValueOpen, string Label);

        internal static void WriteCode(BinaryWriter writer, string code)
        {
            string[] lines = code.Length == 0 ? [] : code.Split('\n');
            List<OpenLine> parsed = new(lines.Length);
            bool raw = true, foreign = false;
            foreach (string line in lines)
            {
                if (!Parse(line, out OpenLine read)) { foreign = true; break; }
                raw &= read is { AddressDigits: 8, ValueDigits: 8, AddressOpen: 0, ValueOpen: 0 };
                parsed.Add(read);
            }
            writer.Write((byte)(foreign ? CodeForm.Foreign : raw ? CodeForm.Raw : CodeForm.Open));
            writer.Write((uint)lines.Length);
            if (foreign)
            {
                foreach (string line in lines) Write(writer, line);
                return;
            }
            foreach (OpenLine line in parsed)
            {
                if (!raw)
                {
                    writer.Write(line.AddressDigits);
                    writer.Write(line.ValueDigits);
                }
                writer.Write(line.Address);
                writer.Write(line.Value);
                if (raw) continue;
                writer.Write(line.AddressOpen);
                writer.Write(line.ValueOpen);
                Write(writer, line.Label);
            }
        }

        internal static string ReadCode(BinaryReader reader)
        {
            CodeForm form = (CodeForm)reader.ReadByte();
            uint count = reader.ReadUInt32();
            if (count > MaxCodeLines || form > CodeForm.Foreign) throw new InvalidDataException();
            string[] lines = new string[count];
            for (int i = 0; i < lines.Length; i++)
            {
                if (form == CodeForm.Foreign)
                {
                    lines[i] = ReadText(reader);
                    continue;
                }
                byte addressDigits = 8, valueDigits = 8;
                if (form == CodeForm.Open)
                {
                    addressDigits = reader.ReadByte();
                    valueDigits = reader.ReadByte();
                    if (addressDigits > 8 || valueDigits > 8) throw new InvalidDataException();
                }
                uint address = reader.ReadUInt32(), value = reader.ReadUInt32();
                if (form == CodeForm.Raw)
                {
                    lines[i] = $"{address:X8} {value:X8}";
                    continue;
                }
                uint addressOpen = reader.ReadUInt32(), valueOpen = reader.ReadUInt32();
                string label = ReadText(reader), digits = Digits(value, valueOpen, valueDigits);
                if (label.Length != 0) digits = digits.TrimEnd('?') + label;
                lines[i] = Digits(address, addressOpen, addressDigits) + (addressDigits == 6 ? ":" : " ") + digits;
            }
            return string.Join('\n', lines);
        }

        private static string Digits(uint value, uint open, int count) => string.Create(count, (value, open), static (digits, number) =>
        {
            for (int i = 0; i < digits.Length; i++)
            {
                int shift = (digits.Length - 1 - i) * 4;
                digits[i] = ((number.open >> shift) & 0xF) != 0 ? '?' : "0123456789ABCDEF"[(int)((number.value >> shift) & 0xF)];
            }
        });

        // A named value, such as [Amount:64], stands for the digits that are left.
        private static bool Parse(string line, out OpenLine parsed)
        {
            parsed = default;
            line = line.Trim();
            int gap = line.IndexOfAny([' ', ':']);
            if (gap is not (6 or 8) || (line[gap] == ':') != (gap == 6)) return false;
            string value = line[(gap + 1)..].Trim(), label = string.Empty;
            int bracket = value.IndexOf('[');
            if (bracket >= 0)
            {
                if (bracket >= 8 || !value.EndsWith(']') || value.AsSpan(0, bracket).Contains('?')) return false;
                label = value[bracket..];
                value = value[..bracket].PadRight(8, '?');
            }
            if (value.Length is not (2 or 4 or 8)) return false;
            if (!Number(line.AsSpan(0, gap), out uint address, out uint addressOpen) || !Number(value, out uint data, out uint valueOpen)) return false;
            parsed = new((byte)gap, (byte)value.Length, address, data, addressOpen, valueOpen, label);
            return true;
        }

        private static bool Number(ReadOnlySpan<char> digits, out uint value, out uint open)
        {
            value = open = 0;
            foreach (char digit in digits)
            {
                value <<= 4;
                open <<= 4;
                if (char.IsAsciiHexDigit(digit)) value |= (uint)Convert.ToInt32(digit.ToString(), 16);
                else if (digit is '?' or 'X' or 'x' or 'Y' or 'y' or 'Z' or 'z') open |= 0xF;
                else return false;
            }
            return true;
        }
    }
}
