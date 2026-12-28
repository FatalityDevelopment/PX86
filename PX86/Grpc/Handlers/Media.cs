using System.Buffers.Binary;
using System.IO.Compression;
using ConsoleDebug.V1;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

internal static partial class Cdp
{
    private static void RegisterMedia()
    {
        Stream<FramesRequest, Frame>("Media/Frames", Frames);
        Stream<AudioRequest, AudioChunk>("Media/Audio", Audio);
        Handle<ScreenshotRequest, Frame>("Media/Screenshot", Screenshot);
        Handle<SetInputRequest, SetInputReply>("Input/Set", (request, cancel) => Task.FromResult(SetInput(request, cancel)));
        Handle<ReleaseInputRequest, ReleaseInputReply>("Input/Release", (request, cancel) => Task.FromResult(ReleaseInput(request, cancel)));
        Collect<SetInputRequest, SetInputReply>("Input/Stream", InputStream);
        Handle<SetInputDeviceRequest, SetInputDeviceReply>("Input/SetDevice", Locked<SetInputDeviceRequest, SetInputDeviceReply>(SetInputDevice));
    }

    // Frames as presented, newest first: a slow client skips frames instead of queueing them.
    private static async Task Frames(FramesRequest request, Func<Frame, Task> send, CancellationToken cancel)
    {
        if (request.Format is not (ImageFormat.Unspecified or ImageFormat.Rgba8 or ImageFormat.Png))
            throw RpcError.Invalid("Frames are RGBA8 or PNG");
        if (request.Screens.Count > 0 && request.Screens.Any(s => s.Length != 0))
            throw RpcError.Invalid("Only the composed screen is streamed");
        VulkanCapture capture = VulkanCapture.Current ?? throw RpcError.Unavailable("No game is being presented");
        TimeSpan interval = request.MaxFps == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(1.0 / request.MaxFps);
        capture.AddFrameReader();
        try
        {
            ulong last = 0;
            byte[] rgba = [];
            bool png = request.Format == ImageFormat.Png;
            var message = new Frame { Format = png ? ImageFormat.Png : ImageFormat.Rgba8, Source = "native" };
            DateTime next = DateTime.UtcNow;
            while (!cancel.IsCancellationRequested)
            {
                if (VulkanCapture.Current != capture) throw RpcError.Unavailable("The presenting console changed");
                if (!capture.TryReadFrame(last, ref rgba, out uint width, out uint height, out ulong frame))
                {
                    await capture.WaitFrame(TimeSpan.FromMilliseconds(100), cancel);
                    continue;
                }
                last = frame;
                message.Frame_ = frame;
                message.Width = width;
                message.Height = height;
                message.Data = png ? Png(rgba, width, height) : rgba;
                await send(message);
                if (interval > TimeSpan.Zero)
                {
                    next += interval;
                    TimeSpan wait = next - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, cancel);
                    else next = DateTime.UtcNow;
                }
            }
        }
        finally { capture.RemoveFrameReader(); }
    }

    // The final mix as it plays, in chunks of what arrived since the last one.
    private static async Task Audio(AudioRequest request, Func<AudioChunk, Task> send, CancellationToken cancel)
    {
        if (GameConsole.ActiveConsole == null) throw RpcError.Unavailable();
        AudioTap.AddReader();
        try
        {
            long from = AudioTap.Head;
            while (!cancel.IsCancellationRequested)
            {
                await Task.Delay(10, cancel);
                long frame = from;
                byte[] pcm = AudioTap.Read(ref from);
                if (pcm.Length == 0) continue;
                await send(new AudioChunk { SampleRate = (uint)AudioTap.SampleRate, Channels = 2, Pcm = pcm, Frame = (ulong)frame });
            }
        }
        finally { AudioTap.RemoveReader(); }
    }

    // The next presented frame, read natively (not a capture of the window).
    private static async Task<Frame> Screenshot(ScreenshotRequest request, CancellationToken cancel)
    {
        if (request.Screen.Length != 0) throw RpcError.Invalid("Only the composed screen is captured");
        if (request.Format is not (ImageFormat.Unspecified or ImageFormat.Rgba8 or ImageFormat.Png))
            throw RpcError.Invalid("Screenshots are RGBA8 or PNG");
        VulkanCapture capture = VulkanCapture.Current ?? throw RpcError.Unavailable("No game is being presented");
        capture.AddFrameReader();
        try
        {
            ulong after = capture.Presented;
            byte[] rgba = [];
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                if (capture.TryReadFrame(after, ref rgba, out uint width, out uint height, out ulong frame))
                {
                    bool png = request.Format != ImageFormat.Rgba8;
                    return new Frame
                    {
                        Frame_ = frame, Width = width, Height = height, Format = png ? ImageFormat.Png : ImageFormat.Rgba8,
                        Data = png ? Png(rgba, width, height) : rgba, Source = "native"
                    };
                }
                await capture.WaitFrame(TimeSpan.FromMilliseconds(50), cancel);
            }
            throw RpcError.Unavailable("No frame was presented (is the console paused?)");
        }
        finally { capture.RemoveFrameReader(); }
    }

    // Controls held on a port on top of the console's own input (all of them with `exclusive`).
    private static SetInputReply SetInput(SetInputRequest request, CancellationToken cancel)
    {
        CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active();
            var controls = request.Controls;
            foreach (var (id, pointer) in request.Pointers)
            {
                if (context.Target.Pointer is not { } touch || id != touch.Id) throw RpcError.Invalid("Unknown pointer");
                if (pointer.Screen.Length != 0 && pointer.Screen != touch.Screen) throw RpcError.Invalid("That screen takes no pointer");
                if (!(pointer.X >= 0 && pointer.X < touch.Width && pointer.Y >= 0 && pointer.Y < touch.Height)) throw RpcError.Invalid("Outside the screen");
                if (!pointer.Pressed) continue;
                controls[touch.Touch] = 1;
                controls[touch.X] = Math.Floor(pointer.X);
                controls[touch.Y] = Math.Floor(pointer.Y);
            }
            if (request.Frames != 0 && VulkanCapture.Current == null) throw RpcError.Unavailable("No game is being presented");
            ApplyInput(context, request.Port, controls, request.Exclusive, release: false);
            int port = Port(context, request.Port);
            long set = inputs[port] = ++inputSets;
            if (request.Frames != 0) _ = ReleaseAfter(context.Target, port, set, VulkanCapture.Current!, request.Frames);
            return 0;
        });
        return new SetInputReply();
    }

    // The last Set of each port: a timed hold ends only while it is still the latest.
    private static readonly Dictionary<int, long> inputs = new();
    private static long inputSets;

    // Releases a port once `frames` more frames have been presented.
    private static async Task ReleaseAfter(GrpcAdapter target, int port, long set, VulkanCapture capture, uint frames)
    {
        ulong until = capture.Presented + frames;
        while (capture.Presented < until && VulkanCapture.Current == capture) await Task.Delay(2);
        try
        {
            CdpContext.Locked(CancellationToken.None, () =>
            {
                var context = CdpContext.Active();
                if (context.Target == target && inputs.GetValueOrDefault(port) == set)
                    ApplyInput(context, $"port-{port + 1}", new Dictionary<string, double>(), false, release: true);
                return 0;
            });
        }
        catch (RpcError) { } // the game closed meanwhile
    }

    private static ReleaseInputReply ReleaseInput(ReleaseInputRequest request, CancellationToken cancel)
    {
        CdpContext.Locked(cancel, () => ApplyInput(CdpContext.Active(), request.Port, new Dictionary<string, double>(), false, release: true));
        return new ReleaseInputReply();
    }

    // A game view forwarding a gamepad: each state replaces the last, which stays held at the end.
    private static async Task<SetInputReply> InputStream(IAsyncEnumerable<SetInputRequest> states, CancellationToken cancel)
    {
        await foreach (var state in states.WithCancellation(cancel)) SetInput(state, cancel);
        return new SetInputReply();
    }

    private static SetInputDeviceReply SetInputDevice(CdpContext context, SetInputDeviceRequest request, CancellationToken cancel)
    {
        if (context.Target.Ports == 0) throw RpcError.Unsupported();
        if (request.Device != context.Target.Device) throw RpcError.Unsupported();
        if (!context.Target.Connected(Port(context, request.Port))) throw RpcError.Unavailable("Controller is disconnected");
        return new SetInputDeviceReply();
    }

    private static int Port(CdpContext context, string id)
    {
        for (int port = 0; port < context.Target.Ports; port++)
            if (id == $"port-{port + 1}") return port;
        throw new RpcError(5, $"No input port \"{id}\"");
    }

    // A port's whole state at once, on top of the console's own input: a button is held when either
    // holds it, a stick or trigger is the client's while it moves it, and what a client leaves out
    // it no longer holds. Exclusive: every control is the client's.
    private static int ApplyInput(CdpContext context, string id, Dictionary<string, double> controls, bool exclusive, bool release)
    {
        GrpcAdapter target = context.Target;
        if (target.Ports == 0) throw RpcError.Unsupported();
        var known = target.Controls;
        byte[] values = new byte[known.Length];
        for (int i = 0; i < values.Length; i++) values[i] = known[i].Axis ? (byte)128 : (byte)0;
        uint mask = exclusive ? uint.MaxValue : 0;
        foreach (var (key, value) in controls)
        {
            int i = Array.FindIndex(known, control => control.Id == key);
            if (i < 0) throw RpcError.Invalid($"The controller has no control \"{key}\"");
            Control control = known[i];
            values[i] = control.Axis || control.Trigger ? Level(value)
                : control.Pressure ? Level(value * 255) : value >= 0.5 ? (byte)255 : (byte)0;
            if (control.Axis ? values[i] is not (127 or 128) : values[i] != 0) mask |= 1u << i;
        }
        if (release && id.Length == 0)
        {
            for (int port = 0; port < target.Ports; port++)
                if (target.Connected(port)) target.SetInput(port, values, 0, true);
            return 0;
        }
        int one = Port(context, id);
        if (!target.Connected(one)) throw RpcError.Unavailable("Controller is disconnected");
        if (!target.SetInput(one, values, mask, release)) throw RpcError.Unavailable();
        return 0;
    }

    private static byte Level(double value) => (byte)Math.Round(double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 255));

    // An RGBA8 PNG: zlib from the base library, the chunk CRC here.
    internal static byte[] Png(byte[] rgba, uint width, uint height)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], height);
        header[8] = 8; header[9] = 6; header[10] = header[11] = header[12] = 0;
        Chunk(output, "IHDR", header);
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            {
                int stride = (int)width * 4;
                for (int y = 0; y < height; y++)
                {
                    z.WriteByte(0);
                    z.Write(rgba, y * stride, stride);
                }
            }
            Chunk(output, "IDAT", raw.ToArray());
        }
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void Chunk(Stream output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        output.Write(word);
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = Crc(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(word, crc);
        output.Write(word);
    }

    private static readonly uint[] crcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(ReadOnlySpan<byte> data, uint crc)
    {
        foreach (byte b in data) crc = crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint Crc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data) => Crc32(data, Crc32(type, 0xFFFFFFFF)) ^ 0xFFFFFFFF;
}
