using System.Buffers.Binary;
using ConsoleDebug.V1;
using Microsoft.AspNetCore.Http;

namespace PX86.Grpc;

// Typed CDP handlers by gRPC method path. Request and reply types, and which side streams,
// come from the generated method table (CdpServices.Methods); a handler is registered with
// the same shape, so a mismatch fails at startup, not on the wire.
internal static partial class Cdp
{
    internal delegate Task<IProtoMessage> Unary(IProtoMessage request, CancellationToken cancel);
    internal delegate Task ServerStream(IProtoMessage request, Func<IProtoMessage, Task> send, CancellationToken cancel);
    internal delegate Task<IProtoMessage> ClientStream(IAsyncEnumerable<IProtoMessage> requests, CancellationToken cancel);

    private delegate IProtoMessage Parser(Type type, ReadOnlySpan<byte> data);

    private sealed record Method(Type Request, Type Reply, bool ClientStreams, bool ServerStreams, Parser Parse)
    {
        public Unary? Unary;
        public ServerStream? Server;
        public ClientStream? Client;
        public bool Bulk; // StreamBulk
        public bool Implemented => Unary != null || Server != null || Client != null;
    }

    private const string Prefix = "/consoledbg.v1.";
    // CDP, and PX86's own extension service (px86.proto) beside it.
    private static readonly Dictionary<string, Method> methods =
        CdpServices.Methods.Select(m => (m, (Parser)CdpServices.Parse))
        .Concat(Px86.V1.CdpServices.Methods.Select(m => (m, (Parser)Px86.V1.CdpServices.Parse)))
        .ToDictionary(e => e.m.Path, e => new Method(e.m.Request, e.m.Reply, e.m.ClientStream, e.m.ServerStream, e.Item2));

    static Cdp() => RegisterHandlers();
    // Each handler file adds its methods here.
    static partial void RegisterHandlers();

    // A CDP call ("Target/Hello") or a full service name ("px86.v1.Emulator/Fps").
    private static Method Find<TRequest, TReply>(string call, bool clientStreams, bool serverStreams)
    {
        if (!methods.TryGetValue(call.Split('/')[0].Contains('.') ? "/" + call : Prefix + call, out var method))
            throw new InvalidOperationException($"CDP has no method {call}.");
        if (method.Request != typeof(TRequest) || method.Reply != typeof(TReply) ||
            method.ClientStreams != clientStreams || method.ServerStreams != serverStreams)
            throw new InvalidOperationException($"CDP handler for {call} does not match its proto signature.");
        return method;
    }

    internal static void Handle<TRequest, TReply>(string call, Func<TRequest, CancellationToken, Task<TReply>> handler)
        where TRequest : IProtoMessage where TReply : IProtoMessage =>
        Find<TRequest, TReply>(call, false, false).Unary = async (request, cancel) => await handler((TRequest)request, cancel);

    internal static void Handle<TRequest, TReply>(string call, Func<TRequest, TReply> handler)
        where TRequest : IProtoMessage where TReply : IProtoMessage =>
        Find<TRequest, TReply>(call, false, false).Unary = (request, _) => Task.FromResult<IProtoMessage>(handler((TRequest)request));

    internal static void Stream<TRequest, TReply>(string call, Func<TRequest, Func<TReply, Task>, CancellationToken, Task> handler)
        where TRequest : IProtoMessage where TReply : IProtoMessage =>
        Find<TRequest, TReply>(call, false, true).Server = (request, send, cancel) => handler((TRequest)request, reply => send(reply), cancel);

    // A stream of many small messages that are all there already: sent in large pieces. A client's
    // HTTP/2 library may take a frame for each as an attack and close the connection.
    internal static void StreamBulk<TRequest, TReply>(string call, Func<TRequest, Func<TReply, Task>, CancellationToken, Task> handler)
        where TRequest : IProtoMessage where TReply : IProtoMessage
    {
        Stream(call, handler);
        Find<TRequest, TReply>(call, false, true).Bulk = true;
    }

