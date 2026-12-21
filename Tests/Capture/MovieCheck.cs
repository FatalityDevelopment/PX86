using System.Buffers.Binary;

internal static class MovieCheck
{
    internal static void Verify(string path, int frames, int units)
    {
        using var file = File.OpenRead(path);
        static void Require(bool ok)
        {
            if (!ok) throw new InvalidDataException("Invalid MP4 structure or timestamps");
        }
        byte[] Box(string name)
        {
            Span<byte> head = stackalloc byte[8];
            file.ReadExactly(head);
            Require(System.Text.Encoding.ASCII.GetString(head[4..]) == name);
            int size = BinaryPrimitives.ReadInt32BigEndian(head);
            Require(size >= 8 && size - 8 <= file.Length - file.Position);
            var body = new byte[size - 8];
            file.ReadExactly(body);
            return body;
        }

        Box("ftyp");
        var movie = Box("moov").AsSpan();
        Require(movie.IndexOf("avcC"u8) > 0 && movie.IndexOf("esds"u8) > 0);
        Require(movie.IndexOf(new byte[] { 5, 2, 0x11, 0x90 }) > 0);
        var tones = new AudioCheck();
        int video = 0, audio = 0;
        while (file.Position < file.Length)
        {
            var fragment = Box("moof").AsSpan();
            int tfhd = fragment.IndexOf("tfhd"u8), tfdt = fragment.IndexOf("tfdt"u8), trun = fragment.IndexOf("trun"u8);
            Require(tfhd > 0 && tfdt > tfhd && trun > tfdt);
            int track = BinaryPrimitives.ReadInt32BigEndian(fragment[(tfhd + 8)..]);
            long time = BinaryPrimitives.ReadInt64BigEndian(fragment[(tfdt + 8)..]);
            var run = fragment[(trun + 4)..];
            Require(BinaryPrimitives.ReadInt32BigEndian(run) == 0x701 && BinaryPrimitives.ReadInt32BigEndian(run[4..]) == 1);
            Require(BinaryPrimitives.ReadInt32BigEndian(run[8..]) == fragment.Length + 16);
            int duration = BinaryPrimitives.ReadInt32BigEndian(run[12..]);
            var sample = Box("mdat").AsSpan();
            Require(BinaryPrimitives.ReadInt32BigEndian(run[16..]) == sample.Length);
            if (track == 1)
            {
                Require(time == video * 800 && duration == 800);
                while (!sample.IsEmpty)
                {
                    int n = BinaryPrimitives.ReadInt32BigEndian(sample);
                    Require(n > 0 && n <= sample.Length - 4);
                    sample = sample[(4 + n)..];
                }
                video++;
            }
            else
            {
                Require(track == 2 && time == audio * 1024 && duration == 1024);
                Require(sample.Length is > 6 and <= 1536 && sample[0] == 0x21);
                if (audio < 4) tones.Verify(sample.ToArray(), audio);
                audio++;
            }
        }
        Require(video == frames && audio == units);
        Console.WriteLine("Verified MP4 fragments, track timestamps and sample lengths. Reconstructed both stereo tones.");
    }
}
