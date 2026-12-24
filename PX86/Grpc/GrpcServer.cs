using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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
    // A debugger call changed console state the in-process debugger window shows.
    internal static void NotifyChanged() => DebuggerChanged?.Invoke();

    // At launch: the options come from CdpLaunch; with -noui or a debug port the server always runs.
    public static void Init(bool noUI) => Init(noUI || CdpLaunch.Port.HasValue ? true : null, CdpLaunch.Port);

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
        // Port 0 (only from the command line) lets the system pick a free port.
        if (requested is < 0 or > 65535 || requested == 0 && launchPort != 0)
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
            port = requested != 0 ? requested : BoundPort(app);
            ConsoleOutput.PrintLine(ConsoleColor.Green, $"gRPC listening on 127.0.0.1:{port}");
            if (CdpLaunch.PortFile.Length != 0) WritePortFile(CdpLaunch.PortFile, port);
        }
        catch (IOException ex)
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unable to start gRPC on port {requested}. {ex.Message}");
        }
    }

    private static int BoundPort(WebApplication app)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        foreach (string address in addresses ?? [])
            if (Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)) return uri.Port;
        throw new IOException("The system did not report the port it assigned.");
    }

    // What a debugger launching PX86 reads to find the server (the CDP port-file format).
    private static void WritePortFile(string path, int served)
    {
        string json = $"{{\"port\":{served},\"pid\":{Environment.ProcessId},\"protocol\":\"1.0\",\"emulator\":\"PX86\",\"services\":[\"consoledbg.v1\"]}}\n";
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        // Written whole, then renamed: a reader never sees a partial file.
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, path, overwrite: true);
    }

    // grpc-message: percent-encoding only for bytes outside printable ASCII, and '%' itself.
    private static string StatusMessage(string text)
    {
        var encoded = new StringBuilder();
        foreach (byte b in Encoding.UTF8.GetBytes(text))
            encoded.Append(b is >= 0x20 and <= 0x7E and not (byte)'%' ? ((char)b).ToString() : $"%{b:X2}");
        return encoded.ToString();
    }

    public static void Stop()
    {
        var app = Interlocked.Exchange(ref listener, null);
        if (app == null) return;
        try { app.StopAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(); }
        finally { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // Kestrel up to 10.0.16 (dotnet/aspnetcore issue 70124) can leave a finished response marked
    // as queued for writing. The next request on that pooled stream is then never queued: its
    // response is not sent, and the client waits until its deadline. As a request starts nothing
    // of its response is queued, so the mark can only be the old one. Remove this once PX86
    // requires a runtime with the fix.
    private static readonly PropertyInfo? streamOutput = typeof(KestrelServer).Assembly
        .GetType("Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http.HttpProtocol")?.GetProperty("Output");
    private static readonly FieldInfo? outputQueued = typeof(KestrelServer).Assembly
        .GetType("Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http2.Http2OutputProducer")?
        .GetField("_isScheduled", BindingFlags.Instance | BindingFlags.NonPublic);

    private static void ClearStaleQueueMark(HttpContext context)
    {
        if (streamOutput == null || outputQueued == null || !streamOutput.DeclaringType!.IsInstanceOfType(context.Features)) return;
        object? output = streamOutput.GetValue(context.Features);
        if (outputQueued.DeclaringType!.IsInstanceOfType(output) && outputQueued.GetValue(output) is true)
            outputQueued.SetValue(output, false);
    }

    // One uncompressed message per unary RPC. HTTP/2 multiplexes clients. Only
    // access to shared emulator state is serialized, never network reads/writes.
    private static async Task Serve(HttpContext context)
    {
        ClearStaleQueueMark(context);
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
            // Every method is a typed handler (CdpRouter).
            if (!Cdp.Serves(path)) throw RpcError.Unsupported();
            await Cdp.Serve(path, request, response, cancel);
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
            response.Headers["grpc-message"] = StatusMessage(failure.Message);
        }
        catch (Exception error)
        {
            // A stream that already sent messages ends with its status in the trailers.
            var failure = error as RpcError ?? new RpcError(13, "Debugger operation failed");
            response.AppendTrailer("grpc-status", failure.Status.ToString());
            response.AppendTrailer("grpc-message", StatusMessage(failure.Message));
        }
    }
}
