using System;
using System.IO;
using System.Text;

namespace PX86
{
    // ISO-9660 image and mounted-directory access. No dependency on an emulated device.
    // Instance: use for repeated reads. Static: convenient single-file access.
    public sealed partial class ISO : IDisposable
    {
        private const int SectorBytes = 2048;
        private readonly FileStream? stream;
        private readonly CHDImage? chd;
        private readonly object sync = new();
        private readonly string? directory;
        private readonly int physicalSectorBytes;
        private readonly int userDataOffset;
        private readonly long fileBase;
        private readonly Record root;
        private readonly long mediaLength;
        private bool disposed;
        public readonly string PathName;
        public long Length => directory != null ? virtualLength : mediaLength;
        public uint SectorCount => checked((uint)(Length / SectorBytes));

        public ISO(string path, bool allowCHD = false)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("ISO image path is required.", nameof(path));
            PathName = Path.GetFullPath(path);
            if (Directory.Exists(PathName))
            {
                directory = PathName;
                BuildVirtualIsoFromMountedRoot();
                if (!virtualIsoReady)
                    throw new InvalidDataException("Cannot construct ISO directory sectors.");
                root = new Record
                {
                    Lba = virtualRoot.Lba,
                    Size = checked((uint)virtualRoot.Size),
                    Directory = true,
                    Valid = true,
                    Name = string.Empty
                };
                return;
            }

            if (System.IO.Path.GetExtension(PathName).Equals(".chd", StringComparison.OrdinalIgnoreCase))
            {
                if (!allowCHD) throw new InvalidDataException("CHD is not supported by this console.");
                var image = new CHDImage();
                if (image.Open(PathName, false) < 0)
                {
                    image.Dispose();
                    throw new InvalidDataException(image.Error);
                }
                chd = image;
                var track = image.Tracks[0];
                mediaLength = (long)(track.FileEnd - track.Start) * SectorBytes;
                byte[] descriptor = new byte[SectorBytes];
                if (track.Audio || !TryReadSector(16, descriptor) || descriptor[0] != 1 ||
                    !descriptor.AsSpan(1, 5).SequenceEqual("CD001"u8) || descriptor[6] != 1)
                {
                    image.Dispose();
                    throw new InvalidDataException("No ISO-9660 primary volume descriptor in CHD data track.");
                }
                root = ParseRecord(descriptor, 156);
                if (!root.Valid || !root.Directory)
                {
                    image.Dispose();
                    throw new InvalidDataException("ISO root directory is invalid.");
                }
                return;
            }

