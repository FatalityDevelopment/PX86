using System.Text.RegularExpressions;

namespace PX86
{
    public sealed class DiscImage : IDisposable
    {
        public sealed record Track(int Number, int Start, int FileStart, int FileEnd, int End, int SectorBytes, int UserOffset, bool Audio, string Path, long Offset);
        private readonly Dictionary<string, FileStream> files = new(StringComparer.OrdinalIgnoreCase);
        private CHDImage? chd;
        public readonly List<Track> Tracks = new();
        public string Path { get; private set; } = string.Empty;
        public string Error { get; private set; } = string.Empty;

        public bool Mount(string path, bool allowGdi)
        {
            if (path.Length == 0) { Dispose(); return true; }
            GameFileKind kind = GameFile.KindOf(path);
            if (kind == GameFileKind.Chd)
            {
                var image = new CHDImage();
                if (image.Open(path, allowGdi) < 0)
                {
                    Error = image.Error;
                    image.Dispose();
                    return false;
                }
                Dispose();
                chd = image;
                foreach (var t in image.Tracks)
                    Tracks.Add(new Track(t.Number, t.Start, t.FileStart, t.FileEnd, t.End, t.DataSize,
                        t.DataSize == 2352 && !t.Audio ? (t.Mode1 ? 16 : 24) : 0, t.Audio, path, 0));
                Path = path;
                Error = string.Empty;
                return true;
            }
            var opened = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
            var tracks = new List<Track>();
            try
            {
                path = System.IO.Path.GetFullPath(path);
                switch (kind)
                {
                    case GameFileKind.Cue:
                    {
                        CueSheet cue = CueSheet.Open(path);
                        foreach (var t in cue.Tracks)
                            tracks.Add(new Track(t.Number, t.Start, t.FileStart, t.FileEnd, t.End, 2352,
                                t.Mode == "MODE2/2352" ? 24 : 16, t.Audio, t.Path, (long)t.Index0 * 2352));
                        break;
                    }
                    case GameFileKind.Image:
                    {
                        byte[] first = new byte[16];
                        using (FileStream image = new(path, FileMode.Open, FileAccess.Read, FileShare.Read)) image.ReadAtLeast(first, first.Length, false);
                        bool raw = GameFile.IsRawSector(first);
                        int size = raw ? 2352 : 2048;
                        long length = new FileInfo(path).Length;
                        if (length <= 0 || length % size != 0 || length / size > int.MaxValue)
                            throw new InvalidDataException("Invalid disc image length.");
                        int count = (int)(length / size);
                        tracks.Add(new Track(1, 0, 0, count, count, size, !raw ? 0 : first[15] == 2 ? 24 : 16, false, path, 0));
                        break;
                    }
                    case GameFileKind.Gdi when allowGdi:
                    {
                        string[] lines = File.ReadAllLines(path).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
                        if (lines.Length < 2 || !int.TryParse(lines[0].Trim(), out int count) || count != lines.Length - 1 || count > 99)
                            throw new InvalidDataException("Invalid GDI track count.");
                        string folder = System.IO.Path.GetDirectoryName(path)!;
                        for (int i = 1; i < lines.Length; i++)
                        {
                            var m = Regex.Match(lines[i].Trim(), "^(\\d+)\\s+(\\d+)\\s+(\\d+)\\s+(\\d+)\\s+(?:\"([^\"]+)\"|(.+?))\\s+(\\d+)$");
                            if (!m.Success) throw new InvalidDataException("Invalid GDI track: " + lines[i]);
                            int number = int.Parse(m.Groups[1].Value), start = int.Parse(m.Groups[2].Value), type = int.Parse(m.Groups[3].Value), size = int.Parse(m.Groups[4].Value);
                            string file = System.IO.Path.GetFullPath(m.Groups[5].Success ? m.Groups[5].Value : m.Groups[6].Value, folder);
                            long offset = long.Parse(m.Groups[7].Value);
                            long length = new FileInfo(file).Length - offset;
                            if (number != i || size is not (2048 or 2352) || type is not (0 or 4) || type == 0 && size != 2352 || length <= 0 || length % size != 0 || length / size > int.MaxValue)
                                throw new InvalidDataException("Invalid GDI track layout: " + number);
                            int end = checked(start + (int)(length / size));
                            if (i > 1 && start < tracks[^1].End) throw new InvalidDataException("Overlapping GDI tracks.");
                            tracks.Add(new Track(number, start, start, end, end, size, size == 2352 ? 16 : 0, type == 0, file, offset));
                        }
                        break;
                    }
                    default: throw new InvalidDataException("Unsupported disc format.");
                }
                foreach (var track in tracks)
                    if (!opened.ContainsKey(track.Path)) opened.Add(track.Path, new FileStream(track.Path, FileMode.Open, FileAccess.Read, FileShare.Read));
                Dispose();
                foreach (var pair in opened) files.Add(pair.Key, pair.Value);
                Tracks.AddRange(tracks);
                Path = path;
                Error = string.Empty;
                return true;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException)
            {
                foreach (var file in opened.Values) file.Dispose();
                Error = e.Message;
                return false;
            }
        }

