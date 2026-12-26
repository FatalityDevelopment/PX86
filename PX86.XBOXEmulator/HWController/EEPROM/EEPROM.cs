using System.Numerics;
using System.Security.Cryptography;

namespace PX86.XBOXEmulator.HWController
{
    // Xbox serial EEPROM security section, factory settings and user settings.
    // The HMAC initial states are the SHA-1 states after the 64-byte key pads.
    public static class EEPROM
    {
        private static readonly uint[] Inner10 = [0x72127625, 0x336472B9, 0xBE609BEA, 0xF55E226B, 0x99958DAC];
        private static readonly uint[] Outer10 = [0x76441D41, 0x4DE82659, 0x2E8EF85E, 0xB256FACA, 0xC4FE2DE8];
        private static readonly uint[] Inner11 = [0x39B06E79, 0xC9BD25E8, 0xDBC6B498, 0x40B4389D, 0x86BBD7ED];
        private static readonly uint[] Outer11 = [0x9B49BED3, 0x84B430FC, 0x6B8749CD, 0xEBFE5FE5, 0xD96E7393];

        private static byte[] Hash(byte[] bytes, uint[] state)
        {
            // All EEPROM HMAC messages fit in one padded SHA-1 block (20 or 28 bytes).
            byte[] block = new byte[64];
            bytes.CopyTo(block, 0);
            block[bytes.Length] = 0x80;
            int bits = (64 + bytes.Length) * 8;
            block[62] = (byte)(bits >> 8);
            block[63] = (byte)bits;
            uint[] w = new uint[80];
            for (int i = 0; i < 16; i++)
                w[i] = ((uint)block[i * 4] << 24) | ((uint)block[i * 4 + 1] << 16) | ((uint)block[i * 4 + 2] << 8) | block[i * 4 + 3];
            for (int i = 16; i < 80; i++) w[i] = BitOperations.RotateLeft(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
            uint a = state[0], b = state[1], c = state[2], d = state[3], e = state[4];
            unchecked
            {
                for (int i = 0; i < 80; i++)
                {
                    uint f, k;
                    if (i < 20) { f = (b & c) | (~b & d); k = 0x5A827999; }
                    else if (i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1; }
                    else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC; }
                    else { f = b ^ c ^ d; k = 0xCA62C1D6; }
                    uint t = BitOperations.RotateLeft(a, 5) + f + e + k + w[i];
                    e = d; d = c; c = BitOperations.RotateLeft(b, 30); b = a; a = t;
                }
                uint[] result = [a + state[0], b + state[1], c + state[2], d + state[3], e + state[4]];
                byte[] digest = new byte[20];
                for (int i = 0; i < 5; i++)
                    for (int j = 0; j < 4; j++) digest[4 * i + j] = (byte)(result[i] >> (24 - 8 * j));
                return digest;
            }
        }
        private static byte[] HMAC(byte revision, byte[] data) => revision == 0xC3
            ? Hash(Hash(data, Inner11), Outer11) : Hash(Hash(data, Inner10), Outer10);

        // PX86's own BIOS (PX86-XBoxBios) has keys of its own instead of the original ones: these texts.
        private static byte[] OwnHMAC(byte revision, byte[] data) => HMACSHA1.HashData(
            revision == 0xC3 ? "PX86-XBoxBios EEPROM 1.1"u8 : "PX86-XBoxBios EEPROM 1.0"u8, data);
        // Its kernel lies in the flash ROM as it is in memory, with this mark in front of the PE header.
        internal const uint OwnMark = 0x36385850, OwnMarkAt = 0x20; // "PX86"
        public static bool IsOwnFirmware(ReadOnlySpan<byte> bios)
        {
            for (int at = 0, next; (next = bios[at..].IndexOf("MZ"u8)) >= 0; at += next + 1)
                if (bios.Length - at - next >= 0x40 && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bios[(at + next + (int)OwnMarkAt)..]) == OwnMark) return true;
            return false;
        }
        // The EEPROM as the chosen BIOS reads it. The file always has the original encryption, so the same
        // console, with its HDD key and region, works with either BIOS.
        public static byte[] ForFirmware(byte[] bytes, byte revision, ReadOnlySpan<byte> bios) =>
            IsOwnFirmware(bios) ? Encrypt(bytes, revision, HMAC, OwnHMAC) : (byte[])bytes.Clone();
        public static byte[] ForFile(byte[] bytes, byte revision) => Encrypt(bytes, revision, OwnHMAC, HMAC);
        // From one encryption of the security section to the other. Bytes that do not have the first stay as they are.
        private static byte[] Encrypt(byte[] bytes, byte revision, Func<byte, byte[], byte[]> from, Func<byte, byte[], byte[]> to)
        {
            byte[] result = (byte[])bytes.Clone();
            if (bytes.Length != 256) return result;
            byte[] hash = bytes[..20], security = bytes[20..48];
            Crypt(security, from(revision, hash));
            if (!CryptographicOperations.FixedTimeEquals(hash, from(revision, security))) return result;
            hash = to(revision, security);
            Crypt(security, to(revision, hash));
            hash.CopyTo(result, 0); security.CopyTo(result, 20);
            return result;
        }

