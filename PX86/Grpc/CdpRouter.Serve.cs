using System.Buffers.Binary;
using Microsoft.AspNetCore.Http;

namespace PX86.Grpc;

internal static partial class Cdp
{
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
