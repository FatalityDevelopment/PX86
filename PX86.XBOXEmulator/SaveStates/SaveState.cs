using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace PX86.XBOXEmulator.SaveStates;

internal static class SaveState
{
    private const int FormatVersion = 7;
    private const string EntryName = "xbox.sbin";
    // The HDD cache partitions this state depends on; absent in older states.
    private const string CacheEntryName = "cache";
    // The BIOS and the MCPX boot ROM; older states have only their checksums.
    private const string FirmwareEntryName = "bios";

    internal static bool Save(string path, Program console)
    {
        string temporary = path + ".tmp";
        try
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(folder);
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
                checksum.Dispose();
                using (var writer = new BinaryWriter(archive.CreateEntry(FirmwareEntryName, CompressionLevel.Fastest).Open()))
                    console.SaveFirmware(writer);
                using var caches = new MemoryStream();
                using (var writer = new BinaryWriter(caches, Encoding.UTF8, leaveOpen: true))
                    if (!console.SaveCaches(writer, folder)) caches.SetLength(0);
                if (caches.Length != 0)
                {
                    using var entry = archive.CreateEntry(CacheEntryName, CompressionLevel.Fastest).Open();
                    caches.Position = 0; caches.CopyTo(entry);
                }
            }
            File.Move(temporary, path, true);
            Compact(folder, console);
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

    // Cache clusters only overwritten or deleted states used. The state is
    // already saved: a failure here, or an unreadable state, keeps them all.
    private static void Compact(string folder, Program console)
    {
        try
        {
            var live = new HashSet<UInt128>();
            foreach (string file in Directory.EnumerateFiles(folder, "*.sav"))
            {
                using var archive = ZipFile.OpenRead(file);
                if (archive.GetEntry(CacheEntryName) is not ZipArchiveEntry entry) continue;
                using var reader = new BinaryReader(new BufferedStream(entry.Open(), 1 << 16));
                PX86.XBOXEmulator.HWController.FatxFolderDisk.CacheHashes(reader, live);
            }
            console.CompactCaches(folder, live);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException) { }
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
            // Resolved completely before the live console changes.
            Action? mountCaches = null;
            if (archive.GetEntry(CacheEntryName) is ZipArchiveEntry caches)
            {
                using var buffered = new BinaryReader(new BufferedStream(caches.Open(), 1 << 16));
                mountCaches = console.ReadCaches(buffered, Path.GetDirectoryName(Path.GetFullPath(path))!);
            }
            byte[]? firmware = null;
            if (archive.GetEntry(FirmwareEntryName) is ZipArchiveEntry roms)
            {
                if (roms.Length > 512 + 0x100000) throw new InvalidDataException("The save state's Xbox BIOS is damaged.");
                firmware = new byte[roms.Length];
                using var stream = roms.Open();
                stream.ReadExactly(firmware);
            }
            console.ReadState(reader, version, firmware);
            mountCaches?.Invoke();
            if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing Xbox state data.");
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or CryptographicException)
        {
            console.SetStateError(failure.Message); return false;
        }
    }
}