        // User-data sector read. Audio and virtual gaps are not data sectors.
        public int ReadSector(int lba, Span<byte> destination)
        {
            if (chd != null)
            {
                int result = chd.ReadSector(lba, destination);
                if (result < 0) Error = chd.Error;
                return result;
            }
            if (destination.Length < 2048) return -2;
            foreach (Track track in Tracks)
            {
                if (lba < track.FileStart || lba >= track.FileEnd || track.Audio) continue;
                try
                {
                    FileStream file = files[track.Path];
                    file.Position = track.Offset + (long)(lba - track.FileStart) * track.SectorBytes + track.UserOffset;
                    file.ReadExactly(destination[..2048]);
                    return 0;
                }
                catch (IOException e) { Error = e.Message; return -2; }
            }
            Error = "Disc data sector is unavailable: " + lba;
            return -2;
        }

        // Sector transport for controllers that require headers and error-correction data.
        // Existing cooked-sector callers are unchanged.
        public int ReadRawDataSector(int lba, Span<byte> destination)
        {
            if (destination.Length < 2352 || lba < 0) return -2;
            if (chd != null)
            {
                if (chd.IsAudio(lba)) { Error = "Expected a data sector: " + lba; return -2; }
                int result = chd.ReadRawSector(lba, destination);
                if (result < 0) Error = chd.Error;
                return result;
            }
            destination = destination[..2352];
            foreach (Track track in Tracks)
            {
                if (lba < track.FileStart || lba >= track.FileEnd || track.Audio) continue;
                try
                {
                    FileStream file = files[track.Path];
                    file.Position = track.Offset + (long)(lba - track.FileStart) * track.SectorBytes;
                    if (track.SectorBytes == 2352)
                    {
                        file.ReadExactly(destination);
                        return 0;
                    }
                    if (track.SectorBytes != 2048 || track.Audio) break;
                    destination.Clear();
                    destination.Slice(1, 10).Fill(0xFF);
                    int fad = lba + 150;
                    int minute = fad / 4500, second = fad / 75 % 60, frame = fad % 75;
                    destination[12] = (byte)((minute / 10 << 4) | minute % 10);
                    destination[13] = (byte)((second / 10 << 4) | second % 10);
                    destination[14] = (byte)((frame / 10 << 4) | frame % 10);
                    destination[15] = 1;
                    file.ReadExactly(destination.Slice(16, 2048));
                    CHDImage.CompleteMode1(destination);
                    return 0;
                }
                catch (IOException e) { Error = e.Message; return -2; }
            }
            Error = "Raw disc sector unavailable: " + lba;
            return -2;
        }

        // CD-DA transport uses signed little-endian stereo PCM, as does the CHD reader.
        public int ReadAudioSector(int lba, Span<byte> destination)
        {
            if (destination.Length < 2352) return -2;
            destination = destination[..2352];
            if (chd != null)
            {
                if (!chd.IsAudio(lba)) { Error = "Expected an audio sector: " + lba; return -2; }
                int result = chd.ReadRawSector(lba, destination);
                if (result < 0) Error = chd.Error;
                return result;
            }
            foreach (Track track in Tracks)
            {
                if (!track.Audio || lba < track.FileStart || lba >= track.End) continue;
                if (lba >= track.FileEnd) { destination.Clear(); return 0; }
                if (track.SectorBytes != 2352) break;
                try
                {
                    FileStream file = files[track.Path];
                    file.Position = track.Offset + (long)(lba - track.FileStart) * 2352;
                    file.ReadExactly(destination);
                    return 0;
                }
                catch (IOException e) { Error = e.Message; return -2; }
            }
            Error = "Disc audio sector unavailable: " + lba;
            return -2;
        }

        public void Dispose()
        {
            chd?.Dispose();
            chd = null;
            foreach (var file in files.Values) file.Dispose();
            files.Clear();
            Tracks.Clear();
            Path = string.Empty;
        }
    }
}
