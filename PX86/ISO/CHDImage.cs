using CHDSharp;
using CHDSharp.Models;

namespace PX86
{
    // A CHD is a sector source, not an ISO stream. Alignment frames in the
    // compressed image are not part of the guest disc address space.
    public sealed class CHDImage : IDisposable
    {
        public sealed record Track(int Number, int First, int Start, int FileStart, int FileEnd, int End,
            ulong Frame, int DataSize, ChdTrackType Type, ChdTrackType PregapType)
        {
            public bool Audio => Type == ChdTrackType.Audio;
            public bool Mode1 => Type is ChdTrackType.Mode1 or ChdTrackType.Mode1Raw;
            public bool RawCompatible => Type is not (ChdTrackType.Mode2Form1 or ChdTrackType.Mode2Form2) &&
                (Start == FileStart || PregapType is not (ChdTrackType.Mode2Form1 or ChdTrackType.Mode2Form2));
        }

        private ChdFile? file;
        private readonly byte[] frame = new byte[2448];
        public readonly List<Track> Tracks = new();
        public bool GDROM { get; private set; }
        public int Sectors { get; private set; }
        public string Error { get; private set; } = string.Empty;

        public int Open(string path, bool allowGdi)
        {
            Dispose();
            ChdError result = ChdFile.Open(path, out ChdFile? image);
            if (result != ChdError.Chderrnone || image == null)
            {
                Error = "CHD open failed: " + result;
                return -2;
            }
            file = image;
            if (image.UnitBytes != 2448 || image.Tracks == null || image.Tracks.Count is < 1 or > 99 ||
                (!image.IsCd && !image.IsGdRom) || (image.IsGdRom && !allowGdi))
            {
                Dispose();
                Error = "Expected a CD-ROM CHD or supported GD-ROM CHD.";
                return -2;
            }
            GDROM = image.IsGdRom;
            long cursor = 0;
            foreach (var t in image.Tracks)
            {
                if (t.TrackNumber != Tracks.Count + 1 || t.Frames <= 0 || t.PreGap < 0 || t.PostGap < 0 ||
                    t.PadFrames < 0 || t.PadFrames >= t.Frames || t.DataSize is < 2048 or > 2352 ||
                    t.StartFrame > image.TotalBytes / 2448 || (ulong)t.Frames > image.TotalBytes / 2448 - t.StartFrame)
                {
                    Dispose();
                    Error = "Invalid CHD track layout.";
                    return -2;
                }
                bool first = t.TrackNumber == 1;
                // In CD metadata a nonzero pregap data size denotes stored INDEX 00.
                // GD-ROM metadata includes density padding in Frames; it is not extra alignment.
                int stored = !GDROM && t.PreGapDataSize != 0 ? t.PreGap : 0;
                int virtualGap = !GDROM && !first && stored == 0 ? t.PreGap : 0;
                int skip = first ? stored : 0;
                long fileStart = cursor + virtualGap;
                long start = fileStart + (first ? 0 : stored);
                long fileEnd = fileStart + t.Frames - skip - (GDROM ? t.PadFrames : 0);
                long end = fileStart + t.Frames - skip + (GDROM ? 0 : t.PostGap);
                if (start >= fileEnd || end > int.MaxValue)
                {
                    Dispose();
                    Error = "Invalid CHD track bounds.";
                    return -2;
                }
                Tracks.Add(new Track(t.TrackNumber, (int)cursor, (int)start, (int)fileStart, (int)fileEnd, (int)end,
                    t.StartFrame + (ulong)skip, t.DataSize, t.TrackType, t.PreGapType));
                cursor = end;
            }
            Sectors = (int)cursor;
            image.ConfigureCache(8);
            Error = string.Empty;
            return 0;
        }

        public Track? TrackAt(int lba)
        {
            if (lba < 0 || lba >= Sectors) return null;
            foreach (Track track in Tracks)
                if (lba < track.End) return track;
            return null;
        }

        public bool IsAudio(int lba)
        {
            Track? track = TrackAt(lba);
            if (track == null) return false;
            return (lba >= track.FileStart && lba < track.Start ? track.PregapType : track.Type) == ChdTrackType.Audio;
        }

        private int ReadFrame(Track track, int lba)
        {
            Array.Clear(frame);
            if (lba < track.FileStart || lba >= track.FileEnd) return 0;
            ulong offset = (track.Frame + (ulong)(lba - track.FileStart)) * 2448;
            ChdError result = file!.Read(offset, frame, 0, frame.Length);
            if (result == ChdError.Chderrnone) return 0;
            Error = $"CHD sector {lba}: {result}";
            return -2;
        }

