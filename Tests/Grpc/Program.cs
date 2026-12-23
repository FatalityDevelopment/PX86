using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PX86;
using PX86.Grpc;
using ConsoleDebug.V1;

// CDP v1 wire vectors independent of the server's protobuf implementation.
using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
using var reservation = new TcpListener(IPAddress.Loopback, 0);
reservation.Start();
int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
reservation.Stop();

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

async Task<byte[]> Call(string method, byte[] message, int status = 0)
{
    var packet = new byte[5 + message.Length];
    BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1), message.Length);
    message.CopyTo(packet, 5);
    string path = method.StartsWith("px86.") ? method : "consoledbg.v1." + method;
    using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/{path}")
    {
        Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        Content = new ByteArrayContent(packet)
    };
    request.Content.Headers.ContentType = new("application/grpc");
    request.Headers.TE.ParseAdd("trailers");
    using var response = await http.SendAsync(request);
    var bytes = await response.Content.ReadAsByteArrayAsync();
    Check(response.StatusCode == HttpStatusCode.OK && response.Version == HttpVersion.Version20, method);
    var headers = response.TrailingHeaders.Contains("grpc-status") ? response.TrailingHeaders : response.Headers;
    Check(headers.GetValues("grpc-status").Single() == status.ToString(), $"{method} expected {status}, got {headers}");
    if (status != 0) return [];
    Check(bytes.Length >= 5 && bytes[0] == 0 && BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(1)) == bytes.Length - 5, method);
    return bytes[5..];
}

