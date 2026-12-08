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

        private static GameInfo? IdentifyGameISO(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            // GameCube GCM discs have a native disc header rather than ISO-9660.
            bool cue = Path.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase);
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
                using ISO iso = new(path);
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

            byte? consoleType = ConsoleId(console);
            if (!consoleType.HasValue) return null;

            region = SerialRegion(serial);
            return new GameInfo
            {
                ConsoleType = consoleType.Value, Console = console, MediaType = 0, FilePath = path,
                Title = title, Serial = serial, Region = region
            };
        }

        private static GameInfo? IdentifyGameCube(string path)
        {
            byte[] header = new byte[0x80];
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < header.Length) return null;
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

        private static GameInfo? ResolveXboxISO(string path)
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
