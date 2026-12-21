using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace PX86
{
    // CUE positions are file-relative; the disc timeline is continuous across FILE records.
    public sealed class CueSheet
    {
        public sealed class Track
        {
            public int Number, Index0 = -1, Index1 = -1, Pregap, Postgap;
            public int Start, First, FileStart, FileEnd, End;
            public string Path = string.Empty, Mode = string.Empty;
            public bool Audio => Mode == "AUDIO";
        }
        public readonly List<Track> Tracks = new();
        public int Sectors { get; private set; }

        public static CueSheet FromCHD(CHDImage image)
        {
            var sheet = new CueSheet { Sectors = image.Sectors };
            foreach (var t in image.Tracks)
                sheet.Tracks.Add(new Track
                {
                    Number = t.Number, First = t.First, Start = t.Start,
                    FileStart = t.FileStart, FileEnd = t.FileEnd, End = t.End,
                    Mode = t.Audio ? "AUDIO" :
                        t.Mode1 ? "MODE1/2352" : "MODE2/2352"
                });
            return sheet;
        }

        public static CueSheet Open(string path)
        {
            var cue = new CueSheet();
            string folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
            string? file = null;
            Track? track = null;
            var files = new List<List<Track>>();
            List<Track>? group = null;
            foreach (string line in File.ReadLines(path))
            {
                string text = line.Trim();
                if (text.Length == 0) continue;
                string[] fields = Regex.Split(text, @"\s+");
                switch (fields[0].ToUpperInvariant())
                {
                    case "FILE":
                    {
                        var match = Regex.Match(text, "^FILE\\s+(?:\"([^\"]+)\"|(.+?))\\s+BINARY$", RegexOptions.IgnoreCase);
                        if (!match.Success) throw new InvalidDataException("Only CUE BINARY files are supported: " + text);
                        file = System.IO.Path.GetFullPath(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, folder);
                        group = new List<Track>(); files.Add(group); track = null;
                        break;
                    }
                    case "TRACK":
                        if (file == null || group == null || fields.Length != 3 || !int.TryParse(fields[1], out int number) || number != cue.Tracks.Count + 1 || number > 99)
                            throw new InvalidDataException("Invalid CUE TRACK: " + text);
                        string mode = fields[2].ToUpperInvariant();
                        if (mode is not ("MODE1/2352" or "MODE2/2352" or "AUDIO")) throw new InvalidDataException("Unsupported CUE track type: " + mode);
                        track = new Track { Number = number, Path = file, Mode = mode };
                        group.Add(track); cue.Tracks.Add(track);
                        break;
                    case "INDEX":
                        if (track == null || fields.Length != 3 || !int.TryParse(fields[1], out int index)) throw new InvalidDataException("Invalid CUE INDEX: " + text);
                        int frame = Frames(fields[2]);
                        if (index == 0) track.Index0 = frame;
                        if (index == 1) track.Index1 = frame;
                        break;
                    case "PREGAP":
                    case "POSTGAP":
                        if (track == null || fields.Length != 2) throw new InvalidDataException("Invalid CUE gap: " + text);
                        if (fields[0].Equals("PREGAP", StringComparison.OrdinalIgnoreCase)) track.Pregap = Frames(fields[1]);
                        else track.Postgap = Frames(fields[1]);
                        break;
                }
            }
            if (cue.Tracks.Count == 0) throw new InvalidDataException("CUE contains no tracks.");
            int cursor = 0;
            foreach (var tracks in files)
            {
                if (tracks.Count == 0) throw new InvalidDataException("CUE FILE contains no tracks.");
                long length = new FileInfo(tracks[0].Path).Length;
                if (length <= 0 || length % 2352 != 0 || length / 2352 > int.MaxValue) throw new InvalidDataException("Invalid raw BIN length: " + tracks[0].Path);
                int sectors = (int)(length / 2352);
                for (int i = 0; i < tracks.Count; i++)
                {
                    Track t = tracks[i];
                    int begin = t.Index0 >= 0 ? t.Index0 : t.Index1;
                    int end = i + 1 < tracks.Count ? (tracks[i + 1].Index0 >= 0 ? tracks[i + 1].Index0 : tracks[i + 1].Index1) : sectors;
                    if (begin < 0 || t.Index1 < begin || t.Index1 >= end || end > sectors) throw new InvalidDataException("Invalid CUE track indexes: " + t.Number);
                    // Track one's INDEX 01 is LBA zero; its lead-in is not data-addressable.
                    if (t.Number == 1) begin = t.Index1;
                    t.First = cursor;
                    t.FileStart = checked(cursor + (t.Number == 1 ? 0 : t.Pregap));
                    t.Start = checked(t.FileStart + t.Index1 - begin);
                    t.Index0 = begin;
                    t.FileEnd = checked(t.FileStart + end - begin);
                    t.End = checked(t.FileEnd + t.Postgap);
                    cursor = t.End;
                }
            }
            cue.Sectors = cursor;
            return cue;
        }

        public Track TrackAt(int lba)
        {
            foreach (Track t in Tracks) if (lba < t.End) return t;
            return Tracks[^1];
        }

        private static int Frames(string text)
        {
            string[] v = text.Split(':');
            if (v.Length != 3 || !int.TryParse(v[0], out int m) || !int.TryParse(v[1], out int s) || !int.TryParse(v[2], out int f) || m < 0 || m > 999 || s is < 0 or >= 60 || f is < 0 or >= 75)
                throw new InvalidDataException("Invalid CUE MSF: " + text);
            return (m * 60 + s) * 75 + f;
        }
    }
}