            CueSheet.Track? cueTrack = null;
            if (System.IO.Path.GetExtension(PathName).Equals(".cue", StringComparison.OrdinalIgnoreCase))
            {
                var cue = CueSheet.Open(PathName);
                cueTrack = cue.Tracks[0];
                if (cueTrack.Audio) throw new InvalidDataException("CUE has no initial data track.");
                fileBase = (long)cueTrack.Index1 * 2352;
            }
            stream = new FileStream(cueTrack?.Path ?? PathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                // ISO-9660 data may be stored as plain 2048-byte sectors or
                // MODE1/MODE2 CD sectors, optionally with 96-byte subchannels.
                if (cueTrack != null)
                {
                    physicalSectorBytes = 2352;
                    userDataOffset = cueTrack.Mode == "MODE2/2352" ? 24 : 16;
                    if (!Probe(stream, physicalSectorBytes, userDataOffset, fileBase)) throw new InvalidDataException("No ISO-9660 descriptor in CUE data track.");
                }
                else if (Probe(stream, 2048, 0))
                {
                    physicalSectorBytes = 2048;
                    userDataOffset = 0;
                }
                else if (Probe(stream, 2352, 16))
                {
                    physicalSectorBytes = 2352;
                    userDataOffset = 16;
                }
                else if (Probe(stream, 2352, 24))
                {
                    physicalSectorBytes = 2352;
                    userDataOffset = 24;
                }
                else if (Probe(stream, 2448, 16))
                {
                    physicalSectorBytes = 2448;
                    userDataOffset = 16;
                }
                else if (Probe(stream, 2448, 24))
                {
                    physicalSectorBytes = 2448;
                    userDataOffset = 24;
                }
                else if (Probe(stream, 2336, 8))
                {
                    physicalSectorBytes = 2336;
                    userDataOffset = 8;
                }
                else
                    throw new InvalidDataException("No ISO-9660 primary volume descriptor at sector 16.");
                try
                {
                    mediaLength = cueTrack != null ? (long)(cueTrack.FileEnd - cueTrack.Start) * SectorBytes : stream.Length / physicalSectorBytes * SectorBytes;
                }
                catch (Exception ex)when (ex is IOException or NotSupportedException)
                {
                }

                byte[] descriptor = new byte[SectorBytes];
                if (!TryReadSector(16, descriptor))
                    throw new InvalidDataException("Cannot read ISO primary volume descriptor.");
                if (mediaLength == 0)
                    mediaLength = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(80, 4)) * SectorBytes;
                root = ParseRecord(descriptor, 156);
                if (!root.Valid || !root.Directory)
                    throw new InvalidDataException("ISO root directory is invalid.");
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed)
                    return;
                disposed = true;
                chd?.Dispose();
                stream?.Dispose();
                ClearVirtualIso();
            }
        }

        private void CheckDisposed()
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(ISO));
        }

        public static byte[] ReadFile(string imagePath, string entryPath)
        {
            using var iso = new ISO(imagePath);
            return iso.ReadFile(entryPath);
        }

        public static bool TryReadFile(string imagePath, string entryPath, out byte[] bytes)
        {
            using var iso = new ISO(imagePath);
            return iso.TryReadFile(entryPath, out bytes);
        }

        public static bool FileExists(string imagePath, string entryPath)
        {
            using var iso = new ISO(imagePath);
            return iso.FileExists(entryPath);
        }

        public static byte[] ReadSector(string imagePath, uint lba)
        {
            using var iso = new ISO(imagePath);
            return iso.ReadSector(lba);
        }

        public static string GetBootPath(string imagePath)
        {
            using var iso = new ISO(imagePath);
            return iso.GetBootPath();
        }

        public static bool TryGetBootPath(string imagePath, out string bootPath)
        {
            using var iso = new ISO(imagePath);
            return iso.TryGetBootPath(out bootPath);
        }

        public byte[] ReadFile(string entryPath)
        {
            if (!TryReadFile(entryPath, out byte[] bytes))
                throw new FileNotFoundException("File not found in image.", entryPath);
            return bytes;
        }

        public bool TryReadFile(string entryPath, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            lock (sync)
            {
                CheckDisposed();
                string path = Normalize(entryPath);
                if (path.Length == 0)
                    return false;
                if (directory != null)
                {
                    string? resolved = ResolveMountedPath(path);
                    if (resolved == null)
                        return false;
                    bytes = File.ReadAllBytes(resolved);
                    return true;
                }

                if (!FindEntry(path, out Record record) || record.Directory || record.Size > int.MaxValue)
                    return false;
                bytes = ReadRecord(record);
                return true;
            }
        }

        public bool FileExists(string entryPath)
        {
            lock (sync)
            {
                CheckDisposed();
                string path = Normalize(entryPath);
                if (path.Length == 0)
                    return false;
                if (directory != null)
                    return ResolveMountedPath(path) != null;
                return FindEntry(path, out Record record) && !record.Directory;
            }
        }

        public byte[] ReadSector(uint lba)
        {
            lock (sync)
            {
                CheckDisposed();
                byte[] bytes = new byte[SectorBytes];
                if (!TryReadSector(lba, bytes))
                    throw new EndOfStreamException($"Failed to read ISO LBA {lba}.");
                return bytes;
            }
        }

        public string GetBootPath()
        {
            if (!TryGetBootPath(out string bootPath))
                throw new InvalidDataException("SYSTEM.CNF has no BOOT2 entry.");
            return bootPath;
        }

        public bool TryGetBootPath(out string bootPath)
        {
            bootPath = string.Empty;
            if (!TryReadFile("SYSTEM.CNF;1", out byte[] cnf))
                return false;
            foreach (string raw in Encoding.ASCII.GetString(cnf).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Split('#')[0].Trim();
                int equals = line.IndexOf('=');
                if (equals <= 0 || !line.Substring(0, equals).Trim().Equals("BOOT2", StringComparison.OrdinalIgnoreCase))
                    continue;
                string value = line.Substring(equals + 1).Trim();
                if (value.Length == 0)
                    continue;
                bootPath = value.Replace('/', '\\');
                if (!bootPath.StartsWith("cdrom0:", StringComparison.OrdinalIgnoreCase) && !bootPath.StartsWith("cdrom:", StringComparison.OrdinalIgnoreCase))
                    bootPath = "cdrom0:\\" + bootPath.TrimStart('\\');
                return true;
            }

            return false;
        }

        private Entry[]? sectorFiles;
        public string ResolveSectorFile(uint lba)
        {
            lock (sync)
            {
                CheckDisposed();
                sectorFiles ??= GetEntries();
                foreach (Entry entry in sectorFiles)
                {
                    if (entry.IsDirectory || lba < entry.Lba)
                        continue;
                    ulong offset = ((ulong)lba - entry.Lba) * SectorBytes;
                    if (offset < entry.Size)
                        return offset == 0 ? entry.Path : $"{entry.Path}+0x{offset:X}";
                }

                return string.Empty;
            }
        }

        private static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;
            string result = path.Trim();
            int colon = result.IndexOf(':');
            if (colon >= 0)
                result = result.Substring(colon + 1);
            result = result.Replace('\\', '/').Trim('/');
            string[] parts = result.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
                if (part == "." || part == "..")
                    return string.Empty;
            return string.Join('/', parts);
        }

        private string? ResolveMountedPath(string entryPath)
        {
            string candidate = directory!;
            foreach (string part in entryPath.Split('/'))
            {
                string? match = null;
                foreach (string item in Directory.EnumerateFileSystemEntries(candidate))
                {
                    string name = Path.GetFileName(item);
                    if (FileNameEquals(name, part))
                    {
                        match = item;
                        break;
                    }
                }

                if (match == null)
                    return null;
                candidate = match;
            }

            return File.Exists(candidate) ? candidate : null;
        }
    }
}
