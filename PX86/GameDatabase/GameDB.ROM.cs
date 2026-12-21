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
        private static readonly byte[] GameBoyLogo =
        [
            0xCE, 0xED, 0x66, 0x66, 0xCC, 0x0D, 0x00, 0x0B, 0x03, 0x73, 0x00, 0x83,
            0x00, 0x0C, 0x00, 0x0D, 0x00, 0x08, 0x11, 0x1F, 0x88, 0x89, 0x00, 0x0E,
            0xDC, 0xCC, 0x6E, 0xE6, 0xDD, 0xDD, 0xD9, 0x99, 0xBB, 0xBB, 0x67, 0x63,
            0x6E, 0x0E, 0xEC, 0xCC, 0xDD, 0xDC, 0x99, 0x9F, 0xBB, 0xB9, 0x33, 0x3E
        ];

        public static async Task<GameInfo?> ResolveGameROMAsync(string path, CancellationToken cancellationToken = default)
        {
            GameInfo? identified = await IdentifyGameROMAsync(path, cancellationToken).ConfigureAwait(false);
            return identified == null ? null : await ResolveGameMetadataAsync(identified, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<GameInfo?> IdentifyGameROMAsync(string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            string console;
            string serial = string.Empty;
            string region = string.Empty;
            string title = Path.GetFileNameWithoutExtension(path);
            string headerTitle = string.Empty;
            string extension = Path.GetExtension(path);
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

            if (extension.Equals(".nds", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsNintendoDS(header, length, fileLength)) return null;
                console = "NDS";
                serial = ReadTitle(header, 0x0C, 4);
                headerTitle = ReadTitle(header, 0, 12);
                region = NintendoRegion(serial);
            }
            else if (length >= 0x200 && header.AsSpan(0x100, 4).SequenceEqual("SEGA"u8))
            {
                console = "GENESIS";
                serial = ReadTitle(header, 0x180, 14);
                headerTitle = ReadTitle(header, 0x150, 48);
                region = ReadTitle(header, 0x1F0, 16);
            }
            else if (header.AsSpan(0, 4).SequenceEqual("NES\x1A"u8))
            {
                console = "NES";
            }
            else if (header.AsSpan(0, 4).SequenceEqual("FDS\x1A"u8))
            {
                console = "NES";
            }
            else if (IsGameBoy(header, length))
            {
                console = (header[0x143] & 0x80) != 0 ? "GBC" : "GB";
                string name = ReadTitle(header, 0x134, (header[0x143] & 0x80) != 0 ? 11 : 16);
                if (name.Length > 0) headerTitle = name;
            }
            else if (IsGameBoyAdvance(header, length))
            {
                console = "GBA";
                serial = ReadTitle(header, 0xAC, 4);
                string name = ReadTitle(header, 0xA0, 12);
                if (name.Length > 0) headerTitle = name;
                region = NintendoRegion(serial);
            }
            else if (IsNintendo64(header))
            {
                console = "N64";
                // N64 ROM formats differ in byte order; hash the supplied bytes unchanged.
                serial = ReadTitle(header, 0x3B, 4);
                region = NintendoRegion(serial);
            }
            else if ((extension.Equals(".sfc", StringComparison.OrdinalIgnoreCase) ||
                      extension.Equals(".smc", StringComparison.OrdinalIgnoreCase) ||
                      extension.Equals(".fig", StringComparison.OrdinalIgnoreCase) ||
                      extension.Equals(".swc", StringComparison.OrdinalIgnoreCase)) &&
                     TryReadSuperNintendoHeader(header, length, out string snesTitle, out region))
            {
                console = "SNES";
                if (snesTitle.Length > 0) headerTitle = snesTitle;
            }
            else
            {
                return null;
            }

            byte? consoleType = ConsoleId(console);
            if (!consoleType.HasValue) return null;

            string sha256;
            string sha1;
            string md5;
            string[] hashes;
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using IncrementalHash sha256Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using IncrementalHash sha1Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                using IncrementalHash md5Hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                bool copierHeader = console == "SNES" && stream.Length % 0x8000 == 512;
                using IncrementalHash? cleanSha256 = copierHeader ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                using IncrementalHash? cleanSha1 = copierHeader ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
                using IncrementalHash? cleanMd5 = copierHeader ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
                long position = 0;
                byte[] buffer = new byte[128 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    sha256Hash.AppendData(buffer, 0, read);
                    sha1Hash.AppendData(buffer, 0, read);
                    md5Hash.AppendData(buffer, 0, read);
                    if (copierHeader)
                    {
                        int skip = (int)Math.Clamp(512 - position, 0, read);
                        if (read > skip)
                        {
                            cleanSha256!.AppendData(buffer, skip, read - skip);
                            cleanSha1!.AppendData(buffer, skip, read - skip);
                            cleanMd5!.AppendData(buffer, skip, read - skip);
                        }
                    }
                    position += read;
                }

                sha256 = Convert.ToHexString(sha256Hash.GetHashAndReset());
                sha1 = Convert.ToHexString(sha1Hash.GetHashAndReset());
                md5 = Convert.ToHexString(md5Hash.GetHashAndReset());
                hashes = copierHeader
                    ? [sha256, sha1, md5, Convert.ToHexString(cleanSha256!.GetHashAndReset()),
                        Convert.ToHexString(cleanSha1!.GetHashAndReset()), Convert.ToHexString(cleanMd5!.GetHashAndReset())]
                    : [sha256, sha1, md5];
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            return new GameInfo
            {
                ConsoleType = consoleType.Value, Console = console, MediaType = 2, FilePath = path,
                Title = title, LookupTitle = headerTitle, Serial = serial, Region = region, Hash = sha256,
                Hashes = hashes
            };
        }

        private static bool IsGameBoy(byte[] header, int length)
        {
            return length > 0x150 && header.AsSpan(0x104, GameBoyLogo.Length).SequenceEqual(GameBoyLogo);
        }

        private static bool IsGameBoyAdvance(byte[] header, int length)
        {
            return length > 0xC0 && header[0xB2] == 0x96 &&
                   header[4] == 0x24 && header[5] == 0xFF &&
                   header[6] == 0xAE && header[7] == 0x51;
        }

        private static unsafe bool IsNintendoDS(byte[] header, int length, long fileLength)
        {
            if (length < 0x200) return false;
            fixed (byte* p = header)
            {
                uint arm9Offset = *(uint*)(p + 0x20);
                uint arm9Size = *(uint*)(p + 0x2C);
                uint arm7Offset = *(uint*)(p + 0x30);
                uint arm7Size = *(uint*)(p + 0x3C);
                return arm9Offset >= 0x200 && arm9Size != 0 && (ulong)arm9Offset + arm9Size <= (ulong)fileLength &&
                       arm7Offset >= 0x200 && arm7Size != 0 && (ulong)arm7Offset + arm7Size <= (ulong)fileLength;
            }
        }

        private static bool IsNintendo64(byte[] header)
        {
            uint magic = BinaryPrimitives.ReadUInt32BigEndian(header);
            return magic is 0x80371240 or 0x40123780 or 0x37804012;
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
