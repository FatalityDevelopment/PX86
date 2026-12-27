using System.Buffers.Binary;
using System.Text;

namespace PX86;

// A common 48 kHz timebase for both tracks. Video is encoded in display
// order so decode and presentation times are identical.
internal interface ICaptureOutput : IDisposable
{
    void Video(byte[] sample, long time, bool key);
    void Audio(byte[] sample, long time);
}

internal static class Avc
{
    // Vulkan Video returns Annex B NAL units. Both MP4 and FLV use big-endian
    // length prefixes and a separate AVCDecoderConfigurationRecord.
    internal static byte[] Pack(ReadOnlySpan<byte> annex, bool configuration = false)
    {
        using var data = new MemoryStream(annex.Length + 24);
        int start = -1, zeros = 0;
        bool sps = false, pps = false;
        Span<byte> length = stackalloc byte[4];
        for (int i = 0; i <= annex.Length; i++)
        {
            if (i < annex.Length && annex[i] == 0) { zeros++; continue; }
            if (i == annex.Length || (annex[i] == 1 && zeros >= 2))
            {
                if (start >= 0 && i - zeros > start)
                {
                    var unit = annex[start..(i - zeros)];
                    int type = unit[0] & 31;
                    if (configuration && type is 7 or 8)
                    {
                        if (type == 7)
                        {
                            if (unit.Length < 4) throw new InvalidDataException("Short SPS.");
                            data.Write([1, unit[1], unit[2], unit[3], 255, 225]);
                            sps = true;
                        }
                        else { data.WriteByte(1); pps = true; }
                        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)unit.Length));
                        data.Write(length[..2]);
                        data.Write(unit);
                    }
                    else if (!configuration && type is not (7 or 8 or 9))
                    {
                        BinaryPrimitives.WriteInt32BigEndian(length, unit.Length);
                        data.Write(length);
                        data.Write(unit);
                    }
                }
                start = i + 1;
            }
            zeros = 0;
        }
        if (data.Length == 0 || (configuration && !(sps && pps))) throw new InvalidDataException("Missing AVC data.");
        return data.ToArray();
    }
}

internal sealed class Mp4Writer : ICaptureOutput
{
    private readonly FileStream file;
    private readonly MemoryStream box = new(4096);
    private readonly int width, height, duration;
    private readonly byte[] config;
    private readonly bool audio;
    private uint sequence;
    private byte[]? pending;
    private long lastVideo, soundEnd, lengthAt;
    private bool lastKey;

    internal Mp4Writer(string path, int width, int height, int fps, byte[] config, bool audio = true)
    {
        this.width = width;
        this.height = height;
        this.config = config;
        this.audio = audio;
        duration = 48000 / fps;
        file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
        try { Header(); }
        catch { file.Dispose(); throw; }
    }

