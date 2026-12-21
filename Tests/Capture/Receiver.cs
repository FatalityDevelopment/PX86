using PX86;
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;

// Local RTMP peer for protocol tests. Validate chunks, FLV headers, timestamps
// and payload sizes without an account or an external publishing endpoint.
internal sealed class Receiver : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly Task reader;
    private int audio, video;
    internal readonly StreamDestination Destination;
    internal Receiver()
    {
        listener.Start();
        Destination = StreamDestination.Create($"rtmp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/live", "private-test")!;
        reader = Task.Run(Read);
    }
    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Unexpected RTMP data.");
    }
    private void Read()
    {
        using var client = listener.AcceptTcpClient();
        client.NoDelay = true;
        using var stream = client.GetStream();
        byte[] hs = new byte[3073];
        stream.ReadExactly(hs.AsSpan(0, 1537));
        Check(hs[0] == 3);
        hs.AsSpan(1, 1536).CopyTo(hs.AsSpan(1537));
        stream.Write(hs);
        stream.ReadExactly(hs.AsSpan(0, 1536));
        int size = 128;
        bool asc = false, avcc = false;
        byte[] header = new byte[12];
        while (true)
        {
            int first = stream.ReadByte();
            if (first < 0) return;
            Check(first < 64);
            stream.ReadExactly(header.AsSpan(1));
            int time = header[1] << 16 | header[2] << 8 | header[3];
            int length = header[4] << 16 | header[5] << 8 | header[6];
            var data = new byte[length];
            for (int i = 0; i < length; i += size)
            {
                if (i > 0) Check(stream.ReadByte() == (first | 192));
                stream.ReadExactly(data.AsSpan(i, Math.Min(length - i, size)));
            }
            switch (header[7])
            {
                case 1: size = BinaryPrimitives.ReadInt32BigEndian(data); break;
                case 20:
                    byte[] response;
                    if (data.AsSpan().IndexOf("connect"u8) >= 0)
                        response = [2,0,7, .. "_result"u8, 0,63,240,0,0,0,0,0,0,5,5];
                    else if (data.AsSpan().IndexOf("createStream"u8) >= 0)
                        response = [2,0,7, .. "_result"u8, 0,64,0,0,0,0,0,0,0,5,0,63,240,0,0,0,0,0,0];
                    else
                    {
                        Check(data.AsSpan().IndexOf("private-test"u8) >= 0);
                        response = [2,0,8, .. "onStatus"u8, 0,0,0,0,0,0,0,0,0,5,3,0,4, .. "code"u8,2,0,23, .. "NetStream.Publish.Start"u8,0,0,9];
                    }
                    stream.Write([3,0,0,0,0,0,(byte)response.Length,20,0,0,0,0]);
                    stream.Write(response);
                    break;
                case 9:
                    if (data[1] == 0) { Check(data[5] == 1); avcc = true; break; }
                    Check(avcc && data.Length > 9 && time == video * 1000 / 60);
                    Interlocked.Increment(ref video);
                    break;
                case 8:
                    if (data[1] == 0) { Check(data.AsSpan().SequenceEqual(new byte[]{0xaf,0,0x11,0x90})); asc = true; break; }
                    Check(asc && data.Length > 3 && time == audio * 1024 / 48);
                    Interlocked.Increment(ref audio);
                    break;
                default: throw new InvalidDataException();
            }
        }
    }
    internal void Verify(int frames, int units)
    {
        SpinWait.SpinUntil(() => reader.IsCompleted || (Volatile.Read(ref video) == frames && Volatile.Read(ref audio) == units), 5000);
        if (reader.IsFaulted) reader.GetAwaiter().GetResult();
        Check(video == frames && audio == units);
    }
    public void Dispose()
    {
        listener.Stop();
        reader.Wait(TimeSpan.FromSeconds(5));
    }
}
