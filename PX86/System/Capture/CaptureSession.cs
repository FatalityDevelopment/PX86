using System.Threading.Channels;

namespace PX86;

// A slow network must never stall recording. Only compressed access units
// cross to an output worker. Stop a congested output before losing references.
internal sealed class CaptureSession(string console, StreamDestination? destination, Action signal)
{
    internal readonly record struct Packet(byte[] Data, long Time, bool Video, bool Key, byte[]? Header = null);
    private readonly Channel<Packet> packets = Channel.CreateBounded<Packet>(new BoundedChannelOptions(256)
        { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource cancel = new();
    private volatile bool ready, started, stopped;
    private long cutoff = long.MaxValue;
    // The pipeline this output shows, and the one it changes to at that one's next keyframe.
    // Each pipeline keeps its own clock; the shift continues this output's.
    private readonly object feeding = new();
    private volatile CapturePipeline? feed, next;
    private long shift, floor, last = -1, lastWall;
    private byte[]? header;
    internal Task Completion = Task.CompletedTask;
    internal bool NeedsKey(CapturePipeline pipeline) => ready && !stopped && next == pipeline;
    internal bool Uses(CapturePipeline pipeline) => feed == pipeline || next == pipeline;
    internal void Follow(CapturePipeline pipeline)
    {
        lock (feeding) next = pipeline == feed ? null : pipeline;
    }
    internal bool Open => !stopped && Volatile.Read(ref cutoff) == long.MaxValue;
    internal string Status(string name) => name + (!Open ? " stopping  " : started ? "  " : " starting  ");

    // When the other output continues, let the overlapping audio windows
    // catch up to this output's last video frame before closing its queue.
    internal async Task FinishAt(long time)
    {
        if (!Open) return;
        if (!started) { Stop(); return; }
        Volatile.Write(ref cutoff, time);
        await Task.Delay(500).ConfigureAwait(false);
        Stop(); // A paused renderer may never deliver another packet.
    }

    internal void Stop()
    {
        if (stopped) return;
        stopped = true;
        packets.Writer.TryComplete();
        if (destination != null) cancel.CancelAfter(1500);
    }

    internal void Push(Packet packet, CapturePipeline from)
    {
        if (!ready || stopped) return;
        lock (feeding)
        {
            if (from == next)
            {
                if (!packet.Video || !packet.Key) return;
                floor = last < 0 ? 0 : last + Math.Max(48000 / from.Fps, CapturePipeline.WallClock - lastWall);
                shift = floor - packet.Time;
                feed = from;
                next = null;
                byte[] config = from.Configuration.Task.Result!;
                if (!config.AsSpan().SequenceEqual(header)) packet = packet with { Header = header = config };
            }
            else if (from != feed) return;
            long time = packet.Time + shift;
            if (time < floor) return;
            long end = Volatile.Read(ref cutoff);
            if (packet.Time >= end)
            {
                if (!packet.Video) Stop();
                return;
            }
            if (packet.Video)
            {
                last = time;
                lastWall = CapturePipeline.WallClock;
            }
            if (packets.Writer.TryWrite(packet with { Time = time }))
            {
                if (!packet.Video && packet.Time + AacEncoder.Hop >= end) Stop();
                return;
            }
        }
        packets.Writer.TryComplete(new IOException("Capture output could not keep up."));
        Stop();
    }

    private string RecordingPath()
    {
        string? folder = Settings.GetString("gameplay_recording_folder");
        string path = Path.GetFullPath(string.IsNullOrWhiteSpace(folder) ? "Recordings" : folder, AppContext.BaseDirectory);
        Directory.CreateDirectory(path);
        return Path.Combine(path, $"{console}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.mp4");
    }

    internal void Run(CapturePipeline pipeline)
    {
        byte[]? config = pipeline.Configuration.Task.GetAwaiter().GetResult();
        if (config == null || stopped || pipeline.Stopping) return;
        string? path = destination == null ? RecordingPath() : null;
        try
        {
            // Don't create an empty movie if stopped before the first keyframe.
            using var live = destination == null ? null : new RtmpClient(destination, config, cancel.Token);
            header = config;
            ready = true;
            if (!packets.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) return;
            using var movie = destination == null
                ? new Mp4Writer(path!, pipeline.Width, pipeline.Height, pipeline.Fps, config) : null;
            ICaptureOutput output = (ICaptureOutput?)live ?? movie!;
            while (packets.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (packets.Reader.TryRead(out var packet))
                {
                    if (packet.Header != null) live?.Configure(packet.Header, packet.Time);
                    if (packet.Video) output.Video(packet.Data, packet.Time, packet.Key);
                    else output.Audio(packet.Data, packet.Time);
                    if (!started)
                    {
                        started = true;
                        signal();
                        if (path != null) ConsoleOutput.PrintLine(ConsoleColor.Green, "Recording started: " + path);
                    }
                }
            }
        }
        catch (Exception) when (destination != null && cancel.IsCancellationRequested) { }
        finally
        {
            stopped = true;
        }
        if (path != null && started) ConsoleOutput.PrintLine(ConsoleColor.Green, "Recording saved: " + path);
    }
}

internal interface ICaptureSink
{
    bool NeedsKey(CapturePipeline from);
    // Whether an output shows this pipeline or is about to.
    bool Shows(CapturePipeline from);
    void Publish(CaptureSession.Packet packet, CapturePipeline from);
}

// The mixer produces packed guest samples. The capture worker owns all
// resampling, transform coding and packet distribution. A pipeline with a screen draws its
// own picture, only while an output shows it.
internal sealed class CapturePipeline(ICaptureSink recorder, VulkanCapture? source, int height, int fps, ulong bitrate, StreamScreen? screen = null, bool game = false)
{
    internal readonly int Width = height * 16 / 9, Height = height, Fps = fps;
    internal readonly TaskCompletionSource<byte[]?> Configuration = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion = Task.CompletedTask;
    internal volatile VideoEncoder? Encoder;
    private const int StillTime = 48000 / 4;
    private readonly PcmRing pcm = new();
    private long next;
    private volatile bool stopping;
    internal bool Stopping => stopping;
    internal bool NeedsKey => recorder.NeedsKey(this);
    // Real time in audio samples: the clock of everything that is not a game.
    internal static long WallClock => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (48000.0 / System.Diagnostics.Stopwatch.Frequency));
    internal void Stop() => stopping = true;
    internal bool Due(long pts)
    {
        if (stopping || pts < next) return false;
        long period = 48000 / Fps;
        next = Math.Max(next + period, pts + period / 2);
        return true;
    }

    internal void Audio(int[] samples, int read, int written, int rate, long epoch, float gain) =>
        pcm.Write(samples, read, written, rate, epoch, gain);

    internal void Run()
    {
        try
        {
            source ??= screen!.Open(Width, Height);
            var aac = new AacEncoder();
            float[] block = new float[AacEncoder.Hop * 2];
            Encoder = source.Attach(this, (uint)Width, (uint)Height, (uint)Fps, bitrate);
            Configuration.TrySetResult(Avc.Pack(Encoder.Headers, true));
            long audio = -1, end = -1, pictureEnd = -1;
            bool primed = false;
            long deadline = 0;
            while (true)
            {
                if (stopping && deadline == 0)
                {
                    source.AwaitPresenter();
                    deadline = Environment.TickCount64 + 1500;
                    if (Still(out long stopped)) end = stopped;
                }
                if (deadline != 0 && (!Encoder.Busy || Environment.TickCount64 >= deadline)) break;
                if (screen != null)
                {
                    if (recorder.Shows(this))
                    {
                        if (!stopping && WallClock >= next) screen.Draw();
                    }
                    else if (audio >= 0 && !Encoder.Busy)
                    {
                        // Shown again later: sound starts over there.
                        audio = -1;
                        primed = false;
                        aac = new AacEncoder();
                    }
                }
                if (!Encoder.Read(out byte[] data, out long time, out bool key))
                {
                    if (!stopping && Still(out long now))
                    {
                        end = now;
                        EncodeAudioTo(now);
                    }
                    Thread.SpinWait(64);
                    continue;
                }
                if (audio < 0) audio = time;
                recorder.Publish(new(Avc.Pack(data), time, true, key), this);
                end = pictureEnd = time + 48000 / Fps;
                EncodeAudioTo(time);
            }
            while (audio >= 0 && audio < end) EncodeAudio();

            // The game runs on without a new picture: the last one stays, the sound goes on.
            bool Still(out long now)
            {
                now = GameConsole.Audio.CaptureTime;
                return game && audio >= 0 && !Encoder.Busy && now - pictureEnd >= StillTime;
            }

            // Allow for the playback callback and one overlapping AAC window.
            void EncodeAudioTo(long time)
            {
                while (audio + 2 * AacEncoder.Hop <= time - 2048) EncodeAudio();
            }

            void EncodeAudio()
            {
                // The first MDCT window starts with a silent hop. Discard its
                // output so the first decoded hop shares the video's origin.
                if (!primed)
                {
                    pcm.Read(block, audio);
                    aac.Encode(block);
                    primed = true;
                }
                if (audio + AacEncoder.Hop < end) pcm.Read(block, audio + AacEncoder.Hop);
                else Array.Clear(block);
                recorder.Publish(new(aac.Encode(block), audio, false, false), this);
                audio += AacEncoder.Hop;
            }
        }
        finally
        {
            stopping = true;
            Configuration.TrySetResult(null);
            if (source != null) lock (source)
            {
                if (Encoder != null)
                {
                    source.Release(Encoder);
                    Encoder = null;
                }
            }
            screen?.Dispose();
        }
    }
}

internal sealed class PcmRing
{
    private const int Count = 1 << 17, Mask = Count - 1;
    private readonly long[] timestamps = new long[Count];
    private readonly int[] stereo = new int[Count];
    private readonly float[] gains = new float[Count];
    private int head, tail;
    private long previous = -1;