    private void U32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        box.Write(b);
    }
    private void U16(int v) { box.WriteByte((byte)(v >> 8)); box.WriteByte((byte)v); }
    private void Zero(int n) { for (int i = 0; i < n; i++) box.WriteByte(0); }
    private void Type(string fourcc)
    {
        foreach (char c in fourcc) box.WriteByte((byte)c);
    }
    private long Begin(string type)
    {
        long pos = box.Position;
        U32(0); Type(type);
        return pos;
    }
    private void Patch(long pos, uint value)
    {
        long end = box.Position;
        box.Position = pos; U32(value); box.Position = end;
    }
    private void End(long pos) => Patch(pos, (uint)(box.Position - pos));
    private void Matrix()
    {
        U32(65536); Zero(12); U32(65536); Zero(12); U32(0x40000000);
    }
    private void Flush()
    {
        file.Write(box.GetBuffer(), 0, (int)box.Position);
        box.Position = 0;
    }

    private void Header()
    {
        long ftyp = Begin("ftyp");
        Type("iso6"); U32(1); Type("iso6"); Type("isom"); Type("avc1"); Type("mp41"); End(ftyp);
        long moov = Begin("moov");
        long mvhd = Begin("mvhd");
        Zero(12); U32(48000); U32(0); U32(65536); U16(256); Zero(10); Matrix(); Zero(24); U32(3); End(mvhd);
        Track(false);
        if (audio) Track(true);
        long mvex = Begin("mvex");
        long mehd = Begin("mehd"); U32(1u << 24); lengthAt = box.Position; Zero(8); End(mehd);
        for (uint id = 1; id <= (audio ? 2 : 1); id++)
        {
            long trex = Begin("trex");
            U32(0); U32(id); U32(1); Zero(12); End(trex);
        }
        End(mvex); End(moov); Flush();
    }

    private void Track(bool sound)
    {
        long track = Begin("trak");
        long tkhd = Begin("tkhd");
        U32(7); Zero(8); U32(sound ? 2u : 1u); Zero(20); U16(sound ? 256 : 0); U16(0); Matrix();
        U32(sound ? 0 : (uint)width << 16); U32(sound ? 0 : (uint)height << 16); End(tkhd);
        long mdia = Begin("mdia");
        long mdhd = Begin("mdhd");
        Zero(12); U32(48000); U32(0); U16(0x55c4); U16(0); End(mdhd);
        long hdlr = Begin("hdlr");
        Zero(8); Type(sound ? "soun" : "vide"); Zero(12); Type("PX86"); Zero(1); End(hdlr);
        long minf = Begin("minf");
        long media = Begin(sound ? "smhd" : "vmhd");
        U32(sound ? 0u : 1u); Zero(sound ? 4 : 8); End(media);
        long dinf = Begin("dinf"), dref = Begin("dref");
        U32(0); U32(1);
        long url = Begin("url "); U32(1); End(url); End(dref); End(dinf);
        long stbl = Begin("stbl"), stsd = Begin("stsd");
        U32(0); U32(1);
        long entry = Begin(sound ? "mp4a" : "avc1");
        Zero(6); U16(1);
        if (sound)
        {
            Zero(8); U16(2); U16(16); U32(0); U32(48000u << 16);
            long esds = Begin("esds");
            U32(0);
            box.Write([3, 25, 0, 2, 0, 4, 17, 0x40, 0x15, 0, 0x18, 0]);
            U32(512000); U32(160000);
            box.Write([5, 2, 0x11, 0x90, 6, 1, 2]);
            End(esds);
        }
        else
        {
            Zero(16); U16(width); U16(height); U32(0x480000); U32(0x480000); U32(0);
            U16(1); Zero(32); U16(24); U16(65535);
            long avcc = Begin("avcC"); box.Write(config); End(avcc);
            long colr = Begin("colr"); Type("nclx"); U16(1); U16(1); U16(1); Zero(1); End(colr);
        }
        End(entry); End(stsd);
        foreach (string type in new[] { "stts", "stsc", "stsz", "stco" })
        {
            long table = Begin(type); Zero(type == "stsz" ? 12 : 8); End(table);
        }
        End(stbl); End(minf); End(mdia); End(track);
    }

    private void Fragment(uint id, byte[] data, long time, uint length, bool key)
    {
        long moof = Begin("moof");
        long mfhd = Begin("mfhd"); U32(0); U32(++sequence); End(mfhd);
        long traf = Begin("traf");
        long tfhd = Begin("tfhd"); U32(0x020000); U32(id); End(tfhd);
        long tfdt = Begin("tfdt"); U32(1u << 24); U32((uint)(time >> 32)); U32((uint)time); End(tfdt);
        long trun = Begin("trun"); U32(0x701); U32(1);
        long offset = box.Position;
        U32(0); U32(length); U32((uint)data.Length); U32(key ? 0x02000000u : 0x01010000u);
        End(trun); End(traf); End(moof);
        Patch(offset, (uint)box.Position + 8);
        // Windows ends the file at a header that lies across a 512 KB mark: fill up to the mark instead.
        int header = (int)box.Position + 8;
        long end = file.Position + header + data.Length;
        int fill = (int)(-end & 0x7FFFF);
        if (fill >= header) fill = 0;
        U32((uint)(data.Length + fill) + 8); Type("mdat");
        Flush();
        file.Write(data);
        for (; fill > 0; fill--) file.WriteByte(0);
        if (id == 1 && key) file.Flush();
    }

    public void Video(byte[] sample, long time, bool key)
    {
        if (pending != null) Fragment(1, pending, lastVideo, checked((uint)(time - lastVideo)), lastKey);
        pending = sample;
        lastKey = key;
        lastVideo = time;
    }
    public void Audio(byte[] sample, long time)
    {
        Fragment(2, sample, time, 1024, true);
        soundEnd = time + 1024;
    }
    public void Dispose()
    {
        // The last picture stays until the sound ends.
        try
        {
            if (pending == null) return;
            long last = Math.Max(duration, soundEnd - lastVideo);
            Fragment(1, pending, lastVideo, (uint)last, lastKey);
            Span<byte> length = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(length, lastVideo + last);
            file.Position = lengthAt;
            file.Write(length);
        }
        finally { file.Dispose(); box.Dispose(); }
    }
}