        public int ReadSector(int lba, Span<byte> destination)
        {
            Track? track = TrackAt(lba);
            if (track == null || destination.Length < 2048 || lba < track.FileStart || lba >= track.FileEnd)
            {
                Error = "CHD data sector unavailable: " + lba;
                return -2;
            }
            ChdTrackType type = lba < track.Start ? track.PregapType : track.Type;
            int result = ReadFrame(track, lba);
            if (result < 0) return result;
            int offset = type switch
            {
                ChdTrackType.Mode1 or ChdTrackType.Mode2Form1 => 0,
                ChdTrackType.Mode1Raw => 16,
                ChdTrackType.Mode2 or ChdTrackType.Mode2FormMix when (frame[2] & 0x20) == 0 => 8,
                ChdTrackType.Mode2Raw when (frame[18] & 0x20) == 0 => 24,
                _ => -1
            };
            if (offset < 0)
            {
                Error = "CHD sector does not contain 2048-byte data: " + lba;
                return -2;
            }
            frame.AsSpan(offset, 2048).CopyTo(destination);
            return 0;
        }

        // Raw CD sector interface, including XA data and CDDA in the existing
        // controller's little-endian PCM representation. No temporary BIN files.
        public int ReadRawSector(int lba, Span<byte> destination)
        {
            Track? track = TrackAt(lba);
            if (track == null || destination.Length < 2352)
            {
                Error = "CHD raw sector unavailable: " + lba;
                return -2;
            }
            int result = ReadFrame(track, lba);
            if (result < 0) return result;
            ChdTrackType type = lba < track.Start && lba >= track.FileStart ? track.PregapType : track.Type;
            destination = destination[..2352];
            destination.Clear();
            if (type == ChdTrackType.Audio)
            {
                frame.AsSpan(0, 2352).CopyTo(destination);
                if (!file!.IsLittleEndianAudio)
                    for (int i = 0; i < 2352; i += 2)
                    {
                        byte high = destination[i];
                        destination[i] = destination[i + 1];
                        destination[i + 1] = high;
                    }
                return 0;
            }
            bool gap = lba < track.FileStart || lba >= track.FileEnd;
            if (!gap && (type is ChdTrackType.Mode1Raw or ChdTrackType.Mode2Raw))
            {
                frame.AsSpan(0, 2352).CopyTo(destination);
                return 0;
            }
            if (!gap && (type is ChdTrackType.Mode2Form1 or ChdTrackType.Mode2Form2))
            {
                Error = "Cooked MODE2 form sectors lack the original XA subheader.";
                return -2;
            }
            bool mode1 = type is ChdTrackType.Mode1 or ChdTrackType.Mode1Raw;
            destination.Slice(1, 10).Fill(0xFF);
            int msf = lba + 150;
            destination[12] = Bcd(msf / 4500);
            destination[13] = Bcd(msf / 75 % 60);
            destination[14] = Bcd(msf % 75);
            destination[15] = mode1 ? (byte)1 : (byte)2;
            if (!gap)
            {
                if (mode1) frame.AsSpan(0, 2048).CopyTo(destination[16..]);
                else frame.AsSpan(0, 2336).CopyTo(destination[16..]);
            }
            if (mode1) CompleteMode1(destination);
            return 0;
        }

        private static byte Bcd(int value) => (byte)((value / 10 << 4) | value % 10);

        internal static void CompleteMode1(Span<byte> sector)
        {
            uint edc = 0;
            for (int i = 0; i < 2064; i++)
            {
                edc ^= sector[i];
                for (int bit = 0; bit < 8; bit++)
                    edc = (edc >> 1) ^ ((edc & 1) != 0 ? 0xD8018001u : 0);
            }
            for (int i = 0; i < 4; i++) sector[2064 + i] = (byte)(edc >> (8 * i));
            Ecc(sector[12..], 86, 24, 2, 86, sector[2076..]);
            Ecc(sector[12..], 52, 43, 86, 88, sector[2248..]);
        }

        private static int Multiply2(int value) => ((value << 1) ^ ((value & 0x80) != 0 ? 0x11D : 0)) & 255;

        private static readonly byte[] EccInverse = BuildEccInverse();

        private static byte[] BuildEccInverse()
        {
            byte[] table = new byte[256];
            for (int i = 0; i < table.Length; i++) table[i ^ Multiply2(i)] = (byte)i;
            return table;
        }

        private static void Ecc(ReadOnlySpan<byte> source, int majorCount, int minorCount, int majorMult, int minorInc, Span<byte> parity)
        {
            int size = majorCount * minorCount;
            for (int major = 0; major < majorCount; major++)
            {
                int index = (major >> 1) * majorMult + (major & 1);
                int a = 0, b = 0;
                for (int minor = 0; minor < minorCount; minor++)
                {
                    int value = source[index];
                    index += minorInc;
                    if (index >= size) index -= size;
                    a = Multiply2(a ^ value);
                    b ^= value;
                }
                int v = Multiply2(a) ^ b;
                int p = EccInverse[v];
                parity[major] = (byte)p;
                parity[major + majorCount] = (byte)(p ^ b);
            }
        }

        public void Dispose()
        {
            file?.Dispose();
            file = null;
            Tracks.Clear();
            Sectors = 0;
            GDROM = false;
        }
    }
}
