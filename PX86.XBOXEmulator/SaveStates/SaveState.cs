using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace PX86.XBOXEmulator.SaveStates;

internal static class SaveState
{
    private const int FormatVersion = 7;
    private const string EntryName = "xbox.sbin";

    internal static bool Save(string path, Program console)
    {
        string temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using (var archive = new ZipArchive(File.Create(temporary), ZipArchiveMode.Create))
            {
                using var hash = SHA256.Create();
                byte[] digest;
                using (var stream = archive.CreateEntry(EntryName, CompressionLevel.Optimal).Open())
                using (var crypto = new CryptoStream(stream, hash, CryptoStreamMode.Write))
                {
                    using (var writer = new BinaryWriter(crypto, Encoding.UTF8, leaveOpen: true))
                    {
                        writer.Write(FormatVersion);
                        console.WriteState(writer);
                    }
                    crypto.FlushFinalBlock();
                    digest = hash.Hash!;
                }
                using var checksum = archive.CreateEntry("sha256", CompressionLevel.NoCompression).Open();
                checksum.Write(digest);
            }
            File.Move(temporary, path, true);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or CryptographicException)
        {
            console.SetStateError(failure.Message); return false;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static bool Load(string path, Program console)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var data = archive.GetEntry(EntryName);
            var checksum = archive.GetEntry("sha256");
            if (data == null || checksum == null || checksum.Length != 32 || data.Length < 64 * 1024 * 1024)
                throw new InvalidDataException("Invalid Xbox save state.");
            Span<byte> expected = stackalloc byte[32];
            using (var stream = checksum.Open()) stream.ReadExactly(expected);
            using (var stream = data.Open())
                if (!SHA256.HashData(stream).AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException("Xbox save state checksum mismatch.");
            using var input = data.Open();
            using var reader = new BinaryReader(input);
            int version = reader.ReadInt32();
            if (version < 2 || version > FormatVersion) throw new InvalidDataException("Unsupported Xbox save state version.");
            console.ReadState(reader, version);
            if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing Xbox state data.");
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or CryptographicException)
        {
            console.SetStateError(failure.Message); return false;
        }
    }
}
