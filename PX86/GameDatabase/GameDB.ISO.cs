using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PX86.GameDatabase
{
    public static partial class GameDB
    {
        private static readonly Regex DiscSerial = new(@"(?i)([A-Z]{4})[_-]?(\d{3})[.\-_]?(\d{2})", RegexOptions.Compiled);

        public static async Task<GameInfo?> ResolveGameISOAsync(string path, CancellationToken cancellationToken = default)
        {
            GameInfo? identified = IdentifyGameISO(path);
            return identified == null ? null : await ResolveGameMetadataAsync(identified, cancellationToken).ConfigureAwait(false);
        }

        // The ID printed on a PlayStation disc, as SLUS-12345, or empty.
        internal static string DiscSerialOf(string path) => IdentifyGameISO(path)?.Serial ?? string.Empty;

        private static GameInfo? IdentifyGameISO(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            // Saturn and Dreamcast identify themselves in their disc boot headers.
            GameInfo? sega = IdentifySegaDisc(path);
            if (sega != null) return sega;
            if (Path.GetExtension(path).Equals(".gdi", StringComparison.OrdinalIgnoreCase)) return null;

            // GameCube GCM discs have a native disc header rather than ISO-9660.
            bool chd = Path.GetExtension(path).Equals(".chd", StringComparison.OrdinalIgnoreCase);
            bool cue = chd || Path.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase);
            GameInfo? gameCube = cue ? null : IdentifyGameCube(path);
            if (gameCube != null) return gameCube;

            GameInfo? xbox = cue ? null : ResolveXboxISO(path);
            if (xbox != null) return xbox;

            string console = string.Empty;
            string serial = string.Empty;
            string title = Path.GetFileNameWithoutExtension(path);
            string region = string.Empty;

            try
            {
                using ISO iso = new(path, allowCHD: chd);
                if (iso.TryReadFile("SYSTEM.CNF", out byte[] systemCnf))
                {
                    string configuration = Encoding.ASCII.GetString(systemCnf);
                    string boot2 = ReadConfigurationValue(configuration, "BOOT2");
                    string boot = ReadConfigurationValue(configuration, "BOOT");
                    if (boot2.Length > 0)
                    {
                        console = "PS2";
                        serial = ExtractDiscSerial(boot2);
                    }
                    else if (boot.Length > 0)
                    {
                        console = "PS1";
                        serial = ExtractDiscSerial(boot);
                    }
                }
                else if (iso.FileExists("DEFAULT.XBE"))
                {
                    console = "XBOX";
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (NotSupportedException) { return null; }

            if (chd && console != "PS1") return null;
            byte? consoleType = ConsoleId(console);
            if (!consoleType.HasValue) return null;

            region = SerialRegion(serial);
            return new GameInfo
            {
                ConsoleType = consoleType.Value, Console = console, MediaType = 0, FilePath = path,
                Title = title, Serial = serial, Region = region
            };
        }

        private static GameInfo? IdentifySegaDisc(string path)
        {
            string extension = Path.GetExtension(path);
            try
            {
                if (extension.Equals(".chd", StringComparison.OrdinalIgnoreCase))
                {
                    using var chdImage = new CHDImage();
                    if (chdImage.Open(path, true) < 0) return null;
                    byte[] sector = new byte[2048];
                    foreach (var track in chdImage.Tracks)
                    {
                        if (track.Audio || chdImage.ReadSector(track.Start, sector) < 0) continue;
                        GameInfo? game = ReadSegaDiscHeader(sector, path);
                        if (game != null && (!chdImage.GDROM || game.ConsoleType == (byte)Consoles.Dreamcast)) return game;
                    }
                    return null;
                }
                if (extension.Equals(".gdi", StringComparison.OrdinalIgnoreCase))
                {
                    // GDI data tracks have their own files and byte offsets.
                    // The GD-ROM boot header is at the start of the high-density data area.
                    string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
                    using StreamReader reader = new(path);
                    if (!int.TryParse(reader.ReadLine(), out int tracks) || tracks < 1 || tracks > 99)
                        return null;
                    for (int i = 0; i < tracks; i++)
                    {
                        string? line = reader.ReadLine();
                        if (line == null) return null;
                        Match track = Regex.Match(line, "^\\s*(\\d+)\\s+(\\d+)\\s+(\\d+)\\s+(\\d+)\\s+(?:\"([^\"]+)\"|(.+?))\\s+(\\d+)\\s*$");
                        if (!track.Success || !int.TryParse(track.Groups[3].Value, out int type) ||
                            !int.TryParse(track.Groups[4].Value, out int sectorSize) ||
                            !long.TryParse(track.Groups[7].Value, out long offset))
                            return null;
                        if (type != 4 || sectorSize is not (2048 or 2352)) continue;
                        string filename = track.Groups[5].Success ? track.Groups[5].Value : track.Groups[6].Value;
                        string data = Path.GetFullPath(filename, directory);
                        using FileStream stream = new(data, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (offset > stream.Length - sectorSize) continue;
                        GameInfo? game = ReadSegaDiscHeader(stream, offset + (sectorSize == 2352 ? 16 : 0), path);
                        if (game?.ConsoleType == (byte)Consoles.Dreamcast) return game;
                    }
                    return null;
                }

                if (extension.Equals(".cue", StringComparison.OrdinalIgnoreCase))
                {
                    CueSheet cue = CueSheet.Open(path);
                    foreach (CueSheet.Track track in cue.Tracks)
                    {
                        if (track.Audio) continue;
                        using FileStream stream = new(track.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        long offset = (long)track.Index1 * 2352 + (track.Mode == "MODE2/2352" ? 24 : 16);
                        GameInfo? game = ReadSegaDiscHeader(stream, offset, path);
                        if (game != null) return game;
                    }
                    return null;
                }

                using FileStream image = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                // Cooked ISO, raw MODE1/MODE2 sectors, and raw sectors with subchannel data.
                GameInfo? identified = ReadSegaDiscHeader(image, 0, path);
                if (identified != null) return identified;
                identified = ReadSegaDiscHeader(image, 16, path);
                if (identified != null) return identified;
                return ReadSegaDiscHeader(image, 24, path);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private static GameInfo? ReadSegaDiscHeader(FileStream stream, long offset, string path)
        {
            Span<byte> header = stackalloc byte[0x100];
            if (offset < 0 || offset > stream.Length - header.Length) return null;
            stream.Position = offset;
            stream.ReadExactly(header);
            return ReadSegaDiscHeader(header, path);
        }

        private static GameInfo? ReadSegaDiscHeader(ReadOnlySpan<byte> header, string path)
        {
            if (header.Length < 0x100) return null;
            Consoles console;
            string consoleName;
            string serial;
            string countries;
            if (header[..15].SequenceEqual("SEGA SEGASATURN"u8))
            {
                console = Consoles.Saturn;
                consoleName = "SATURN";
                serial = Encoding.ASCII.GetString(header.Slice(0x20, 10));
                countries = Encoding.ASCII.GetString(header.Slice(0x40, 10));
            }
            else if (header[..15].SequenceEqual("SEGA SEGAKATANA"u8))
            {
                console = Consoles.Dreamcast;
                consoleName = "DREAMCAST";
                serial = Encoding.ASCII.GetString(header.Slice(0x40, 10));
                countries = Encoding.ASCII.GetString(header.Slice(0x30, 8));
            }
            else return null;

            serial = serial.Trim('\0', ' ').Replace(" ", string.Empty);
            countries = countries.Trim('\0', ' ').Replace(" ", string.Empty);
            string region = countries switch
            {
                "J" => "JAPAN",
                "U" => "USA",
                "E" => "EUROPE",
                _ => string.Empty
            };
            if (countries.Contains('J') && countries.Contains('U') && countries.Contains('E'))
                region = "WORLD";
            return new GameInfo
            {
                ConsoleType = (byte)console, Console = consoleName, MediaType = 0,
                FilePath = path, Title = Path.GetFileNameWithoutExtension(path),
                Serial = serial, Region = region
            };
        }

        private static GameInfo? IdentifyGameCube(string path)
        {
            byte[] header = new byte[0x80];
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                // An RVZ image has the start of the disc in its own header.
                if (Path.GetExtension(path).Equals(".rvz", StringComparison.OrdinalIgnoreCase)) stream.Position = RvzImage.DiscHeaderOffset;
                if (stream.Length < stream.Position + header.Length) return null;
                stream.ReadExactly(header);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            // Nintendo GameCube disc magic: C2 33 9F 3D at 0x1C.
            if (header[0x1C] != 0xC2 || header[0x1D] != 0x33 ||
                header[0x1E] != 0x9F || header[0x1F] != 0x3D)
                return null;

            string serial = Encoding.ASCII.GetString(header, 0, 6).TrimEnd('\0', ' ');
            string title = Encoding.UTF8.GetString(header, 0x20, 0x60).TrimEnd('\0', ' ');
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(path);

            string region = serial.Length >= 4 ? serial[3] switch
            {
                'E' => "USA", 'J' => "JAPAN", 'P' => "EUROPE", _ => string.Empty
            } : string.Empty;

            return new GameInfo
            {
                ConsoleType = (byte)Consoles.GameCube, Console = "GC", MediaType = 0, FilePath = path,
                Title = title, Serial = serial, Region = region
            };
        }

        public static GameInfo? ResolveXboxISO(string path)
        {
            // Original Xbox XDVDFS disc descriptor at sector 32, either in a
            // partition-only XISO or an image containing the video partition.
            ReadOnlySpan<byte> magic = "MICROSOFT*XBOX*MEDIA"u8;
            byte[] signature = new byte[20];
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                foreach (long offset in new[] { 32L * 2048, 0x18300000L + 32 * 2048 })
                {
                    if (stream.Length < offset + signature.Length) continue;
                    stream.Position = offset;
                    stream.ReadExactly(signature);
                    if (!signature.AsSpan().SequenceEqual(magic)) continue;

                    return new GameInfo
                    {
                        ConsoleType = (byte)Consoles.Xbox,
                        Console = "XBOX",
                        MediaType = 0,
                        FilePath = path,
                        Title = Path.GetFileNameWithoutExtension(path)
                    };
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            return null;
        }

        private static string ReadConfigurationValue(string text, string key)
        {
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Split('#')[0].Trim();
                int separator = line.IndexOf('=');
                if (separator < 0 || !line[..separator].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    continue;
                return line[(separator + 1)..].Trim().Trim('"');
            }
            return string.Empty;
        }

        private static string ExtractDiscSerial(string bootPath)
        {
            Match match = DiscSerial.Match(bootPath);
            if (!match.Success) return string.Empty;
            return $"{match.Groups[1].Value.ToUpperInvariant()}-{match.Groups[2].Value}{match.Groups[3].Value}";
        }

        private static string SerialRegion(string serial)
        {
            if (serial.StartsWith("SLUS", StringComparison.OrdinalIgnoreCase) ||
                serial.StartsWith("SCUS", StringComparison.OrdinalIgnoreCase)) return "USA";
            if (serial.StartsWith("SLES", StringComparison.OrdinalIgnoreCase) ||
                serial.StartsWith("SCES", StringComparison.OrdinalIgnoreCase)) return "EUROPE";
            if (serial.StartsWith("SLPS", StringComparison.OrdinalIgnoreCase) ||
                serial.StartsWith("SLPM", StringComparison.OrdinalIgnoreCase) ||
                serial.StartsWith("SCPS", StringComparison.OrdinalIgnoreCase)) return "JAPAN";
            return string.Empty;
        }
    }
}
