using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PX86.GameDatabase
{
    public static partial class GameDB
    {
        private const int HeaderSize = 0x10200;
        private const long LargestHashedROM = 64 * 1024 * 1024;
        private static async Task<GameInfo?> IdentifyGameROMAsync(string path, Consoles type, string serial, CancellationToken cancellationToken, bool withHash = true)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            string console;
            string region = string.Empty;
            string title = Path.GetFileNameWithoutExtension(path);
            string headerTitle = string.Empty;
            byte[] header = new byte[HeaderSize];
            int length;
            long fileLength;

            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                fileLength = stream.Length;
                length = (int)Math.Min(fileLength, header.Length);
                stream.ReadExactly(header.AsSpan(0, length));
                if (length < 16) return null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            switch (type)
            {
                case Consoles.NDS when length >= 0x200:
                    console = "NDS";
                    headerTitle = ReadTitle(header, 0, 12);
                    region = NintendoRegion(serial);
                    break;
                case Consoles.Sega when length >= 0x200 && header.AsSpan(0x100, 4).SequenceEqual("SEGA"u8):
                    console = "GENESIS";
                    headerTitle = ReadTitle(header, 0x150, 48);
                    region = ReadTitle(header, 0x1F0, 16);
                    break;
                case Consoles.NES when header.AsSpan(0, 4).SequenceEqual("NES\x1A"u8) || header.AsSpan(0, 4).SequenceEqual("FDS\x1A"u8):
                    console = "NES";
                    break;
                case Consoles.GameBoy or Consoles.GameBoyColor when length > 0x150:
                    console = type == Consoles.GameBoyColor ? "GBC" : "GB";
                    headerTitle = ReadTitle(header, 0x134, type == Consoles.GameBoyColor ? 11 : 16);
                    break;
                case Consoles.GBA when length > 0xC0:
                    console = "GBA";
                    headerTitle = ReadTitle(header, 0xA0, 12);
                    region = NintendoRegion(serial);
                    break;
                case Consoles.N64:
                    console = "N64";
                    // N64 ROM formats differ in byte order; hash the supplied bytes unchanged.
                    region = NintendoRegion(serial);
                    break;
                case Consoles.SNES:
                    console = "SNES";
                    if (TryReadSuperNintendoHeader(header, length, out string snesTitle, out region)) headerTitle = snesTitle;
                    break;
                default: return null;
            }

            byte? consoleType = ConsoleId(console);
            if (!consoleType.HasValue) return null;

            string[] hashes = [];
            // GameDB knows the hashes of small cartridges only. A larger file is found by its serial and
            // name, from the header alone. One kind of hash is enough: GameDB has every kind of each.
            if (withHash && console != "NDS" && fileLength <= LargestHashedROM)
            {
                try
                {
                    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                    using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                    bool copierHeader = console == "SNES" && stream.Length % 0x8000 == 512;
                    using IncrementalHash? clean = copierHeader ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
                    long position = 0;
                    byte[] buffer = new byte[128 * 1024];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        if (clean != null)
                        {
                            int skip = (int)Math.Clamp(512 - position, 0, read);
                            if (read > skip) clean.AppendData(buffer, skip, read - skip);
                        }
                        position += read;
                    }
                    hashes = clean == null ? [Convert.ToHexString(hash.GetHashAndReset())]
                        : [Convert.ToHexString(hash.GetHashAndReset()), Convert.ToHexString(clean.GetHashAndReset())];
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }

            return new GameInfo
            {
                ConsoleType = consoleType.Value, Console = console, MediaType = 2, FilePath = path,
                Title = title, LookupTitle = headerTitle, Serial = serial, Region = region, Hashes = hashes
            };
        }

        private static bool TryReadSuperNintendoHeader(byte[] rom, int length, out string title, out string region)
        {
            title = string.Empty;
            region = string.Empty;
            int bestScore = 0;
            foreach (int offset in new[] { 0x7FC0, 0xFFC0, 0x81C0, 0x101C0 })
            {
                if (offset + 0x40 > length) continue;

                int score = 0;
                ushort checksum = BinaryPrimitives.ReadUInt16LittleEndian(rom.AsSpan(offset + 0x1E));
                ushort inverse = BinaryPrimitives.ReadUInt16LittleEndian(rom.AsSpan(offset + 0x1C));
                if ((ushort)(checksum ^ inverse) == 0xFFFF && checksum != 0) score += 4;
                if ((rom[offset + 0x15] & 0xEF) is 0x20 or 0x21 or 0x22 or 0x23 or 0x25 or 0x30 or 0x31 or 0x32 or 0x35) score += 2;
                if (rom[offset + 0x3D] >= 0x80) score += 2;

                string candidate = ReadTitle(rom, offset, 21);
                if (candidate.Length >= 3) score++;
                if (score < 7 || score <= bestScore) continue;

                bestScore = score;
                title = candidate;
                region = rom[offset + 0x19] switch
                {
                    0x00 => "JAPAN",
                    0x01 => "USA",
                    0x02 => "EUROPE",
                    _ => string.Empty
                };
            }
            return bestScore >= 7;
        }

        private static string ReadTitle(byte[] bytes, int offset, int size)
        {
            string value = Encoding.ASCII.GetString(bytes, offset, size).TrimEnd('\0', ' ');
            foreach (char character in value)
                if (char.IsControl(character)) return string.Empty;
            return value.Trim();
        }

        private static string NintendoRegion(string serial)
        {
            if (serial.Length != 4) return string.Empty;
            return serial[3] switch
            {
                'E' => "USA", 'J' => "JAPAN", 'P' => "EUROPE", _ => string.Empty
            };
        }
    }
}