        private static void Crypt(byte[] bytes, byte[] key)
        {
            byte[] s = new byte[256];
            for (int i = 0; i < 256; i++) s[i] = (byte)i;
            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + s[i] + key[i % key.Length]) & 255;
                (s[i], s[j]) = (s[j], s[i]);
            }
            int index = 0; j = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                index = (index + 1) & 255; j = (j + s[index]) & 255;
                (s[index], s[j]) = (s[j], s[index]);
                bytes[i] ^= s[(s[index] + s[j]) & 255];
            }
        }
        private static void Write32(byte[] bytes, int offset, uint value)
        {
            for (int i = 0; i < 4; i++) bytes[offset + i] = (byte)(value >> (8 * i));
        }
        private static uint Checksum(byte[] bytes, int start, int end)
        {
            ulong sum = 0;
            for (int i = start; i < end; i += 4)
                sum += (uint)bytes[i] | ((uint)bytes[i + 1] << 8) | ((uint)bytes[i + 2] << 16) | ((uint)bytes[i + 3] << 24);
            while ((sum >> 32) != 0) sum = (uint)sum + (sum >> 32);
            return ~(uint)sum;
        }
        public static byte[] Generate(byte revision)
        {
            byte[] bytes = new byte[256];
            byte[] security = RandomNumberGenerator.GetBytes(28);
            Write32(security, 24, 1); // North America
            byte[] hash = HMAC(revision, security);
            Crypt(security, HMAC(revision, hash));
            hash.CopyTo(bytes, 0); security.CopyTo(bytes, 0x14);
            for (int i = 0; i < 12; i++) bytes[0x34 + i] = (byte)('0' + RandomNumberGenerator.GetInt32(10));
            bytes[0x40] = 0x00; bytes[0x41] = 0x50; bytes[0x42] = 0xF2;
            RandomNumberGenerator.GetBytes(3).CopyTo(bytes, 0x43);
            RandomNumberGenerator.GetBytes(16).CopyTo(bytes, 0x48);
            Write32(bytes, 0x58, 0x00400100); // NTSC-M
            // UTC, no daylight-saving adjustment; English language.
            bytes[0x68] = bytes[0x6C] = (byte)'U';
            bytes[0x69] = bytes[0x6D] = (byte)'T';
            bytes[0x6A] = bytes[0x6E] = (byte)'C';
            Write32(bytes, 0x90, 1);
            Write32(bytes, 0x30, Checksum(bytes, 0x34, 0x60));
            Write32(bytes, 0x60, Checksum(bytes, 0x64, 0xC0));
            return bytes;
        }
        public static int ReadKey(byte[] bytes, byte revision, out byte[] key)
        {
            key = [];
            if (bytes.Length != 256) return -2;
            byte[] hash = bytes[..20];
            byte[] security = bytes[20..48];
            Crypt(security, HMAC(revision, hash));
            if (!CryptographicOperations.FixedTimeEquals(hash, HMAC(revision, security))) return -2;
            key = security[8..24];
            return 0;
        }
        private static readonly byte[] BootROM10 = Convert.FromHexString(
            "E99E3A772BF5F5D262786AEE895664EB96136196E37732FE66E14AE062F20335");
        // The console an EEPROM belongs to: 0xB2 = 1.0, 0xC3 = 1.1 and later. Only the key of its own
        // revision decrypts it. A console without one yet is that of its boot ROM; PX86's own runs on both.
        public static byte FindRevision(string path, ReadOnlySpan<byte> bios, ReadOnlySpan<byte> mcpx)
        {
            try
            {
                if (File.Exists(path)) return ReadKey(File.ReadAllBytes(path), 0xC3, out _) == 0 ? (byte)0xC3 : (byte)0xB2;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return 0xB2; } // Load reports it
            return IsOwnFirmware(bios) || SHA256.HashData(mcpx).AsSpan().SequenceEqual(BootROM10) ? (byte)0xB2 : (byte)0xC3;
        }
        public static int Load(string path, byte revision, out byte[] bytes, out string error)
        {
            bytes = []; error = string.Empty;
            try
            {
                if (File.Exists(path)) bytes = File.ReadAllBytes(path);
                else
                {
                    bytes = Generate(revision);
                    // CreateNew prevents a second emulator instance overwriting a console identity.
                    using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(bytes); file.Flush(true);
                }
                if (bytes.Length != 256)
                { error = "Xbox EEPROM must contain 256 bytes: " + path; return -2; }
                if (ReadKey(bytes, revision, out _) < 0)
                { error = "The Xbox EEPROM file is damaged or not from an Xbox: its key does not fit. Existing file preserved: " + path; return -2; }
                // Guest owns factory/user settings, including their checksums. Never silently repair them.
                return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            { error = "Xbox EEPROM load failed: " + failure.Message; return -2; }
        }
        public static int Save(string path, byte[] bytes, out string error)
        {
            error = string.Empty;
            if (bytes.Length != 256) { error = "Xbox EEPROM size invalid."; return -2; }
            try
            {
                // Replace only after the new contents have been written successfully.
                string temporary = path + ".tmp";
                using (FileStream file = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                { file.Write(bytes); file.Flush(true); }
                File.Move(temporary, path, true);
                return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            { error = "Xbox EEPROM save failed: " + failure.Message; return -2; }
        }
    }
}
