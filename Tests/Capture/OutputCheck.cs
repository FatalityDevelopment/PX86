using PX86;

internal sealed class OutputCheck : ICaptureSink
{
    internal Mp4Writer Movie = null!;
    internal CaptureSession? Live;
    internal int StreamFrames;
    internal int Audio, Video;

    public bool NeedsKey => Live?.NeedsKey == true;
    public void Publish(CaptureSession.Packet packet)
    {
        Live?.Push(packet);
        var (data, pts, video, key) = packet;
        if (video)
        {
            if (pts != Video * 800 || key != (Video % 120 == 0) || data.Length <= 4 ||
                (data[4] & 31) != (key ? 5 : 1)) throw new InvalidDataException("Bad AVC slice, keyframe or timestamp");
            Movie.Video(data, pts, key);
            Video++;
            if (Video == StreamFrames && Live != null) _ = Live.FinishAt(Video * 800);
        }
        else
        {
            if (pts != Audio * 1024 || data.Length is <= 6 or > 1536)
                throw new InvalidDataException("Bad AAC unit or timestamp");
            Movie.Audio(data, pts);
            Audio++;
        }
    }
}
