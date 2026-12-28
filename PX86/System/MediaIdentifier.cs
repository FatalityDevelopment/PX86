using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using CHDSharp;
using CHDSharp.Models;

namespace PX86
{
    public enum MediaSystem
    {
        NES, SNES, N64, N64DD, GameCube, Wii, WiiU, Switch, VirtualBoy, PokemonMini, GB, GBC, GBA, NDS, DSi, N3DS,
        PS1, PS2, PS3, PS4, PS5, PSP, Vita,
        Xbox, Xbox360, XboxOne,
        MasterSystem, GameGear, Genesis, SegaCD, Sega32X, Pico, Saturn, Dreamcast,
        Atari2600, Atari5200, Atari7800, Lynx, Jaguar, JaguarCD,
        PCEngine, PCEngineCD, PCFX, NeoGeo, NeoGeoCD, NeoGeoPocket, NeoGeoPocketColor,
        ThreeDO, CDi, CD32, CDTV, FMTowns, Nuon, ColecoVision, Intellivision, Vectrex, WonderSwan, WonderSwanColor, GameCom
    }

    // Which system a game is for, by what is in it. Its name and extension do not count.
    public static class MediaIdentifier
    {
        internal const int DiscSector = 2048, RawSector = 2352, HeadBytes = 0x10200;

        private static ReadOnlySpan<byte> GameBoyLogo =>
        [
            0xCE, 0xED, 0x66, 0x66, 0xCC, 0x0D, 0x00, 0x0B, 0x03, 0x73, 0x00, 0x83, 0x00, 0x0C, 0x00, 0x0D,
            0x00, 0x08, 0x11, 0x1F, 0x88, 0x89, 0x00, 0x0E, 0xDC, 0xCC, 0x6E, 0xE6, 0xDD, 0xDD, 0xD9, 0x99,
            0xBB, 0xBB, 0x67, 0x63, 0x6E, 0x0E, 0xEC, 0xCC, 0xDD, 0xDC, 0x99, 0x9F, 0xBB, 0xB9, 0x33, 0x3E
        ];

