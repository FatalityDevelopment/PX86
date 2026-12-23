namespace PX86;

// The final stereo mix for readers outside the audio output (the CDP game view, Media.Audio):
// interleaved signed 16-bit frames, left in the low half. Written from the output's read
// callback, the same place the gameplay recorder takes it; costs one check with no reader.
public static class AudioTap
{
    private const int Capacity = 1 << 16;
    private static readonly int[] ring = new int[Capacity];
    private static long head;          // frames written in total
    private static int lastWrite;      // the audio ring position copied up to
    private static bool haveLast;
    private static volatile int readers;
    public static int SampleRate { get; private set; }
    public static bool Reading => readers != 0;
    public static long Head => Volatile.Read(ref head);

    public static void AddReader() { if (Interlocked.Increment(ref readers) == 1) haveLast = false; }
    public static void RemoveReader() => Interlocked.Decrement(ref readers);

    // Audio output thread: frames read..write of the console's ring, each copied once.
    internal static void Write(int[] samples, int read, int write, int rate)
    {
        SampleRate = rate;
        int from = haveLast && unchecked(write - lastWrite) >= 0 && unchecked(lastWrite - read) >= 0 ? lastWrite : read;
        long cursor = head;
        for (int i = from; i != write; i = unchecked(i + 1))
            ring[cursor++ & (Capacity - 1)] = samples[i & (samples.Length - 1)];
        lastWrite = write;
        haveLast = true;
        Volatile.Write(ref head, cursor);
    }

    // Frames [from, Head) still in the ring, as PCM bytes; `from` advances past what was taken.
    public static byte[] Read(ref long from)
    {
        long end = Head;
        if (end - from > Capacity) from = end - Capacity;
        int count = (int)Math.Max(0, end - from);
        var pcm = new byte[count * 4];
        for (int i = 0; i < count; i++)
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 4), ring[(from + i) & (Capacity - 1)]);
        from = end;
        return pcm;
    }
}