try
{
    GrpcServer.Init(false, port);
    Check(!GrpcServer.IsRunning, "disabled");
    GrpcServer.Init(true, port);
    GrpcServer.Configure();
    byte[] hello = await Call("Target/Hello", [18, 3, 49, 46, 48]);
    Check(hello.AsSpan().StartsWith("\n\u00031.0\u0012\u0004PX86"u8), "version and host");
    Check(Encoding.UTF8.GetString(hello).Contains("consoledbg.v1.Registers"), "available services");
    // Unknown protobuf fields must not impose a request field-count limit.
    byte[] extended = [18, 3, 49, 46, 48, .. Enumerable.Repeat(new byte[] { 120, 1 }, 4097).SelectMany(field => field)];
    Check(Enumerable.SequenceEqual(hello, await Call("Target/Hello", extended)), "large field count");
    await Call("Target/Hello", [18, 3, 50, 46, 48], 9);
    await Call("Target/Hello", [18, 4, 49], 3);
    await Call("Memory/Watch", [], 3);
    await Call("Execution/FrameAdvance", [], 9);
    await Call("Target/Describe", [], 9);
    await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Call("Session/Status", [])));

    GameConsole.ActiveConsole = new PX86.NDSEmulator.Program(null!);
    var description = Encoding.UTF8.GetString(await Call("Target/Describe", []));
    Check(description.Contains("arm9") && description.Contains("memory.watch"), "description");
    // Execute on arm9 at address 42. Read watch must never install a breakpoint.
    byte[] bp = [10, 8, 16, 2, 34, 2, 16, 42, 72, 1];
    await Call("Breakpoints/Set", bp, 9);
    Check((await Call("Breakpoints/List", [])).Length == 0, "no watch");
    bp[3] = 1;
    byte[] stored = await Call("Breakpoints/Set", bp);
    Check(Enumerable.SequenceEqual(stored, await Call("Breakpoints/List", [])), "set/list");
    await Call("Breakpoints/Remove", [8, 170, 128, 128, 128, 128, 32]);
    Check((await Call("Breakpoints/List", [])).Length == 0, "remove");
    await Call("px86.v1.Emulator/AudioState", []);

    GameConsole.ActiveConsole = new PX86.PS2Emulator.Program(null!);
    description = Encoding.UTF8.GetString(await Call("Target/Describe", []));
    Check(description.Contains("ee-ram") && description.Contains("iop-ram") && description.Contains("vu0"), "PS2 discovery");
    Check(description.Contains("breakpoints.memory"), "data breakpoints");
    Check(description.Contains("breakpoints.condition") && description.Contains("execution.step-over"), "capabilities announced");

    // Conditions and log formats.
    var values = new Values();
    foreach (var (text, expected) in new (string, long)[] { ("1 + 2 * 3", 7), ("(1+2)*3", 9), ("a0 == 0x10 && !v0", 1), ("u8[a0+1]", 17),
        ("u16[ram:4] >> 1 & 3", 2), ("-1 < 0 || 1 / 0", 1), ("~0b101 & 0xF", 10), ("s8[0xFF]", -1), ("7 != 7", 0), ("1 << 4 | 1", 17) })
        Check(new Expression(text).Evaluate(values) == expected, "expression " + text);
    foreach (string text in new[] { "1 +", "a0 =", "u8[1", "(1", "1 2", "" })
        try { _ = new Expression(text); Check(false, "accepted " + text); } catch (FormatException) { }

    // Where instructions go: MIPS, ARM, thumb, PowerPC, SH, LR35902.
    static CodeFlow.Result Flow(string isa, ulong pc, params byte[] code) => CodeFlow.Of(isa, code, code.Length, pc, "");
    Check(Flow("mips-r3000", 0x80010000, 0x04, 0, 0, 0x0C) is { Flow: InstructionFlow.Call, Target: 0x80000010, DelaySlot: true }, "jal");
    Check(Flow("mips-r3000", 0x80010000, 0x08, 0, 0xE0, 0x03) is { Flow: InstructionFlow.Return, DelaySlot: true }, "jr ra");
    Check(Flow("mips-r3000", 0x1000, 0xFF, 0xFF, 0, 0x10) is { Target: 0x1000 }, "b .");
    Check(Flow("arm-v4t", 0x1000, 0xFE, 0xFF, 0xFF, 0xEB) is { Flow: InstructionFlow.Call, Target: 0x1000, Conditional: false }, "bl .");
    Check(Flow("arm-v4t", 0x1000, 0x1E, 0xFF, 0x2F, 0x01) is { Flow: InstructionFlow.Return, Conditional: true }, "bxeq lr");
    Check(Flow("thumb", 0x1000, 0x70, 0x47) is { Flow: InstructionFlow.Return }, "thumb bx lr");
    Check(Flow("sm83", 0x100, 0xCD, 0x34, 0x12) is { Flow: InstructionFlow.Call, Target: 0x1234 }, "sm83 call");
    Check(Flow("sm83", 0x100, 0xC0) is { Flow: InstructionFlow.Return, Conditional: true }, "sm83 ret nz");
    var test = new TestTarget();
    GameConsole.ActiveConsole = test;
    var pause = Call("Execution/Pause", []);
    using (var timeout = new CancellationTokenSource(2000))
        while (CrossThreadCMD.GameCMD == 0) await Task.Delay(5, timeout.Token);
    Check(CrossThreadCMD.GameCMD == (int)CrossThreadCMD.CMD.Pause && !pause.IsCompleted, "pause queued");
    CrossThreadCMD.GameCMD = 0;
    test.stopped = true;
    await pause;
    var bytes = await Call("Memory/Read", [10, 2, 24, 4]);
    Check(bytes.AsSpan().SequenceEqual(new byte[] { 10, 4, 1, 2, 3, 4 }), "guest byte order");
    var write = await Call("Memory/Write", [10, 2, 16, 1, 18, 3, 7, 8, 9]);
    Check(write.AsSpan().SequenceEqual(new byte[] { 8, 3 }), "write length");
    var batch = await Call("Memory/ReadMany", [10, 2, 24, 4, 10, 4, 16, 7, 24, 3]);
    Check(batch.AsSpan().SequenceEqual(new byte[] { 10, 6, 10, 4, 1, 7, 8, 9,
        10, 11, 10, 3, 8, 0, 0, 18, 4, 8, 1, 16, 2 }), "batch order and unreadable spans");
    await Call("Memory/Read", [10, 4, 16, 15, 24, 2], 3);
    byte[] vector = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    await Call("Registers/Write", [18, 1, 118, 26, 18, 10, 16, .. vector]);
    var registers = await Call("Registers/Read", []);
    Check(registers.AsSpan().IndexOf((byte[])[10, 23, 10, 1, 118, 18, 18, 10, 16, .. vector]) >= 0, "128-bit value");
    await Call("Registers/Write", [18, 1, 118, 26, 3, 10, 1, 1], 3);
    await Call("Execution/Step", [16, 1, 24, 129, 8]);
    Check(test.Steps == 1025, "entire step count");
    await Call("Media/Screenshot", [], 9); // No window on the test backend.

    // Saving over an existing file must wait for the console to write it.
    string temporary = Path.GetTempFileName();
    try
    {
        byte[] path = Encoding.UTF8.GetBytes(temporary);
        var request = new List<byte> { 18 };
        for (uint length = (uint)path.Length; ; length >>= 7)
        {
            request.Add((byte)((length & 127) | (length >= 128 ? 128u : 0u)));
            if (length < 128) break;
        }
        request.AddRange(path);
        foreach (bool save in new[] { true, false })
        {
            var transfer = Call(save ? "State/Save" : "State/Load", request.ToArray());
            using var timeout = new CancellationTokenSource(2000);
            while (!CrossThreadCMD.UI_MSG_READY) await Task.Delay(5, timeout.Token);
            Check(CrossThreadCMD.UI_MSG == (save ? "save_paused" : "load_paused") && !transfer.IsCompleted, "state queued");
            string queuedPath = CrossThreadCMD.UI_FILE_NAME;
            CrossThreadCMD.UI_MSG_READY = false;
            Check(queuedPath == temporary && CrossThreadCMD.TransferState(test, queuedPath, save), "state completed");
            await transfer;
            Check(new FileInfo(temporary).Length == 8, "save file written");
        }
    }
    finally { File.Delete(temporary); }

    var resume = Call("Execution/Resume", []);
    using (var timeout = new CancellationTokenSource(2000))
        while (!CrossThreadCMD.UI_MSG_READY) await Task.Delay(5, timeout.Token);
    Check(CrossThreadCMD.UI_MSG == "resume" && !resume.IsCompleted, "resume queued");
    CrossThreadCMD.UI_MSG_READY = false;
    test.stopped = false;
    await resume;
    // Simulate Apply with the same persisted keys in the test executable directory.
    string config = Path.Combine(AppContext.BaseDirectory, "Devices", "System", "Settings.cfg");
    Directory.CreateDirectory(Path.GetDirectoryName(config)!);
    byte[]? existing = File.Exists(config) ? File.ReadAllBytes(config) : null;
    try
    {
        File.WriteAllText(config, $"debug_ipc_enabled = 0\ndebug_ipc_port = {port}\n");
        GrpcServer.Init();
        Check(!GrpcServer.IsRunning, "disabled by settings");
        File.WriteAllText(config, $"debug_ipc_enabled = 1\ndebug_ipc_port = {port}\n");
        GrpcServer.Configure();
        await Call("Target/Hello", []);
        reservation.Start();
        int oldPort = port;
        port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        File.WriteAllText(config, $"debug_ipc_enabled = 1\ndebug_ipc_port = {port}\n");
        GrpcServer.Configure();
        await Call("Target/Hello", []);
        using var released = new TcpListener(IPAddress.Loopback, oldPort);
        released.Start();
    }
    finally
    {
        if (existing == null) File.Delete(config);
        else File.WriteAllBytes(config, existing);
    }
    Console.WriteLine("CDP loopback tests passed.");
}
finally
{
    GrpcServer.Stop();
}

// a0 is 0x10, every other register 0; memory answers its own address.
sealed class Values : Expression.IValues
{
    public long Name(string name) => name == "a0" ? 0x10 : 0;
    public ulong Load(string space, ulong address, int size) => address;
}
