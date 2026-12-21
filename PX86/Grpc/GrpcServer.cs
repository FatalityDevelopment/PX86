using System.Buffers.Binary;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PX86.Grpc;

public static class GrpcServer
{
    private static WebApplication? listener;
    private static int port;
    private static bool? launchEnabled;
    private static int? launchPort;
    public static bool IsRunning => listener != null;
    internal static event Action? DebuggerChanged;

    public static void Init(bool? enabledOverride = null, int? portOverride = null)
    {
        launchEnabled = enabledOverride;
        launchPort = portOverride;
        Configure();
    }

    public static void Configure()
    {
        bool enabled = launchEnabled ?? (Settings.GetString("debug_ipc_enabled") == "1");
        string? saved = Settings.GetString("debug_ipc_port");
        int requested = launchPort ?? (string.IsNullOrWhiteSpace(saved) ? 28011 :
            int.TryParse(saved, out int parsed) ? parsed : 0);
        if (enabled && IsRunning && requested == port) return;
        Stop();
        if (!enabled) return;
        if (requested is < 1 or > 65535)
        {
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Invalid gRPC port.");
            return;
        }

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = null;
            options.Listen(IPAddress.Loopback, requested, endpoint => endpoint.Protocols = HttpProtocols.Http2);
        });
        var app = builder.Build();
        app.Run(Serve);
        try
        {
            app.Start();
            listener = app;
            port = requested;
            ConsoleOutput.PrintLine(ConsoleColor.Green, $"gRPC listening on 127.0.0.1:{port}");
        }
        catch (IOException ex)
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unable to start gRPC on port {requested}. {ex.Message}");
        }
    }

    public static void Stop()
    {
        var app = Interlocked.Exchange(ref listener, null);
        if (app == null) return;
        try { app.StopAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(); }
        finally { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // One uncompressed message per unary RPC. HTTP/2 multiplexes clients. Only
    // access to shared emulator state is serialized, never network reads/writes.
    private static async Task Serve(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var cancel = context.RequestAborted;
        if (!HttpMethods.IsPost(request.Method) ||
            request.ContentType?.Split(';')[0].Trim() is not ("application/grpc" or "application/grpc+proto"))
        {
            response.StatusCode = 415;
            return;
        }

        response.ContentType = "application/grpc";
        response.Headers["grpc-accept-encoding"] = "identity";
        try
        {
            string path = request.Path.Value ?? "";
            if (!ConsoleDebug.Supports(path)) throw RpcError.Unsupported();
            var header = new byte[5];
            await request.Body.ReadExactlyAsync(header, cancel);
            if (header[0] != 0) throw RpcError.Unsupported();
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
            if (request.ContentLength is long size && size != (long)length + header.Length)
                throw RpcError.Invalid("Mismatched gRPC message length");
            if (length > Array.MaxLength) throw RpcError.BufferSize();
            byte[] data = new byte[length];
            await request.Body.ReadExactlyAsync(data, cancel);
            if (await request.Body.ReadAsync(header, cancel) != 0) throw RpcError.Invalid("Expected one request");

            Reply reply;
            bool changed = false;
            var message = new Request(data);
            if (path is "/consoledbg.v1.Execution/Pause" or "/consoledbg.v1.Execution/Resume")
                reply = await ConsoleDebug.ChangeRunState(path.EndsWith("/Pause", StringComparison.Ordinal), cancel);
            else if (path is "/consoledbg.v1.State/Save" or "/consoledbg.v1.State/Load")
            {
                bool save = path.EndsWith("/Save", StringComparison.Ordinal);
                reply = await ConsoleDebug.State(message, save, cancel);
                changed = !save;
            }
            else
            {
                lock (UnifiedMemory.PageLock)
                {
                    cancel.ThrowIfCancellationRequested();
                    reply = ConsoleDebug.Dispatch(path, message, out changed, cancel);
                }
            }
            if (changed) DebuggerChanged?.Invoke();
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), reply.Data.Length);
            await response.Body.WriteAsync(header, cancel);
            await response.Body.WriteAsync(reply.Data, cancel);
            response.AppendTrailer("grpc-status", "0");
        }
        catch (Exception) when (cancel.IsCancellationRequested) { }
        catch (Exception error) when (!response.HasStarted)
        {
            var failure = error switch
            {
                RpcError rpc => rpc,
                OutOfMemoryException => RpcError.BufferSize(),
                EndOfStreamException or DecoderFallbackException or OverflowException => RpcError.Invalid(),
                _ => new RpcError(13, "Debugger operation failed")
            };
            // A trailers-only response carries gRPC status in its initial headers.
            response.Headers["grpc-status"] = failure.Status.ToString();
            response.Headers["grpc-message"] = Uri.EscapeDataString(failure.Message);
        }
    }
}