    internal static void Collect<TRequest, TReply>(string call, Func<IAsyncEnumerable<TRequest>, CancellationToken, Task<TReply>> handler)
        where TRequest : IProtoMessage where TReply : IProtoMessage =>
        Find<TRequest, TReply>(call, true, false).Client = async (requests, cancel) => await handler(Cast<TRequest>(requests), cancel);

    private static async IAsyncEnumerable<T> Cast<T>(IAsyncEnumerable<IProtoMessage> items)
    {
        await foreach (var item in items) yield return (T)item;
    }

    internal static bool Serves(string path) => methods.TryGetValue(path, out var method) && method.Implemented;
    internal static IEnumerable<string> Services =>
        methods.Where(m => m.Value.Implemented).Select(m => m.Key.Split('/')[1]).Distinct();

    // One gRPC message: compression flag, big-endian length, body. Null at the end of the stream.
    private static async Task<byte[]?> ReadMessage(Stream body, CancellationToken cancel)
    {
        var header = new byte[5];
        int read = 0;
        while (read < 5)
        {
            int n = await body.ReadAsync(header.AsMemory(read), cancel);
            if (n == 0)
            {
                if (read == 0) return null;
                throw RpcError.Invalid("Truncated gRPC message");
            }
            read += n;
        }
        if (header[0] != 0) throw RpcError.Unsupported();
        uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
        if (length > Array.MaxLength) throw RpcError.BufferSize();
        var data = new byte[length];
        await body.ReadExactlyAsync(data, cancel);
        return data;
    }

    private const int BulkBytes = 32 << 10;
    private const int LargeBytes = 256 << 10;

    // The header and body go out together. Returns their length. A stream passes the same encoder
    // for every message, so its buffer is reused.
    private static async Task<int> WriteMessage(HttpResponse response, IProtoMessage message, ProtoWriter encoder, CancellationToken cancel, bool flush = true)
    {
        encoder.Clear();
        message.Encode(encoder);
        ReadOnlyMemory<byte> body = encoder.Data;
        var writer = response.BodyWriter;
        writer.GetSpan(5)[0] = 0;
        BinaryPrimitives.WriteInt32BigEndian(writer.GetSpan(5)[1..], body.Length);
        writer.Advance(5);
        for (int at = 0; at < body.Length; )
        {
            var room = writer.GetSpan();
            int part = Math.Min(room.Length, body.Length - at);
            body.Span.Slice(at, part).CopyTo(room);
            writer.Advance(part);
            at += part;
            // A large body goes out in pieces instead of filling the connection's buffers whole.
            if (writer.UnflushedBytes >= LargeBytes) await writer.FlushAsync(cancel);
        }
        if (flush) await writer.FlushAsync(cancel);
        return body.Length + 5;
    }

    private static async IAsyncEnumerable<IProtoMessage> ReadAll(Stream body, Method method,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel = default)
    {
        while (await ReadMessage(body, cancel) is byte[] data)
            yield return method.Parse(method.Request, data);
    }

    internal static async Task Serve(string path, HttpRequest request, HttpResponse response, CancellationToken cancel)
    {
        Method method = methods[path];
        if (method.Client != null)
        {
            var reply = await method.Client(ReadAll(request.Body, method, cancel), cancel);
            await WriteMessage(response, reply, new ProtoWriter(), cancel);
            return;
        }
        byte[] data = await ReadMessage(request.Body, cancel) ?? throw RpcError.Invalid("Expected one request");
        if (await ReadMessage(request.Body, cancel) != null) throw RpcError.Invalid("Expected one request");
        var message = method.Parse(method.Request, data);
        if (method.Server != null)
        {
            int waiting = 0;
            var encoder = new ProtoWriter();
            await method.Server(message, async reply =>
            {
                waiting += await WriteMessage(response, reply, encoder, cancel, flush: !method.Bulk);
                if (waiting < BulkBytes || !method.Bulk) return;
                waiting = 0;
                await response.BodyWriter.FlushAsync(cancel);
            }, cancel);
            await response.BodyWriter.FlushAsync(cancel);
        }
        else
            await WriteMessage(response, await method.Unary!(message, cancel), new ProtoWriter(), cancel);
    }
}