    internal void Write(int[] samples, int read, int write, int rate, long epoch, float gain)
    {
        int cursor = head, free = Count - unchecked(cursor - Volatile.Read(ref tail));
        for (int i = read; i != write && free > 0; i = unchecked(i + 1))
        {
            long time = (epoch << 16) + (long)((ulong)unchecked((uint)i) * (48000UL << 16) / (uint)rate);
            if (time <= previous) continue;
            previous = time;
            int index = cursor++ & Mask;
            timestamps[index] = time;
            stereo[index] = samples[i & (samples.Length - 1)];
            gains[index] = gain;
            free--;
        }
        Volatile.Write(ref head, cursor);
    }

    internal void Read(Span<float> block, long start)
    {
        int cursor = tail, limit = Volatile.Read(ref head);
        block.Clear();
        for (int i = 0; i < block.Length; i += 2)
        {
            long time = (start + i / 2) << 16;
            while (unchecked(limit - cursor) > 1 && timestamps[(cursor + 1) & Mask] <= time) cursor++;
            int a = cursor & Mask, b = (cursor + 1) & Mask;
            if (cursor == limit || time < timestamps[a] || time - timestamps[a] > (6L << 16)) continue;
            if (unchecked(limit - cursor) == 1 || timestamps[b] - timestamps[a] > (6L << 16)) b = a;
            float f = a == b ? 0 : (float)(time - timestamps[a]) / (timestamps[b] - timestamps[a]);
            float x = (1 - f) * gains[a], y = f * gains[b];
            block[i] = (short)stereo[a] * x + (short)stereo[b] * y;
            block[i + 1] = (short)(stereo[a] >> 16) * x + (short)(stereo[b] >> 16) * y;
        }
        Volatile.Write(ref tail, cursor);
    }
}
