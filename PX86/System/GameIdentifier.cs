using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CHDSharp;
using CHDSharp.Models;
using static PX86.MediaIdentifier;

namespace PX86
{
    // The serial its manufacturer gave a game, read from the game. Never made from a file name or a title.
    public static class GameIdentifier
    {
        private const int HeadBytes = 0x10200;
        private static readonly string ParameterFile = Path.Combine("sce_sys", "param.sfo");
        private static readonly long[] XboxPartitions = [0, 0x18300000 / DiscSector, 0x2080000 / DiscSector, 0xFD90000 / DiscSector];

        // SLUS_200.02, with the mistakes discs have in it: SLUS_20002, SLUS-200.02, SLUSP200.02
        private static readonly Regex SonyProgram = new(@"(?<![A-Z])([A-Z]{4})[_\-. ]?P?[_\-. ]?((?:\d[._]?){5})(?!\d)", RegexOptions.IgnoreCase);
        private static readonly Regex BootLine = new(@"^\s*BOOT2?\s*=\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        private static readonly Regex ContentId = new(@"^[A-Z]{2}\d{4}-([A-Z]{4})(\d{5})_");
        private static readonly Regex SegaKind = new(@"^(?:(?:GM|AI|OS|BR|SF)\s+)?(?:(?:GM|GK|MK)\s*(?=0000))?", RegexOptions.IgnoreCase);
        // The dashes some discs leave out, and the T: T40301N00, 17707N, MK81091
        private static readonly Regex SegaDiscNumber = new(@"^(?:T?-?(?<number>\d{3,6}[A-Z])|(?<maker>MK|GS|HDR)-?(?<number>\d{4,5}))-?(?<revision>\d{2})?$");

        // path: a game file, a folder with the files of a game, or a disc drive. Null: the game has no serial in it.
        public static string? Identify(MediaSystem system, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                if (path.StartsWith(@"\\.\", StringComparison.Ordinal)) return FromDrive(system, path);
                path = Path.GetFullPath(path);
                return Directory.Exists(path) ? FromFolder(system, path) : File.Exists(path) ? FromFile(system, path) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or
                NotSupportedException or FormatException or OverflowException or JsonException or System.Security.SecurityException)
            {
                return null;
            }
        }

        private static string? FromDrive(MediaSystem system, string device)
        {
            using var handle = File.OpenHandle(device, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return FromDisc(system, (sector, data) => ReadAt(handle, sector * DiscSector, data));
        }

        private static string? FromFolder(MediaSystem system, string folder)
        {
            if (Path.GetPathRoot(folder) == folder && new DriveInfo(folder) is { DriveType: DriveType.CDRom, IsReady: true })
                try { if (FromDrive(system, @"\\.\" + folder.TrimEnd('\\')) is { } disc) return disc; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

            if (FromFiles(system, name => ReadFile(folder, name), Directory.EnumerateFiles(folder).Select(file => Path.GetFileName(file)!)) is { } serial) return serial;

            // The images of one game
            string? found = null;
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                if (MediaIdentifier.Identify(file) != system || Identify(system, file) is not { } one) continue;
                if (found != null && found != one) return null;
                found = one;
            }
            return found;
        }

        private static string? FromFile(MediaSystem system, string path)
        {
            using FileStream file = Open(path);
            byte[] buffer = new byte[HeadBytes];
            ReadOnlySpan<byte> head = buffer.AsSpan(0, file.ReadAtLeast(buffer, buffer.Length, false));
            if (head.Length < 0x200) return FromSheet(system, path, head);

            if (head.StartsWith("PK\u0003\u0004"u8))
            {
                using ZipArchive zip = new(file, ZipArchiveMode.Read, true);
                return FromFiles(system, name => ReadFile(zip, name), zip.Entries.Select(entry => entry.FullName));
            }
            if (head.StartsWith("MComprHD"u8)) return FromCHD(system, path);
            if (FromCartridge(system, file, head) is { } cartridge) return cartridge;
            if (FromPackage(system, file, head) is { } package) return package;
            if (NintendoDiscStart(file, head) is { } start) return NintendoDisc(system, start);
            if (CompressedSectors(file, head) is { } sectors) return FromDisc(system, sectors);
            if (FromSheet(system, path, head) is { } sheet) return sheet;
            foreach (SectorReader read in ImageSectors(file, 0))
                if (FromDisc(system, read) is { } serial) return serial;
            return system is MediaSystem.Saturn or MediaSystem.Dreamcast ? FindSegaDisc(system, file) : null;
        }

        private static string? FromSheet(MediaSystem system, string path, ReadOnlySpan<byte> head)
        {
            if (head.Contains((byte)0) || head.Length == HeadBytes) return null;
            string text = Encoding.UTF8.GetString(head);
            if (CueLine.IsMatch(text))
            {
                foreach (CueSheet.Track track in CueSheet.Open(path).Tracks)
                {
                    if (track.Audio) continue;
                    using FileStream file = Open(track.Path);
                    foreach (SectorReader read in ImageSectors(file, (long)track.Index1 * RawSector))
                        if (FromDisc(system, read) is { } serial) return serial;
                }
                return null;
            }
            foreach (Match track in GdiData.Matches(text))
            {
                string name = track.Groups[1].Success ? track.Groups[1].Value : track.Groups[2].Value;
                using FileStream file = Open(Path.GetFullPath(name, Path.GetDirectoryName(path)!));
                foreach (SectorReader read in ImageSectors(file, long.Parse(track.Groups[3].Value)))
                    if (FromDisc(system, read) is { } serial) return serial;
            }
            return null;
        }

        private static string? FromCHD(MediaSystem system, string path)
        {
            using (CHDImage cd = new())
                if (cd.Open(path, true) == 0)
                {
                    foreach (CHDImage.Track track in cd.Tracks)
                        if (!track.Audio && FromDisc(system, (sector, data) => cd.ReadSector((int)(track.Start + sector), data) == 0) is { } serial) return serial;
                    return null;
                }

            if (ChdFile.Open(path, out ChdFile? dvd) != ChdError.Chderrnone || dvd == null) return null;
            using (dvd) return dvd.UnitBytes == DiscSector ? FromDisc(system, DvdSectors(dvd)) : null;
        }

        private static string? FromDisc(MediaSystem system, SectorReader read)
        {
            byte[] sector = new byte[DiscSector];
            switch (system)
            {
                case MediaSystem.GameCube or MediaSystem.Wii: return read(0, sector) ? NintendoDisc(system, sector) : null;
                case MediaSystem.Saturn or MediaSystem.Dreamcast or MediaSystem.SegaCD: return read(0, sector) ? SegaDisc(system, sector) : null;
                case MediaSystem.Xbox or MediaSystem.Xbox360:
                    foreach (long partition in XboxPartitions)
                        if (read(partition + 32, sector) && sector.AsSpan().StartsWith("MICROSOFT*XBOX*MEDIA"u8))
                            return XboxProgram(system, ReadXboxFile(read, partition, sector, system == MediaSystem.Xbox ? "default.xbe" : "default.xex"));
                    return null;
            }

            if (!read(16, sector) || !sector.AsSpan().StartsWith("\u0001CD001"u8)) return null;
            byte[] root = sector.AsSpan(156, 34).ToArray();
            return FromFiles(system, name =>
            {
                byte[] entry = root;
                foreach (string part in name.Split('\\', '/'))
                {
                    byte[]? next = null;
                    foreach (var (found, record) in DiscEntries(read, entry))
                        if (found.Equals(part, StringComparison.OrdinalIgnoreCase)) { next = record; break; }
                    if (next == null) return null;
                    entry = next;
                }
                return (entry[25] & 2) != 0 ? [] : ReadExtent(read, U32LE(entry, 2), U32LE(entry, 10));
            }, DiscEntries(read, root).Select(entry => entry.Name));
        }

        private static IEnumerable<(string Name, byte[] Record)> DiscEntries(SectorReader read, byte[] folder)
        {
            if ((folder[25] & 2) == 0) yield break;
            byte[] data = ReadExtent(read, U32LE(folder, 2), U32LE(folder, 10));
            for (int at = 0; at + 33 < data.Length;)
            {
                int length = data[at];
                if (length == 0) { at = (at / DiscSector + 1) * DiscSector; continue; }
                if (at + length > data.Length || 33 + data[at + 32] > length) yield break;
                yield return (Encoding.ASCII.GetString(data, at + 33, data[at + 32]).Split(';')[0].TrimEnd('.'), data[at..(at + length)]);
                at += length;
            }
        }

        private static byte[]? ReadXboxFile(SectorReader read, long partition, byte[] volume, string name)
        {
            byte[] folder = ReadExtent(read, partition + U32LE(volume, 20), U32LE(volume, 24));
            for (int at = Encoding.Latin1.GetString(folder).IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 14;
                 at = Encoding.Latin1.GetString(folder).IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
                if (folder[at - 1] == name.Length) return ReadExtent(read, partition + U32LE(folder, at - 10), U32LE(folder, at - 6));
            return null;
        }

        private static string? FromFiles(MediaSystem system, Func<string, byte[]?> read, IEnumerable<string> names)
        {
            switch (system)
            {
                case MediaSystem.PS1 or MediaSystem.PS2:
                    if (read("SYSTEM.CNF") is { } configuration)
                        foreach (Match line in BootLine.Matches(Encoding.ASCII.GetString(configuration)))
                            if (SonySerial(line.Groups[1].Value) is { } boot) return boot;
                    // The program of some discs has another name, beside a file with the serial.
                    string[] serials = names.Where(name => SonyProgram.Match(name) is { Success: true, Index: 0 } match && match.Length == name.Length)
                        .Select(name => SonySerial(name)!).Distinct().ToArray();
                    return serials.Length == 1 ? serials[0] : null;
                case MediaSystem.PSP:
                    if (read("UMD_DATA.BIN") is { } umd && SonySerial(Encoding.ASCII.GetString(umd).Split('|')[0]) is { } disc) return disc;
                    return Parameter(read(Path.Combine("PSP_GAME", "PARAM.SFO")) ?? read("PARAM.SFO"), "DISC_ID");
                case MediaSystem.PS3: return Parameter(read(Path.Combine("PS3_GAME", "PARAM.SFO")) ?? read("PARAM.SFO"), "TITLE_ID");
                case MediaSystem.Vita or MediaSystem.PS4: return Parameter(read(ParameterFile), "TITLE_ID");
                case MediaSystem.PS5:
                    if (read(Path.Combine("sce_sys", "param.json")) is not { Length: > 0 } json) return null;
                    using (JsonDocument document = JsonDocument.Parse(json))
                        return document.RootElement.TryGetProperty("titleId", out JsonElement title) ? SonySerial(title.GetString() ?? "") : null;
                case MediaSystem.Xbox: return XboxProgram(system, read("default.xbe"));
                case MediaSystem.Xbox360: return XboxProgram(system, read("default.xex"));
                case MediaSystem.GameCube or MediaSystem.Wii: return read(Path.Combine("sys", "boot.bin")) is { Length: >= 0x20 } start ? NintendoDisc(system, start) : null;
                case MediaSystem.Saturn or MediaSystem.Dreamcast: return read("IP.BIN") is { Length: >= 0x100 } header ? SegaDisc(system, header) : null;
                default: return null;
            }
        }

        private static string? SonySerial(string text)
        {
            Match match = SonyProgram.Match(text);
            if (!match.Success) return null;
            return match.Groups[1].Value.ToUpperInvariant() + "-" + match.Groups[2].Value.Replace(".", "").Replace("_", "");
        }

        private static string? Parameter(byte[]? data, string name)
        {
            if (data == null || !IsParameters(data)) return null;
            int keys = (int)U32LE(data, 8), values = (int)U32LE(data, 12), count = (int)U32LE(data, 16);
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> entry = data.AsSpan(20 + i * 16, 16);
                if (Text(data.AsSpan(keys + BinaryPrimitives.ReadUInt16LittleEndian(entry))) != name) continue;
                return SonySerial(Text(data.AsSpan(values + (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]))));
            }
            return null;
        }

        // Two letters of the publisher and the number it gave the game, as printed on the disc: MS-004
        private static string? XboxProgram(MediaSystem system, byte[]? program)
        {
            if (program == null || program.Length < 0x180) return null;
            if (system == MediaSystem.Xbox)
            {
                if (!program.AsSpan().StartsWith("XBEH"u8)) return null;
                uint at = U32LE(program, 0x118) - U32LE(program, 0x104);
                return at <= program.Length - 12 ? XboxSerial(U32LE(program, (int)at + 8)) : null;
            }
            if (!program.AsSpan().StartsWith("XEX"u8)) return null;
            uint count = U32BE(program, 0x14);
            for (int i = 0; i < count && 0x20 + i * 8 <= program.Length; i++)
                if (U32BE(program, 0x18 + i * 8) == 0x00040006 && U32BE(program, 0x1C + i * 8) is var at && at <= program.Length - 16)
                    return XboxSerial(U32BE(program, (int)at + 12));
            return null;
        }

        private static string? XboxSerial(uint title)
        {
            char first = (char)(title >> 24), second = (char)(title >> 16 & 0xFF);
            return char.IsAsciiLetterOrDigit(first) && char.IsAsciiLetterOrDigit(second) && (title & 0xFFFF) != 0 ? $"{first}{second}-{title & 0xFFFF:000}" : null;
        }

        private static string? FromPackage(MediaSystem system, FileStream file, ReadOnlySpan<byte> head)
        {
            switch (system)
            {
                case MediaSystem.Xbox or MediaSystem.Xbox360 when head.StartsWith("XBEH"u8) || head.StartsWith("XEX"u8): return XboxProgram(system, head.ToArray());
                case MediaSystem.Xbox360 when head.StartsWith("LIVE"u8) || head.StartsWith("PIRS"u8) || head.StartsWith("CON "u8):
                    return XboxSerial(BinaryPrimitives.ReadUInt32BigEndian(head[0x360..]));
                case MediaSystem.PS1 or MediaSystem.PSP when head.StartsWith("\0PBP"u8):
                {
                    byte[] title = new byte[16];
                    uint content = BinaryPrimitives.ReadUInt32LittleEndian(head[0x24..]);
                    if (system == MediaSystem.PS1 && ReadAt(file.SafeFileHandle, content, title))
                    {
                        // The serial of the original disc, or of the first of several
                        int place = title.AsSpan().StartsWith("PSTITLEI"u8) ? 0x264 : 0x400;
                        if (ReadAt(file.SafeFileHandle, content + place, title) && SonySerial(Encoding.ASCII.GetString(title)) is { } disc) return disc;
                    }
                    uint start = BinaryPrimitives.ReadUInt32LittleEndian(head[8..]), end = BinaryPrimitives.ReadUInt32LittleEndian(head[12..]);
                    if (end <= start || end - start > 1 << 16) return null;
                    byte[] parameters = new byte[end - start];
                    return ReadAt(file.SafeFileHandle, start, parameters) ? Parameter(parameters, "DISC_ID") : null;
                }
                case MediaSystem.PS1 or MediaSystem.PSP or MediaSystem.PS3 or MediaSystem.Vita when head.StartsWith("\u007fPKG"u8): return FromContentId(head[0x30..]);
                case MediaSystem.PS4 when head.StartsWith("\u007fCNT"u8): return FromContentId(head[0x40..]);
                case MediaSystem.Wii when BinaryPrimitives.ReadUInt32BigEndian(head) == 0x20:
                {
                    // Certificates, a list of revoked ones, the ticket, then the title's description
                    long at = 0x40;
                    for (int part = 8; part <= 16; part += 4) at += (BinaryPrimitives.ReadUInt32BigEndian(head[part..]) + 63L) & ~63L;
                    byte[] id = new byte[8];
                    return ReadAt(file.SafeFileHandle, at + 0x18C, id) ? NintendoCode(id.AsSpan(4)) : null;
                }
                case MediaSystem.WiiU when head.StartsWith("WUP-"u8): return Text(head[..10]);
                default: return null;
            }
        }

        private static string? FromContentId(ReadOnlySpan<byte> data)
        {
            Match match = ContentId.Match(Encoding.ASCII.GetString(data[..36]));
            return match.Success ? match.Groups[1].Value + "-" + match.Groups[2].Value : null;
        }

        private static string? FromCartridge(MediaSystem system, FileStream file, ReadOnlySpan<byte> head)
        {
            switch (system)
            {
                case MediaSystem.GBA: return NintendoCode(head.Slice(0xAC, 4));
                case MediaSystem.NDS or MediaSystem.DSi: return NintendoCode(head.Slice(0x0C, 4));
                case MediaSystem.GBC:
                    // Later cartridges have the code in the last four letters of the title.
                    return (head[0x143] & 0x80) != 0 && head[0x13F] is (byte)'A' or (byte)'B' or (byte)'H' or (byte)'K' or (byte)'V' &&
                        head[0x142] is (byte)'A' or (byte)'E' or (byte)'J' or (byte)'P' or (byte)'D' or (byte)'F' or (byte)'I' or (byte)'S' or (byte)'U' or (byte)'X' or (byte)'Y' or (byte)'Z' or (byte)'K'
                        ? NintendoCode(head.Slice(0x13F, 4)) : null;
                case MediaSystem.N64:
                {
                    Span<byte> code = stackalloc byte[4];
                    int order = head[0] switch { 0x37 => 1, 0x40 => 3, _ => 0 };
                    for (int i = 0; i < 4; i++) code[i] = head[(0x3B + i) ^ order];
                    return NintendoCode(code);
                }
                case MediaSystem.SNES: return SuperNintendoCode(file);
                case MediaSystem.NES: return DiskSystemCode(head);
                case MediaSystem.VirtualBoy:
                {
                    byte[] code = new byte[4];
                    return ReadAt(file.SafeFileHandle, file.Length - 0x207, code) ? NintendoCode(code) : null;
                }
                case MediaSystem.N3DS:
                {
                    // The program is the first part of a cartridge.
                    int at = head[0x100..].StartsWith("NCSD"u8) ? (int)BinaryPrimitives.ReadUInt32LittleEndian(head[0x120..]) * 0x200 : 0;
                    return at <= head.Length - 0x160 && head[(at + 0x100)..].StartsWith("NCCH"u8) && Text(head.Slice(at + 0x150, 16)) is { Length: > 4 } code ? code : null;
                }
                case MediaSystem.Genesis or MediaSystem.Sega32X or MediaSystem.Pico:
                {
                    if (!head[0x100..].StartsWith("SEGA"u8) && !head[0x101..].StartsWith("SEGA"u8) && head.Length >= 0x4200 && head[8] == 0xAA && head[9] == 0xBB)
                    {
                        // Copier dump: after 512 bytes, blocks of 8 KB odd bytes and 8 KB even bytes
                        Span<byte> number = stackalloc byte[14];
                        for (int i = 0; i < number.Length; i++) number[i] = head[((i & 1) != 0 ? 0x2C0 : 0x22C0) + i / 2];
                        return SegaCartridgeSerial(number);
                    }
                    return SegaCartridgeSerial(head.Slice(0x180, 14));
                }
                default: return null;
            }
        }

        private static string? SuperNintendoCode(FileStream file)
        {
            Span<byte> header = stackalloc byte[0x50];
            int copier = file.Length % 1024 == 512 ? 512 : 0;
            foreach (int place in (ReadOnlySpan<int>)[0x7FB0, 0xFFB0, 0x407FB0, 0x40FFB0])
            {
                if (!ReadAt(file.SafeFileHandle, place + copier, header)) continue;
                int inverse = BinaryPrimitives.ReadUInt16LittleEndian(header[0x2C..]), checksum = BinaryPrimitives.ReadUInt16LittleEndian(header[0x2E..]);
                if ((checksum ^ inverse) != 0xFFFF || BinaryPrimitives.ReadUInt16LittleEndian(header[0x4C..]) < 0x8000) continue;
                // Only the later kind of header has the code.
                if (header[0x2A] != 0x33) return null;
                string code = Encoding.ASCII.GetString(header.Slice(2, 4)).TrimEnd(' ', '\0');
                if (code.Length is not (2 or 4) || !code.All(IsCode)) return null;
                // The label has the console's name in the region before the code: SNS-MK
                return header[0x29] switch { 0 => "SHVC-", 1 or 15 => "SNS-", _ => "SNSP-" } + code;
            }
            return null;
        }

        // Disks of the Famicom Disk System have a code, with FMC before it on Nintendo's own. Cartridges have nothing.
        private static string? DiskSystemCode(ReadOnlySpan<byte> head)
        {
            if (head.StartsWith("FDS\u001a"u8)) head = head[16..];
            if (!head.StartsWith("\u0001*NINTENDO-HVC*"u8)) return null;
            string code = Encoding.ASCII.GetString(head.Slice(16, 3));
            if (!code.All(IsCode)) return null;
            return head[15] == 1 ? "FMC-" + code : code;
        }

        private static string? NintendoDisc(MediaSystem system, ReadOnlySpan<byte> start)
        {
            bool known = system == MediaSystem.Wii ? BinaryPrimitives.ReadUInt32BigEndian(start[0x18..]) == 0x5D1C9EA3 : BinaryPrimitives.ReadUInt32BigEndian(start[0x1C..]) == 0xC2339F3D;
            string code = Encoding.ASCII.GetString(start[..6]);
            return known && code.All(IsCode) ? code : null;
        }

        private static string? NintendoCode(ReadOnlySpan<byte> data)
        {
            string code = Encoding.ASCII.GetString(data[..4]);
            return code.All(IsCode) && code.Distinct().Count() > 1 ? code : null;
        }

        private static string? SegaDisc(MediaSystem system, ReadOnlySpan<byte> start)
        {
            if (system == MediaSystem.SegaCD) return start[0x100..].StartsWith("SEGA"u8) ? SegaCartridgeSerial(start.Slice(0x180, 14)) : null;
            if (!start.StartsWith(system == MediaSystem.Saturn ? "SEGA SEGASATURN "u8 : "SEGA SEGAKATANA "u8)) return null;
            if (SegaSerial(Encoding.ASCII.GetString(start.Slice(system == MediaSystem.Saturn ? 0x20 : 0x40, 10))) is not { } serial) return null;
            Match parts = SegaDiscNumber.Match(serial);
            if (!parts.Success) return serial;
            serial = (parts.Groups["maker"].Success ? parts.Groups["maker"].Value : "T") + "-" + parts.Groups["number"].Value;
            return parts.Groups["revision"].Success ? serial + "-" + parts.Groups["revision"].Value : serial;
        }

        // The kind of the program, its number and its revision: GM T-12046 -00
        private static string? SegaCartridgeSerial(ReadOnlySpan<byte> data) => SegaSerial(SegaKind.Replace(Encoding.ASCII.GetString(data).Trim('\0', ' '), ""));

        private static string? SegaSerial(string text)
        {
            string serial = text.Trim('\0', ' ').Replace(" ", "").ToUpperInvariant();
            if (serial.Length < 3 || !serial.All(c => IsCode(c) || c is '-' or '/' or '.')) return null;
            // Numbers never filled in: 00000000-00, T-XXXXXX
            return serial.Any(c => c is >= '1' and <= '9') && !serial.Contains("XXX") ? serial : null;
        }

        // A disc image with its track list at the end and several kinds of sectors
        private static string? FindSegaDisc(MediaSystem system, FileStream file)
        {
            byte[] data = new byte[1 << 20];
            int kept = 0;
            file.Position = 0;
            for (int count; (count = file.Read(data, kept, data.Length - kept)) > 0;)
            {
                ReadOnlySpan<byte> part = data.AsSpan(0, kept + count);
                int at = part.IndexOf(system == MediaSystem.Saturn ? "SEGA SEGASATURN "u8 : "SEGA SEGAKATANA "u8);
                if (at >= 0 && at + 0x100 <= part.Length) return SegaDisc(system, part[at..]);
                kept = Math.Min(0x100, part.Length);
                part[^kept..].CopyTo(data);
            }
            return null;
        }

        private static bool IsCode(char value) => value is >= 'A' and <= 'Z' or >= '0' and <= '9';
        private static string Text(ReadOnlySpan<byte> data) => Encoding.ASCII.GetString(data.IndexOf((byte)0) is >= 0 and var end ? data[..end] : data).Trim();
        private static uint U32LE(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
        private static uint U32BE(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
    }
}
