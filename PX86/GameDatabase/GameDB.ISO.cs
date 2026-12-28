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
        public static async Task<GameInfo?> ResolveGameISOAsync(string path, CancellationToken cancellationToken = default)
        {
            GameInfo? identified = await IdentifyGameFileAsync(path, cancellationToken).ConfigureAwait(false);
            return identified is not { MediaType: 0 } ? null : await ResolveGameMetadataAsync(identified, cancellationToken).ConfigureAwait(false);
        }

        // The ID printed on a PlayStation disc, as SLUS-12345, or empty.
        internal static string DiscSerialOf(string path) =>
            MediaIdentifier.Identify(path) is (MediaSystem.PS1 or MediaSystem.PS2) and { } system ? GameIdentifier.Identify(system, path) ?? string.Empty : string.Empty;

        private static GameInfo? IdentifyGameISO(string path, string serial)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            // Saturn and Dreamcast identify themselves in their disc boot headers.
            GameInfo? sega = IdentifySegaDisc(path, serial);
            if (sega != null) return sega;
            GameFileKind kind = GameFile.KindOf(path);
            if (kind == GameFileKind.Gdi) return null;

            // GameCube discs have a native disc header rather than ISO-9660.
            bool chd = kind == GameFileKind.Chd;
            bool cue = chd || kind == GameFileKind.Cue;
            GameInfo? gameCube = cue ? null : IdentifyGameCube(path, serial);
            if (gameCube != null) return gameCube;

            GameInfo? xbox = cue ? null : ResolveXboxISO(path, serial);
            if (xbox != null) return xbox;

            string console = string.Empty;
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
                        console = "PS2";
                    else if (boot.Length > 0)
                        console = "PS1";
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

        private static GameInfo? IdentifySegaDisc(string path, string serial)
        {
            GameFileKind kind = GameFile.KindOf(path);
            try
            {
                if (kind == GameFileKind.Chd)
                {
                    using var chdImage = new CHDImage();
                    if (chdImage.Open(path, true) < 0) return null;
                    byte[] sector = new byte[2048];
                    foreach (var track in chdImage.Tracks)
                    {
                        if (track.Audio || chdImage.ReadSector(track.Start, sector) < 0) continue;
                        GameInfo? game = ReadSegaDiscHeader(sector, path, serial);
                        if (game != null && (!chdImage.GDROM || game.ConsoleType == (byte)Consoles.Dreamcast)) return game;
                    }
                    return null;
                }
                if (kind == GameFileKind.Gdi)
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
                        GameInfo? game = ReadSegaDiscHeader(stream, offset + (sectorSize == 2352 ? 16 : 0), path, serial);
                        if (game?.ConsoleType == (byte)Consoles.Dreamcast) return game;
                    }
                    return null;
                }

                if (kind == GameFileKind.Cue)
                {
                    CueSheet cue = CueSheet.Open(path);
                    foreach (CueSheet.Track track in cue.Tracks)
                    {
                        if (track.Audio) continue;
                        using FileStream stream = new(track.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        long offset = (long)track.Index1 * 2352 + (track.Mode == "MODE2/2352" ? 24 : 16);
                        GameInfo? game = ReadSegaDiscHeader(stream, offset, path, serial);
                        if (game != null) return game;
                    }
                    return null;
                }

                using FileStream image = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                // Cooked ISO, raw MODE1/MODE2 sectors, and raw sectors with subchannel data.
                GameInfo? identified = ReadSegaDiscHeader(image, 0, path, serial);
                if (identified != null) return identified;
                identified = ReadSegaDiscHeader(image, 16, path, serial);
                if (identified != null) return identified;
                return ReadSegaDiscHeader(image, 24, path, serial);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private static GameInfo? ReadSegaDiscHeader(FileStream stream, long offset, string path, string serial)
        {
            Span<byte> header = stackalloc byte[0x100];
            if (offset < 0 || offset > stream.Length - header.Length) return null;
            stream.Position = offset;
            stream.ReadExactly(header);
            return ReadSegaDiscHeader(header, path, serial);
        }

        private static GameInfo? ReadSegaDiscHeader(ReadOnlySpan<byte> header, string path, string serial)
        {
            if (header.Length < 0x100) return null;
            Consoles console;
            string consoleName;
            string countries;
            if (header[..15].SequenceEqual("SEGA SEGASATURN"u8))
            {
                console = Consoles.Saturn;
                consoleName = "SATURN";
                countries = Encoding.ASCII.GetString(header.Slice(0x40, 10));
            }
            else if (header[..15].SequenceEqual("SEGA SEGAKATANA"u8))
            {
                console = Consoles.Dreamcast;
                consoleName = "DREAMCAST";
                countries = Encoding.ASCII.GetString(header.Slice(0x30, 8));
            }
            else return null;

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

        private static GameInfo? IdentifyGameCube(string path, string serial)
        {
            byte[] header = new byte[0x80];
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                // An RVZ image has the start of the disc in its own header.
                if (GameFile.KindOf(path) == GameFileKind.Rvz) stream.Position = RvzImage.DiscHeaderOffset;
                if (stream.Length < stream.Position + header.Length) return null;
                stream.ReadExactly(header);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            // Nintendo GameCube disc magic: C2 33 9F 3D at 0x1C.
            if (header[0x1C] != 0xC2 || header[0x1D] != 0x33 ||
                header[0x1E] != 0x9F || header[0x1F] != 0x3D)
                return null;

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

        public static GameInfo? ResolveXboxISO(string path, string serial = "")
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
                        Title = Path.GetFileNameWithoutExtension(path),
                        Serial = serial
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