        internal static readonly Regex CueLine = new(@"^\s*FILE\s.+^\s*TRACK\s+\d+\s", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        internal static readonly Regex GdiData = new("^\\s*\\d+\\s+\\d+\\s+4\\s+\\d+\\s+(?:\"([^\"]+)\"|(\\S.*?))\\s+(\\d+)\\s*$", RegexOptions.Multiline);

        // 2048 bytes of a disc's data at a sector, false when they cannot be read.
        internal delegate bool SectorReader(long sector, Span<byte> data);

        public static string NameOf(MediaSystem system) => system switch
        {
            MediaSystem.GameCube => "gc",
            MediaSystem.N3DS => "3ds",
            MediaSystem.ThreeDO => "3do",
            MediaSystem.Sega32X => "32x",
            _ => system.ToString().ToLowerInvariant()
        };

        // path: a game file, a folder with the files of a game, or a disc drive. Null: nothing in it says so.
        public static MediaSystem? Identify(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                if (path.StartsWith(@"\\.\", StringComparison.Ordinal)) return IdentifyDrive(path);
                path = Path.GetFullPath(path);
                return Directory.Exists(path) ? IdentifyFolder(path) : File.Exists(path) ? IdentifyFile(path) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or
                NotSupportedException or FormatException or OverflowException or System.Security.SecurityException)
            {
                return null;
            }
        }

        private static MediaSystem? IdentifyDrive(string device)
        {
            using var handle = File.OpenHandle(device, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return IdentifyDisc((sector, data) => ReadAt(handle, sector * DiscSector, data));
        }

        private static MediaSystem? IdentifyFolder(string folder)
        {
            if (Path.GetPathRoot(folder) == folder && new DriveInfo(folder) is { DriveType: DriveType.CDRom, IsReady: true })
                try { if (IdentifyDrive(@"\\.\" + folder.TrimEnd('\\')) is { } disc) return disc; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

            if (IdentifyFiles(name => ReadFile(folder, name)) is { } console) return console;

            // The images of one game, or games of one console.
            MediaSystem? found = null;
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                if (Identify(file) is not { } one) continue;
                if (found != null && found != one) return null;
                found = one;
            }
            return found;
        }

        internal static byte[]? ReadFile(string folder, string name)
        {
            string file = Path.Combine(folder, name);
            if (!File.Exists(file)) return Directory.Exists(file) ? [] : null;
            using FileStream stream = Open(file);
            byte[] data = new byte[Math.Min(stream.Length, 1 << 16)];
            stream.ReadExactly(data);
            return data;
        }

        private static MediaSystem? IdentifyFile(string path)
        {
            using FileStream file = Open(path);
            byte[] buffer = new byte[HeadBytes];
            ReadOnlySpan<byte> head = buffer.AsSpan(0, file.ReadAtLeast(buffer, buffer.Length, false));
            if (head.Length < 0x40) return null;

            if (head.StartsWith("MComprHD"u8)) return IdentifyCHD(path);
            if (head.StartsWith("PK\u0003\u0004"u8)) return IdentifyZip(file);
            if (IdentifySheet(path, head) is { } sheet) return sheet;
            return IdentifyContainer(file, head) ?? IdentifyPackage(file, head) ?? IdentifyExecutable(head, file.Length) ??
                IdentifyImage(file, 0) ?? IdentifyCartridge(file, head) ?? IdentifyWithoutHeader(file);
        }

        // A ZIP with the files of an installed game, as homebrew comes for some systems
        private static MediaSystem? IdentifyZip(FileStream file)
        {
            using ZipArchive zip = new(file, ZipArchiveMode.Read, true);
            return IdentifyFiles(name => ReadFile(zip, name));
        }

        internal static byte[]? ReadFile(ZipArchive zip, string name)
        {
            name = name.Replace('\\', '/');
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                if (entry.FullName.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)) return [];
                if (!entry.FullName.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                using Stream stream = entry.Open();
                byte[] data = new byte[Math.Min(entry.Length, 1 << 16)];
                stream.ReadExactly(data);
                return data;
            }
            return null;
        }

        // Compressed and shortened disc images
        private static MediaSystem? IdentifyContainer(FileStream file, ReadOnlySpan<byte> head)
        {
            if (NintendoDiscStart(file, head) is { } start) return DiscHeader(start);
            if (head.StartsWith("WUX0"u8) && BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) == 0x1099D02E) return MediaSystem.WiiU;
            if (CompressedSectors(file, head) is { } read) return IdentifyDisc(read);

            Span<byte> end = stackalloc byte[8];
            if (!ReadAt(file.SafeFileHandle, file.Length - 8, end)) return null;
            if (BinaryPrimitives.ReadUInt64BigEndian(end) == 0x61BF3A01169F52D6) return MediaSystem.WiiU;
            // An image with its track list at the end and several kinds of sectors: the boot header is looked for.
            return BinaryPrimitives.ReadUInt32LittleEndian(end) is 0x80000004 or 0x80000005 or 0x80000006 ? FindSegaHeader(file) : null;
        }

        // The first bytes of a GameCube or Wii disc in a compressed or shortened image
        internal static byte[]? NintendoDiscStart(FileStream file, ReadOnlySpan<byte> head)
        {
            // The start of the disc is in the image's own header.
            if (head.StartsWith("RVZ\u0001"u8) || head.StartsWith("WIA\u0001"u8)) return head.Slice(RvzImage.DiscHeaderOffset, 0x80).ToArray();
            byte[] start = new byte[DiscSector];
            if (head.StartsWith("WBFS"u8)) return head[8] < 32 && ReadAt(file.SafeFileHandle, 1L << head[8], start) ? start : null;
            if (head.StartsWith("CISO"u8) && BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) >= 0x8000)
                return head[8] == 1 && ReadAt(file.SafeFileHandle, 0x8000, start) ? start : null;
            if (BinaryPrimitives.ReadUInt32LittleEndian(head) != 0xB10BC001) return null;
            // The table of offsets, then a hash for each block
            long blocks = BinaryPrimitives.ReadUInt32LittleEndian(head[28..]);
            ulong first = BinaryPrimitives.ReadUInt64LittleEndian(head[32..]);
            file.Position = 32 + blocks * 12 + (long)(first & long.MaxValue);
            if ((first >> 63) != 0) file.ReadExactly(start);
            else using (ZLibStream unpacked = new(file, CompressionMode.Decompress, true)) unpacked.ReadExactly(start);
            return start;
        }

        private static MediaSystem? FindSegaHeader(FileStream file)
        {
            const int Overlap = 15;
            byte[] data = new byte[1 << 20];
            int kept = 0;
            file.Position = 0;
            for (int count; (count = file.Read(data, kept, data.Length - kept)) > 0;)
            {
                ReadOnlySpan<byte> part = data.AsSpan(0, kept + count);
                if (part.IndexOf("SEGA SEGAKATANA "u8) >= 0) return MediaSystem.Dreamcast;
                if (part.IndexOf("SEGA SEGASATURN "u8) >= 0) return MediaSystem.Saturn;
                kept = Math.Min(Overlap, part.Length);
                part[^kept..].CopyTo(data);
            }
            return null;
        }

        // Blocks of a disc, each deflated, packed as LZ4 or stored
        internal static SectorReader? CompressedSectors(FileStream file, ReadOnlySpan<byte> head)
        {
            if (!head.StartsWith("CISO"u8) && !head.StartsWith("ZISO"u8)) return null;
            bool lz4 = head[0] == 'Z';
            int size = BinaryPrimitives.ReadInt32LittleEndian(head[16..]), shift = head[21];
            if (size < DiscSector || size > 1 << 20 || size % DiscSector != 0 || shift > 16) return null;
            byte[] block = new byte[size], packed = [];
            long loaded = -1;
            return (sector, data) =>
            {
                long number = sector * DiscSector / size;
                if (number != loaded)
                {
                    loaded = -1;
                    Span<byte> index = stackalloc byte[8];
                    if (number < 0 || !ReadAt(file.SafeFileHandle, 24 + number * 4, index)) return false;
                    uint entry = BinaryPrimitives.ReadUInt32LittleEndian(index);
                    long start = (long)(entry & int.MaxValue) << shift, end = (long)(BinaryPrimitives.ReadUInt32LittleEndian(index[4..]) & int.MaxValue) << shift;
                    if (end <= start || end - start > size + (1 << 16)) return false;
                    packed = new byte[end - start];
                    if (!ReadAt(file.SafeFileHandle, start, packed)) return false;
                    if ((entry >> 31) != 0) packed.AsSpan(0, Math.Min(size, packed.Length)).CopyTo(block);
                    else if (lz4) { if (!UnpackLZ4(packed, block)) return false; }
                    else using (DeflateStream unpacked = new(new MemoryStream(packed), CompressionMode.Decompress)) unpacked.ReadExactly(block);
                    loaded = number;
                }
                block.AsSpan((int)(sector * DiscSector % size), DiscSector).CopyTo(data);
                return true;
            };
        }

        private static bool UnpackLZ4(ReadOnlySpan<byte> from, Span<byte> to)
        {
            int at = 0, done = 0;
            while (at < from.Length && done < to.Length)
            {
                int token = from[at++], count = token >> 4;
                if (!Length(from, ref at, ref count) || count > from.Length - at || count > to.Length - done) return false;
                from.Slice(at, count).CopyTo(to[done..]);
                at += count;
                done += count;
                if (done == to.Length) return true;
                if (at + 2 > from.Length) return false;
                int distance = from[at] | from[at + 1] << 8;
                at += 2;
                count = token & 15;
                if (!Length(from, ref at, ref count) || distance == 0 || distance > done) return false;
                for (count = Math.Min(count + 4, to.Length - done); count > 0; count--, done++) to[done] = to[done - distance];
            }
            return done == to.Length;

            static bool Length(ReadOnlySpan<byte> from, ref int at, ref int count)
            {
                if (count != 15) return true;
                while (at < from.Length)
                {
                    int more = from[at++];
                    count += more;
                    if (more != 255) return true;
                }
                return false;
            }
        }

        // Downloaded games and what consoles install
        private static MediaSystem? IdentifyPackage(FileStream file, ReadOnlySpan<byte> head)
        {
            uint magic = BinaryPrimitives.ReadUInt32BigEndian(head);
            switch (magic)
            {
                case 0x7F504B47:
                    return BinaryPrimitives.ReadUInt16BigEndian(head[6..]) == 1 ? MediaSystem.PS3 : PackageContent(head);
                case 0x7F434E54: return MediaSystem.PS4;
                case 0x7F464948: return MediaSystem.PS5;
                case 0x00504250:
                {
                    Span<byte> data = stackalloc byte[8];
                    bool disc = ReadAt(file.SafeFileHandle, BinaryPrimitives.ReadUInt32LittleEndian(head[0x24..]), data) &&
                        (data.SequenceEqual("PSISOIMG"u8) || data.SequenceEqual("PSTITLEI"u8));
                    return disc ? MediaSystem.PS1 : MediaSystem.PSP;
                }
                // A Wii package: the size of its header, then its kind
                case 0x20 when BinaryPrimitives.ReadUInt32BigEndian(head[4..]) is 0x49730000 or 0x69620000 or 0x426B0000: return MediaSystem.Wii;
                case 0xAE0F38A2: return MediaSystem.GameCube;
            }
            if (head.StartsWith("PFS0"u8) || head.StartsWith("NSO0"u8) || head[0x10..].StartsWith("NRO0"u8)) return MediaSystem.Switch;
            if (head.StartsWith("3DSX"u8)) return MediaSystem.N3DS;
            if (head.StartsWith("WUP-"u8)) return MediaSystem.WiiU;
            if (head.Length < 0x2020) return null;
            if (head[0x100..].StartsWith("NCSD"u8) || head[0x100..].StartsWith("NCCH"u8)) return MediaSystem.N3DS;
            // An installable 3DS title: the sizes of its header and of its certificates
            if (magic == 0x20200000 && BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) == 0 && BinaryPrimitives.ReadUInt32LittleEndian(head[8..]) == 0xA00) return MediaSystem.N3DS;
            // A Switch cartridge, with or without its keys before it
            foreach (int at in (ReadOnlySpan<int>)[0x100, 0x1100])
                if (head[at..].StartsWith("HEAD"u8) && head[at + 13] is 0xFA or 0xF8 or 0xF0 or 0xE0 or 0xE1 or 0xE2) return MediaSystem.Switch;
            if (head[0x200..].StartsWith("msft-xvd"u8)) return MediaSystem.XboxOne;
            bool signed = (head.StartsWith("LIVE"u8) || head.StartsWith("PIRS"u8)) && BinaryPrimitives.ReadUInt32BigEndian(head[0x104..]) == 0;
            return signed || head.StartsWith("CON "u8) && ((BinaryPrimitives.ReadUInt32BigEndian(head[0x340..]) + 0xFFF) & ~0xFFFu) is 0xA000 or 0xB000 ? MediaSystem.Xbox360 : null;
        }

        private static MediaSystem? PackageContent(ReadOnlySpan<byte> head)
        {
            uint at = BinaryPrimitives.ReadUInt32BigEndian(head[8..]), count = BinaryPrimitives.ReadUInt32BigEndian(head[12..]);
            for (; count > 0 && at + 12 <= head.Length; count--)
            {
                uint id = BinaryPrimitives.ReadUInt32BigEndian(head[(int)at..]), size = BinaryPrimitives.ReadUInt32BigEndian(head[(int)(at + 4)..]);
                if (id == 2)
                    return BinaryPrimitives.ReadUInt32BigEndian(head[(int)(at + 8)..]) switch
                    {
                        6 => MediaSystem.PS1,
                        7 or 0xE or 0xF or 0x10 => MediaSystem.PSP,
                        >= 0x15 and <= 0x1F => MediaSystem.Vita,
                        _ => null
                    };
                if (size > head.Length) return null;
                at += 8 + size;
            }
            return null;
        }

        private static MediaSystem? IdentifySheet(string path, ReadOnlySpan<byte> head)
        {
            if (head.Contains((byte)0) || head.Length == HeadBytes) return null;
            string text = Encoding.UTF8.GetString(head);
            if (CueLine.IsMatch(text))
            {
                foreach (CueSheet.Track track in CueSheet.Open(path).Tracks)
                {
                    using FileStream file = Open(track.Path);
                    if (track.Audio)
                    {
                        byte[] sound = new byte[RawSector * 4];
                        if (ReadAt(file.SafeFileHandle, (long)track.Index1 * RawSector, sound) && IsJaguarCD(sound)) return MediaSystem.JaguarCD;
                        continue;
                    }
                    if (IdentifyImage(file, (long)track.Index1 * RawSector) is { } console) return console;
                }
                return null;
            }
            foreach (Match track in GdiData.Matches(text))
            {
                string name = track.Groups[1].Success ? track.Groups[1].Value : track.Groups[2].Value;
                using FileStream file = Open(Path.GetFullPath(name, Path.GetDirectoryName(path)!));
                if (IdentifyImage(file, long.Parse(track.Groups[3].Value)) is { } console) return console;
            }
            return null;
        }

        private static MediaSystem? IdentifyCHD(string path)
        {
            using (CHDImage cd = new())
                if (cd.Open(path, true) == 0)
                {
                    byte[] sound = new byte[RawSector];
                    foreach (CHDImage.Track track in cd.Tracks)
                        if (track.Audio)
                        {
                            for (int i = 0; i < 4; i++)
                                if (track.Start + i < track.FileEnd && cd.ReadRawSector(track.Start + i, sound) == 0 && IsJaguarCD(sound)) return MediaSystem.JaguarCD;
                        }
                        else if (IdentifyDisc((sector, data) => cd.ReadSector((int)(track.Start + sector), data) == 0) is { } console) return console;
                    return null;
                }

            if (ChdFile.Open(path, out ChdFile? dvd) != ChdError.Chderrnone || dvd == null) return null;
            using (dvd)
            {
                if (dvd.UnitBytes != DiscSector) return null;
                return IdentifyDisc(DvdSectors(dvd));
            }
        }

        internal static SectorReader DvdSectors(ChdFile dvd)
        {
            byte[] unit = new byte[DiscSector];
            return (sector, data) =>
            {
                ulong at = (ulong)sector * DiscSector;
                if (sector < 0 || at + DiscSector > dvd.TotalBytes || dvd.Read(at, unit, 0, DiscSector) != ChdError.Chderrnone) return false;
                unit.CopyTo(data);
                return true;
            };
        }

        // An image of sectors that starts at an offset of a file: data only, or whole CD sectors with or without subchannels.
        private static MediaSystem? IdentifyImage(FileStream file, long start)
        {
            foreach (SectorReader read in ImageSectors(file, start))
                if (IdentifyDisc(read) is { } console) return console;
            return null;
        }

        // The ways to read the sectors of such an image, the likeliest first
        internal static SectorReader[] ImageSectors(FileStream file, long start)
        {
            byte[] first = new byte[16], next = new byte[12];
            if (!ReadAt(file.SafeFileHandle, start, first)) return [];
            if (!IsSync(first)) return [(sector, data) => ReadAt(file.SafeFileHandle, start + sector * DiscSector, data)];

            int size = ReadAt(file.SafeFileHandle, start + 2448, next) && IsSync(next) ? 2448 : RawSector;
            int user = first[15] == 2 ? 24 : 16;
            // Track one can be stored with the pause before it.
            long pause = Math.Clamp(150 - ((Bcd(first[12]) * 60 + Bcd(first[13])) * 75 + Bcd(first[14])), 0, 150);
            SectorReader Reader(long skip) => (sector, data) => ReadAt(file.SafeFileHandle, start + (sector + skip) * size + user, data);
            return pause != 0 ? [Reader(pause), Reader(0)] : [Reader(0)];
        }

        // Its data is in audio tracks, in either byte order.
        private static bool IsJaguarCD(ReadOnlySpan<byte> sound) =>
            sound.IndexOf("ATARI APPROVED DATA HEADER ATRI"u8) >= 0 || sound.IndexOf("TARA IPARPVODED TA AEHDAREA RT"u8) >= 0;

        private static bool IsSync(ReadOnlySpan<byte> data) => data[..12].SequenceEqual((ReadOnlySpan<byte>)[0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0]);
        private static int Bcd(byte value) => (value >> 4) * 10 + (value & 15);

        private static MediaSystem? IdentifyDisc(SectorReader read)
        {
            byte[] sector = new byte[DiscSector];
            if (!read(0, sector)) return null;
            if (DiscHeader(sector) is { } console) return console;

            // The game partition is the whole image, or follows the disc's video part.
            foreach (long partition in (ReadOnlySpan<long>)[0, 0x18300000 / DiscSector, 0x2080000 / DiscSector, 0xFD90000 / DiscSector])
                if (read(partition + 32, sector) && sector.AsSpan().StartsWith("MICROSOFT*XBOX*MEDIA"u8))
                {
                    string directory = Encoding.Latin1.GetString(ReadExtent(read, partition + U32(sector, 20), U32(sector, 24)));
                    return directory.Contains("default.xex", StringComparison.OrdinalIgnoreCase) ? MediaSystem.Xbox360 :
                        directory.Contains("default.xbe", StringComparison.OrdinalIgnoreCase) ? MediaSystem.Xbox : null;
                }

            if (read(1, sector) && sector.AsSpan(32).StartsWith("PC Engine CD-ROM SYSTEM"u8)) return MediaSystem.PCEngineCD;
            if (!read(16, sector)) return null;
            if (sector.AsSpan().StartsWith("\u0001CD-I "u8)) return MediaSystem.CDi;
            if (!sector.AsSpan().StartsWith("\u0001CD001"u8)) return null;
            byte[] root = ReadExtent(read, U32(sector, 158), U32(sector, 166));
            return IdentifyFiles(name =>
            {
                for (int at = 0; at + 33 < root.Length;)
                {
                    int length = root[at];
                    // Entries do not cross sectors.
                    if (length == 0) { at = (at / DiscSector + 1) * DiscSector; continue; }
                    if (at + length > root.Length || 33 + root[at + 32] > length) return null;
                    string entry = Encoding.ASCII.GetString(root, at + 33, root[at + 32]).Split(';')[0].TrimEnd('.');
                    if (entry.Equals(name, StringComparison.OrdinalIgnoreCase)) return ReadExtent(read, U32(root, at + 2), U32(root, at + 10));
                    at += length;
                }
                return null;
            });
        }

        internal static byte[] ReadExtent(SectorReader read, long sector, uint length)
        {
            byte[] data = new byte[(Math.Min(length, 1u << 18) + DiscSector - 1) / DiscSector * DiscSector];
            for (int at = 0; at < data.Length; at += DiscSector)
                if (!read(sector + at / DiscSector, data.AsSpan(at, DiscSector))) return data[..at];
            return data.Length > length ? data[..(int)length] : data;
        }

        private static MediaSystem? DiscHeader(ReadOnlySpan<byte> data)
        {
            if (data.StartsWith("SEGA SEGASATURN "u8)) return MediaSystem.Saturn;
            if (data.StartsWith("SEGA SEGAKATANA "u8)) return MediaSystem.Dreamcast;
            if (data.StartsWith("SEGADISC"u8) || data.StartsWith("SEGABOOTDISC"u8)) return MediaSystem.SegaCD;
            if (data.StartsWith("\u0001ZZZZZ\u0001"u8)) return MediaSystem.ThreeDO;
            if (data.StartsWith("PC-FX:Hu_CD-ROM"u8)) return MediaSystem.PCFX;
            if (data.StartsWith("IPL4"u8)) return MediaSystem.FMTowns;
            if (data.Length < 0x20) return null;
            if (BinaryPrimitives.ReadUInt32BigEndian(data[0x18..]) == 0x5D1C9EA3) return MediaSystem.Wii;
            return BinaryPrimitives.ReadUInt32BigEndian(data[0x1C..]) == 0xC2339F3D ? MediaSystem.GameCube : null;
        }

        // By the files in the root of a disc.
        private static MediaSystem? IdentifyFiles(Func<string, byte[]?> read)
        {
            if (read("SYSTEM.CNF") is { } configuration)
            {
                string text = Encoding.ASCII.GetString(configuration);
                if (Regex.IsMatch(text, @"^\s*BOOT2\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)) return MediaSystem.PS2;
                if (Regex.IsMatch(text, @"^\s*BOOT\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)) return MediaSystem.PS1;
            }
            if (read("PSX.EXE") is { } program && program.AsSpan().StartsWith("PS-X EXE"u8)) return MediaSystem.PS1;
            if (read("default.xbe") is { } xbox && xbox.AsSpan().StartsWith("XBEH"u8)) return MediaSystem.Xbox;
            if (read("default.xex") is { } xex && xex.AsSpan().StartsWith("XEX"u8)) return MediaSystem.Xbox360;
            if (read("PS3_GAME") != null || read("PS3_DISC.SFB") is { } disc && disc.AsSpan().StartsWith(".SFB"u8) ||
                read("PARAM.SFO") is { } installed && IsParameters(installed) && read("USRDIR") != null) return MediaSystem.PS3;
            if (read("PSP_GAME") != null) return MediaSystem.PSP;
            if (read(Path.Combine("sce_sys", "param.json")) != null || read(Path.Combine("PS5", "UPDATE", "PS5UPDATE.PUP")) != null) return MediaSystem.PS5;
            if (read(Path.Combine("sce_sys", "param.sfo")) is { } parameters && IsParameters(parameters))
                return parameters.AsSpan().IndexOf("PSP2_"u8) >= 0 ? MediaSystem.Vita : MediaSystem.PS4;
            if (read(Path.Combine("PS4", "UPDATE", "PS4UPDATE.PUP")) != null) return MediaSystem.PS4;
            if (read(Path.Combine("code", "app.xml")) != null && read(Path.Combine("meta", "meta.xml")) != null) return MediaSystem.WiiU;
            if (read("MSXC") != null) return MediaSystem.XboxOne;
            if (read("CD32.TM") != null) return MediaSystem.CD32;
            if (read("CDTV.TM") != null) return MediaSystem.CDTV;
            if (read("IPL.TXT") != null && (read("ABS.TXT") ?? read("CPY.TXT") ?? read("BIB.TXT")) != null) return MediaSystem.NeoGeoCD;
            if (read(Path.Combine("NUON", "NUON.RUN")) != null) return MediaSystem.Nuon;
            if (read("IP.BIN") is { } sega && DiscHeader(sega) is { } console) return console;
            return read(Path.Combine("sys", "boot.bin")) is { } boot ? DiscHeader(boot) : null;
        }

        internal static bool IsParameters(byte[] data) => data.AsSpan().StartsWith("\0PSF"u8);

        private static MediaSystem? IdentifyExecutable(ReadOnlySpan<byte> head, long length)
        {
            if (head.StartsWith("PS-X EXE"u8)) return MediaSystem.PS1;
            if (head.StartsWith("XBEH"u8)) return MediaSystem.Xbox;
            if (head.StartsWith("XEX2"u8) || head.StartsWith("XEX1"u8)) return MediaSystem.Xbox360;
            if (head.StartsWith("~PSP"u8)) return MediaSystem.PSP;
            switch (BinaryPrimitives.ReadUInt64BigEndian(head))
            {
                case 0x5343450000000002: return MediaSystem.PS3;
                case 0x5343450003000000: return MediaSystem.Vita;
                case 0x7F454C46010201CA when head[8] == 0xFE: return MediaSystem.WiiU;
                case 0x7F454C4602020166: return MediaSystem.PS3;
            }
            if (BinaryPrimitives.ReadUInt32BigEndian(head) == 0x4F153D1D) return MediaSystem.PS4;
            if (BinaryPrimitives.ReadUInt32BigEndian(head) == 0x5414F5EE) return MediaSystem.PS5;
            if (head.StartsWith("\u007fELF"u8) && head[5] == 1)
            {
                int type = BinaryPrimitives.ReadUInt16LittleEndian(head[16..]), machine = BinaryPrimitives.ReadUInt16LittleEndian(head[18..]);
                if (head[4] == 2) return machine == 62 && type is 0xFE00 or 0xFE0C or 0xFE10 or 0xFE18 ? MediaSystem.PS4 : null;
                if (machine == 40) return type is 0xFE00 or 0xFE04 ? MediaSystem.Vita : null;
                if (machine == 42) return type == 2 && LoadsInto(head, 0x0C000000, 0x0D000000, 0x1FFFFFFF) ? MediaSystem.Dreamcast : null;
                if (machine != 8) return null;
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(head[36..]);
                if ((flags & 0xFF0000) == 0xA20000 || type == 0xFFA0) return MediaSystem.PSP;
                // Built for the R5900, a module of the I/O processor, or a program that names no processor and loads into main memory
                return (flags & 0xFF0000) == 0x920000 || type == 0xFF80 || type == 2 && (flags & 0xDFFF0000) == 0 && LoadsInto(head, 0x80000, 0x2000000) ? MediaSystem.PS2 : null;
            }
            return IsDol(head, length) ? MediaSystem.GameCube : null;
        }

        private static bool LoadsInto(ReadOnlySpan<byte> head, uint low, uint high, uint mask = uint.MaxValue)
        {
            uint table = BinaryPrimitives.ReadUInt32LittleEndian(head[28..]);
            int entries = BinaryPrimitives.ReadUInt16LittleEndian(head[44..]);
            bool loads = false;
            for (int i = 0; i < entries; i++)
            {
                long at = table + i * 32L;
                if (at + 32 > head.Length) return false;
                ReadOnlySpan<byte> part = head[(int)at..];
                uint kind = BinaryPrimitives.ReadUInt32LittleEndian(part), address = BinaryPrimitives.ReadUInt32LittleEndian(part[8..]) & mask, size = BinaryPrimitives.ReadUInt32LittleEndian(part[20..]);
                if (kind == 3) return false; // needs an operating system
                if (kind != 1 || size == 0) continue;
                if (address < low || (ulong)address + size > high) return false;
                loads = true;
            }
            return loads;
        }

        // A DOL has no magic value: 18 sections, each inside the file and in main memory, and the entry point in one of them.
        internal static bool IsDol(ReadOnlySpan<byte> head, long length)
        {
            if (head.Length < 0x100) return false;
            uint entry = BinaryPrimitives.ReadUInt32BigEndian(head[0xE0..]);
            bool entered = false;
            for (int i = 0; i < 18; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(head[(i * 4)..]), address = BinaryPrimitives.ReadUInt32BigEndian(head[(0x48 + i * 4)..]);
                uint size = BinaryPrimitives.ReadUInt32BigEndian(head[(0x90 + i * 4)..]);
                if (size == 0) continue;
                if (offset < 0x100 || (long)offset + size > length || address < 0x80000000 || (ulong)address + size > 0x81800000) return false;
                entered |= i < 7 && entry >= address && entry - address < size;
            }
            return entered;
        }

        private static MediaSystem? IdentifyCartridge(FileStream file, ReadOnlySpan<byte> head)
        {
            if (head.StartsWith("NES\u001a"u8) || head.StartsWith("UNIF"u8) || head.StartsWith("TNES"u8) || head.StartsWith("FDS\u001a"u8) || head.StartsWith("\u0001*NINTENDO-HVC*"u8)) return MediaSystem.NES;
            // The byte orders of the three kinds of dumps
            if (BinaryPrimitives.ReadUInt32BigEndian(head) is 0x80371240 or 0x37804012 or 0x40123780) return MediaSystem.N64;
            if (BinaryPrimitives.ReadUInt32BigEndian(head) is 0xE848D316 or 0x2263EE56) return MediaSystem.N64DD;
            if (head.StartsWith("LYNX"u8)) return MediaSystem.Lynx;
            if (head[1..].StartsWith("ATARI7800"u8)) return MediaSystem.Atari7800;
            if (head.StartsWith("CART"u8)) return BinaryPrimitives.ReadUInt32BigEndian(head[4..]) is 4 or 6 or 7 or 16 or 19 or 20 ? MediaSystem.Atari5200 : null;
            if (head.StartsWith("g GCE"u8)) return MediaSystem.Vectrex;
            if (head[10..].StartsWith("BY SNK CORPORATION"u8)) return head[0x23] == 0x10 ? MediaSystem.NeoGeoPocketColor : MediaSystem.NeoGeoPocket;
            if (head.StartsWith("NEO\u0001"u8)) return MediaSystem.NeoGeo;
            if (head.StartsWith("BANDAI SFC-ADX"u8)) return MediaSystem.SNES;
            if (head[5..].StartsWith("TigerDMGC"u8)) return MediaSystem.GameCom;
            // The number of segments and its opposite
            if (head[0] == 0xA8 && head[1] != 0 && head[1] == (byte)~head[2]) return MediaSystem.Intellivision;
            if (head.Length >= 0x200)
            {
                if (head[0x100..].StartsWith("NEO-GEO"u8) || head[0x100..].StartsWith("EN-OEG"u8)) return MediaSystem.NeoGeo;
                if (head[0xB2] == 0x96 && BinaryPrimitives.ReadUInt32BigEndian(head[4..]) == 0x24FFAE51) return MediaSystem.GBA;
                if (BinaryPrimitives.ReadUInt32BigEndian(head[0xC0..]) == 0x24FFAE51 && BinaryPrimitives.ReadUInt16LittleEndian(head[0x15C..]) == 0xCF56) return head[0x12] == 3 ? MediaSystem.DSi : MediaSystem.NDS;
                if (head.Slice(0x104, GameBoyLogo.Length).SequenceEqual(GameBoyLogo)) return (head[0x143] & 0x80) != 0 ? MediaSystem.GBC : MediaSystem.GB;
                if (SegaCartridge(head.Slice(0x100, 16), head) is { } sega) return sega;
            }
            if (head.Length >= 0x4200 && head[8] == 0xAA && head[9] == 0xBB)
            {
                // Copier dump: after 512 bytes, blocks of 8 KB odd bytes and 8 KB even bytes
                Span<byte> name = stackalloc byte[16];
                for (int i = 0; i < 16; i++) name[i] = head[((i & 1) != 0 ? 0x280 : 0x2280) + i / 2];
                if (SegaCartridge(name, []) is { } sega) return sega;
            }
            foreach (int place in (ReadOnlySpan<int>)[0x7FF0, 0x3FF0, 0x1FF0])
                if (head.Length >= place + 16 && head[place..].StartsWith("TMR SEGA"u8))
                    return head[place + 15] >> 4 is 5 or 6 or 7 ? MediaSystem.GameGear : MediaSystem.MasterSystem;
            if (head.Length >= 0x21AC && head[0x21A4..].StartsWith("NINTENDO"u8)) return MediaSystem.PokemonMini;
            // How wide and fast the cartridge is, four times, and where its program starts
            if (head.Length >= 0x2000 && head[0x400] is > 0 and <= 6 && head[0x401] == head[0x400] && head[0x402] == head[0x400] && head[0x403] == head[0x400] &&
                BinaryPrimitives.ReadUInt32BigEndian(head[0x404..]) is >= 0x802000 and < 0xE00000) return MediaSystem.Jaguar;
            return IsSNES(file) ? MediaSystem.SNES : null;
        }

        private static MediaSystem? SegaCartridge(ReadOnlySpan<byte> system, ReadOnlySpan<byte> head)
        {
            if (head.Length >= 0x3D0 && (head[0x3C0..].StartsWith("MARS CHECK MODE"u8) || head[0x3C0..].StartsWith("PICTURE MAGIC-01"u8))) return MediaSystem.Sega32X;
            if (system.IndexOf("PICO"u8) >= 0 || system.StartsWith("IMA IKUNO"u8)) return MediaSystem.Pico;
            if (system[0] == ' ') system = system[1..];
            if (system.StartsWith("SEGA 32X"u8)) return MediaSystem.Sega32X;
            return system.StartsWith("SEGA"u8) ? MediaSystem.Genesis : null;
        }

        // Cartridges without a magic value, by their footer, or by what the processor does first.
        private static MediaSystem? IdentifyWithoutHeader(FileStream file)
        {
            if (file.Length is < 2048 or > 1 << 24 || file.Length % 2048 != 0 && file.Length % 1024 != 512) return null;
            // Only what the checks look at: any file can end up here.
            const int WholeSize = 0x10000;
            int size = (int)file.Length;
            byte[] data = new byte[Math.Min(size, WholeSize)], last = new byte[0x220];
            if (!ReadAt(file.SafeFileHandle, 0, data) || !ReadAt(file.SafeFileHandle, size - last.Length, last)) return null;
            ReadOnlySpan<byte> rom = data, end = last;

            // The jump to the program; the checksum is of the whole cartridge.
            if (end[^16] == 0xEA && (end[^11] & 15) == 0 && size >= 0x10000)
            {
                byte[] whole = new byte[size];
                if (!ReadAt(file.SafeFileHandle, 0, whole)) return null;
                uint sum = 0;
                foreach (byte value in whole.AsSpan(0, size - 2)) sum += value;
                if ((ushort)sum == BinaryPrimitives.ReadUInt16LittleEndian(end[^2..])) return (end[^9] & 1) != 0 ? MediaSystem.WonderSwanColor : MediaSystem.WonderSwan;
            }
            if (size is >= 0x40000 and <= 0x1000000 && (size & (size - 1)) == 0)
            {
                ReadOnlySpan<byte> header = end;
                if (header[0x1B] == 'V' && IsCode(header[0x19]) && IsCode(header[0x1A]) && IsCode(header[0x1C]) && header[0x1D] is (byte)'J' or (byte)'E' or (byte)'P' &&
                    !header.Slice(0x14, 5).ContainsAnyExcept((byte)0)) return MediaSystem.VirtualBoy;
            }

            int start = BinaryPrimitives.ReadUInt16LittleEndian(rom[10..]);
            if (size <= 0x80000 && (rom[0] == 0x55 && rom[1] == 0xAA || rom[0] == 0xAA && rom[1] == 0x55) && start >= 0x8000 && start < 0x8000 + Math.Min(size, 0x8000))
                return MediaSystem.ColecoVision;

            int copier = size % 1024 == 512 ? 512 : 0;
            rom = rom[copier..];
            if (rom.Length >= 0x2000)
            {
                // The first bank is at the top of memory; both instructions are only in this processor.
                int reset = BinaryPrimitives.ReadUInt16LittleEndian(rom[0x1FFE..]);
                ReadOnlySpan<byte> code = reset >= 0xE000 && reset < 0xFFE0 ? rom.Slice(reset - 0xE000, 32) : default;
                if (code.Length != 0 && code[..8].Contains((byte)0x78) && code.Contains((byte)0xD4) && code.IndexOf((ReadOnlySpan<byte>)[0x53, 0x01]) >= 0) return MediaSystem.PCEngine;
            }
            if (copier != 0 || size > WholeSize) return null;

            start = BinaryPrimitives.ReadUInt16LittleEndian(rom[^2..]);
            int place = start - (0xC000 - rom.Length);
            if (rom.Length <= 0x8000 && start < 0xC000 && place >= 0 && place <= rom.Length - 32 && StartsUp(rom.Slice(place, 32))) return MediaSystem.Atari5200;

            start = BinaryPrimitives.ReadUInt16LittleEndian(rom[^4..]);
            int bank = Math.Min(rom.Length, 0x1000);
            place = start & (bank - 1);
            return (start & 0x1000) != 0 && place <= bank - 32 && StartsUp(rom[^bank..].Slice(place, 32)) ? MediaSystem.Atari2600 : null;

            static bool IsCode(byte value) => value is >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9';
            // Interrupts off, decimal mode off, and the stack set
            static bool StartsUp(ReadOnlySpan<byte> code) => code[..4].Contains((byte)0x78) && code[..4].Contains((byte)0xD8) && code.Contains((byte)0x9A);
        }

        // An SNES cartridge has no magic value: its header has to fit in every part, or the checksum in it
        // has to be the ROM's, or the reset vector has to lead to the switch to native mode.
        private static bool IsSNES(FileStream file)
        {
            Span<byte> header = stackalloc byte[0x40], code = stackalloc byte[32];
            int copier = file.Length % 1024 == 512 ? 512 : 0;
            foreach (int place in (ReadOnlySpan<int>)[0x7FC0, 0xFFC0, 0x407FC0, 0x40FFC0])
            {
                if (!ReadAt(file.SafeFileHandle, place + copier, header)) continue;
                int reset = BinaryPrimitives.ReadUInt16LittleEndian(header[0x3C..]);
                // Only the upper half of the bank is ROM.
                if (reset < 0x8000) continue;
                int checksum = BinaryPrimitives.ReadUInt16LittleEndian(header[0x1E..]), inverse = BinaryPrimitives.ReadUInt16LittleEndian(header[0x1C..]);
                if ((checksum ^ inverse) == 0xFFFF && ((header[0x15] & 0xEF) is 0x20 or 0x21 or 0x22 or 0x23 or 0x25 or 0x2A || Sum(file, copier) == checksum)) return true;

                long start = (place & ~0xFFFF) + ((place & 0x8000) != 0 ? reset : reset & 0x7FFF) + copier;
                if ((file.Length - copier) % 0x8000 == 0 && ReadAt(file.SafeFileHandle, start, code) &&
                    (code[0] is 0x78 or 0x18) && code.IndexOf((ReadOnlySpan<byte>)[0x18, 0xFB]) >= 0) return true;
            }
            return false;
        }

        private static int Sum(FileStream file, long start)
        {
            if (file.Length > 0x800000 + start) return -1;
            byte[] data = new byte[file.Length - start];
            uint sum = 0;
            if (ReadAt(file.SafeFileHandle, start, data))
                foreach (byte value in data) sum += value;
            return (ushort)sum;
        }

        internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));

        internal static bool ReadAt(Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset, Span<byte> data)
        {
            if (offset < 0) return false;
            while (data.Length != 0)
            {
                int count = RandomAccess.Read(file, data, offset);
                if (count <= 0) return false;
                offset += count;
                data = data[count..];
            }
            return true;
        }
    }
}
