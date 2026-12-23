using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace PX86;

// One blocking connection per output worker. No socket operations run on
// the presenter, the mixer or the shared video encoder.
internal sealed class RtmpClient : ICaptureOutput
{
    private readonly TcpClient socket = new() { NoDelay = true, SendTimeout = 5000, ReceiveTimeout = 6000 };
    private readonly Stream wire;
    private readonly CancellationTokenRegistration registration;
    private readonly object sending = new();
    private readonly Dictionary<int, Chunk> channels = new();
    private readonly uint streamId;
    private int inbound = 128, outbound = 128;
    private uint received, acknowledged, window;
    private volatile bool closed;

    private sealed class Chunk
    {
        internal int Type, Size, Used;
        internal bool Extended;
        internal byte[] Bytes = [];
    }

    internal RtmpClient(StreamDestination destination, byte[] config, CancellationToken cancellation)
    {
        var url = new Uri(destination.Server);
        bool secure = url.Scheme == "rtmps";
        registration = cancellation.Register(socket.Dispose);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            socket.ConnectAsync(url.Host, url.Port > 0 ? url.Port : secure ? 443 : 1935, timeout.Token).AsTask().GetAwaiter().GetResult();
            wire = socket.GetStream();
            if (secure)
            {
                var tls = new SslStream(wire);
                wire = tls;
                tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = url.IdnHost }, timeout.Token).GetAwaiter().GetResult();
            }
            Handshake();
            Send(2, 1, 0, 0, [0, 0, 16, 0]);
            outbound = 4096;
            string app = url.AbsolutePath.Trim('/');
            var connect = new Amf();
            connect.String("connect"); connect.Number(1); connect.WriteByte(3);
            connect.Property("app", app); connect.Property("tcUrl", destination.Server);
            connect.Property("type", "nonprivate"); connect.Property("flashVer", "FMLE/3.0 (compatible; PX86)");
            connect.Write([0, 0, 9]);
            Send(3, 20, 0, 0, connect.ToArray());
            AwaitResult(1);
            Command("createStream", 2, 0);
            streamId = checked((uint)AwaitResult(2));
            if (streamId == 0) throw new InvalidDataException("Invalid RTMP stream ID.");
            Command("publish", 0, streamId, destination.Key, "live");
            AwaitResult(0);
            Send(6, 9, streamId, 0, [0x17, 0, 0, 0, 0], config);
            Send(4, 8, streamId, 0, [0xaf, 0, 0x11, 0x90]);
            socket.ReceiveTimeout = 0;
            _ = Task.Run(Watch);
        }
        catch
        {
            registration.Dispose();
            socket.Dispose();
            throw;
        }
    }

    private void Handshake()
    {
        var hello = new byte[1537];
        hello[0] = 3;
        Random.Shared.NextBytes(hello.AsSpan(9));
        wire.Write(hello);
        if (wire.ReadByte() != 3) throw new InvalidDataException("Unsupported RTMP version.");
        var response = new byte[1536];
        wire.ReadExactly(response);
        wire.Write(response);
        wire.ReadExactly(response);
    }

    private void Command(string name, int id, uint stream, params string[] args)
    {
        var command = new Amf();
        command.String(name); command.Number(id); command.WriteByte(5);
        foreach (string arg in args) command.String(arg);
        Send(3, 20, stream, 0, command.ToArray());
    }

    private sealed class Amf : MemoryStream
    {
        private void Text(string value)
        {
            byte[] b = Encoding.UTF8.GetBytes(value);
            WriteByte((byte)(b.Length >> 8)); WriteByte((byte)b.Length); Write(b);
        }
        internal void Property(string name, string value) { Text(name); String(value); }
        internal void String(string value) { WriteByte(2); Text(value); }
        internal void Number(double value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(b, value);
            WriteByte(0); Write(b);
        }
    }

    private double AwaitResult(int transaction)
    {
        for (int i = 0; i < 128; i++)
        {
            var message = Receive();
            if (message.Type is not (20 or 17)) continue;
            var data = message.Bytes.AsSpan(message.Type == 17 ? 1 : 0);
            if (data.Length < 3 || data[0] != 2) continue;
            int n = BinaryPrimitives.ReadUInt16BigEndian(data[1..]);
            var name = data.Slice(3, n);
            var args = data[(n + 3)..];
            if (name.SequenceEqual("_error"u8)) throw new IOException("RTMP command rejected.");
            if (transaction == 0 && name.SequenceEqual("onStatus"u8))
            {
                if (args.IndexOf("NetStream.Publish.Start"u8) >= 0) return 0;
                throw new IOException("RTMP publish rejected.");
            }
            if (!name.SequenceEqual("_result"u8) || args.Length < 9 || args[0] != 0 ||
                BinaryPrimitives.ReadDoubleBigEndian(args[1..]) != transaction) continue;
            if (transaction == 1) return 0;
            if (args.Length < 19 || args[9] is not (5 or 6) || args[10] != 0) throw new InvalidDataException();
            return BinaryPrimitives.ReadDoubleBigEndian(args[11..]);
        }
        throw new IOException("No RTMP acknowledgement.");
    }

    private void Watch()
    {
        try
        {
            while (!closed)
            {
                var response = Receive();
                if (response.Type is 20 or 17 &&
                    (response.Bytes.AsSpan().IndexOf("NetStream.Publish.BadName"u8) >= 0 ||
                     response.Bytes.AsSpan().IndexOf("NetStream.Unpublish.Success"u8) >= 0)) break;
            }
        }
        catch (Exception) { }
        finally { closed = true; socket.Dispose(); }
    }

    private void Read(Span<byte> bytes)
    {
        wire.ReadExactly(bytes);
        received += (uint)bytes.Length;
    }
    private static int Be24(ReadOnlySpan<byte> bytes) => bytes[0] << 16 | bytes[1] << 8 | bytes[2];
    private static void Be24(Span<byte> bytes, int value)
    {
        bytes[0] = (byte)(value >> 16); bytes[1] = (byte)(value >> 8); bytes[2] = (byte)value;
    }

    private Chunk Receive()
    {
        Span<byte> h = stackalloc byte[11];
        while (true)
        {
            Read(h[..1]);
            int fmt = h[0] >> 6, id = h[0] & 63;
            if (id == 0) { Read(h[..1]); id = 64 + h[0]; }
            else if (id == 1) { Read(h[..2]); id = 64 + BinaryPrimitives.ReadUInt16LittleEndian(h); }
            if (!channels.TryGetValue(id, out var chunk))
            {
                if (fmt != 0 || channels.Count >= 32) throw new InvalidDataException();
                channels[id] = chunk = new Chunk();
            }
            if (fmt != 3)
            {
                Read(h[..(fmt == 0 ? 11 : fmt == 1 ? 7 : 3)]);
                chunk.Extended = Be24(h) == 0xffffff;
                if (fmt <= 1)
                {
                    chunk.Size = Be24(h[3..]);
                    chunk.Type = h[6];
                    if (chunk.Size > 262144) throw new InvalidDataException();
                }
                chunk.Used = 0;
            }
            if (chunk.Extended) Read(h[..4]);
            if (chunk.Used == 0) chunk.Bytes = new byte[chunk.Size];
            int take = Math.Min(inbound, chunk.Size - chunk.Used);
            Read(chunk.Bytes.AsSpan(chunk.Used, take));
            chunk.Used += take;
            if (window != 0 && unchecked(received - acknowledged) >= window)
            {
                BinaryPrimitives.WriteUInt32BigEndian(h, received);
                Send(2, 3, 0, 0, h[..4]);
                acknowledged = received;
            }
            if (chunk.Used < chunk.Size) continue;
            chunk.Used = 0;
            var bytes = chunk.Bytes.AsSpan();
            switch (chunk.Type)
            {
                case 1:
                    inbound = BinaryPrimitives.ReadInt32BigEndian(bytes);
                    if (inbound <= 0) throw new InvalidDataException();
                    break;
                case 2:
                    if (channels.TryGetValue(BinaryPrimitives.ReadInt32BigEndian(bytes), out var aborted)) aborted.Used = 0;
                    break;
                case 4 when bytes.Length == 6 && bytes[0] == 0 && bytes[1] == 6:
                    bytes[1] = 7;
                    Send(2, 4, 0, 0, bytes);
                    break;
                case 5: window = BinaryPrimitives.ReadUInt32BigEndian(bytes); break;
            }
            return chunk;
        }
    }

    private void Send(byte id, byte type, uint stream, uint ms, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> body = default)
    {
        if (closed) throw new IOException("RTMP connection closed.");
        Span<byte> header = stackalloc byte[16];
        header[0] = id;
        Be24(header[1..], (int)Math.Min(ms, 0xffffffu));
        Be24(header[4..], prefix.Length + body.Length);
        header[7] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], stream);
        BinaryPrimitives.WriteUInt32BigEndian(header[12..], ms);
        bool extended = ms >= 0xffffff;
        lock (sending)
        {
            wire.Write(header[..(extended ? 16 : 12)]);
            wire.Write(prefix);
            int space = outbound - prefix.Length;
            while (!body.IsEmpty)
            {
                int n = Math.Min(space, body.Length);
                wire.Write(body[..n]);
                body = body[n..];
                if (body.IsEmpty) break;
                header[11] = (byte)(0xc0 | id);
                wire.Write(header[11..(extended ? 16 : 12)]);
                space = outbound;
            }
        }
    }

    // The picture now comes from another encoder.
    internal void Configure(byte[] config, long time) =>
        Send(6, 9, streamId, (uint)(time / 48), [0x17, 0, 0, 0, 0], config);
    public void Video(byte[] sample, long time, bool key) =>
        Send(6, 9, streamId, (uint)(time / 48), [(byte)(key ? 0x17 : 0x27), 1, 0, 0, 0], sample);
    public void Audio(byte[] sample, long time) =>
        Send(4, 8, streamId, (uint)(time / 48), [0xaf, 1], sample);

    public void Dispose()
    {
        closed = true;
        registration.Dispose();
        socket.Dispose();
        wire.Dispose();
    }
}
