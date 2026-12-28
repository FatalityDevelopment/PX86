namespace PX86.Grpc;

// The debugger's launch options. Program offers each argument it does not own; a debugger
// launches PX86 as  <game> -console <id> -cdp 0 -cdp-port-file <path>.
public static class CdpLaunch
{
    public const string Usage = """
        Debugger options:
            -cdp <0-65535>       Serve the Console Debug Protocol (gRPC) on this loopback port; 0 picks a free one.
            -grpc-port <port>    The same, by its earlier name.
            -cdp-port-file <path> Write the port served, as JSON, to this file (the launching debugger reads it).
            <game>               A game file, as -game. Without -console, its console follows from the file
                                 type when only one console opens it.
            Environment: PX86_GRPC_PORT.
        """;

    // The loopback port asked for on the command line (or PX86_GRPC_PORT); null when none was.
    public static int? Port { get; private set; } = ParsePort(Environment.GetEnvironmentVariable("PX86_GRPC_PORT"));
    public static string PortFile { get; private set; } = string.Empty;
    private static string game = string.Empty;

    // Consumes args[i] (and its value) when it is a debugger option.
    public static bool Option(string[] args, ref int i)
    {
        string option = args[i].ToLowerInvariant();
        switch (option)
        {
            case "-cdp": case "--cdp":
            case "-grpc-port": case "--grpc-port":
                Port = ParsePort(Value(args, ref i)) ?? throw new ArgumentException("The debug port must be between 0 and 65535.");
                return true;
            case "-cdp-port-file": case "--cdp-port-file":
                PortFile = Path.GetFullPath(Value(args, ref i));
                return true;
        }
        if (args[i].StartsWith("-", StringComparison.Ordinal) || game.Length != 0) return false;
        game = args[i];
        return true;
    }

    // A game given as a bare path becomes the launch game; its console follows from the file.
    public static void SelectGame(ref string gameFile, ref Consoles? console)
    {
        if (game.Length == 0) return;
        if (gameFile.Length != 0) throw new ArgumentException("Give the game once: as -game or as a bare path.");
        gameFile = game;
        console ??= ConsoleForGameFile(gameFile) ??
            throw new ArgumentException("This game's console is not clear from its file: give -console.");
    }

    private static string Value(string[] args, ref int i)
    {
        if (i + 1 >= args.Length || args[i + 1].StartsWith("-", StringComparison.Ordinal))
            throw new ArgumentException("Missing value for " + args[i] + ".");
        return args[++i];
    }

    private static int? ParsePort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return int.TryParse(value, out int port) && port is >= 0 and <= 65535 ? port : null;
    }

    // By what is in the file. When nothing in it says so, the one console whose game files have its extension.
    internal static Consoles? ConsoleForGameFile(string path)
    {
        if (GameDatabase.GameDB.ConsoleOf(path) is { } console) return console;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        // A .bin is a cartridge or a CD of several consoles.
        if (extension is "" or ".bin") return null;
        Consoles? found = null;
        foreach (Consoles candidate in Enum.GetValues<Consoles>())
        {
            if (!ConsoleLibrary.GetDefaultFileExtensions((byte)candidate).Split(';').Contains(extension)) continue;
            if (found.HasValue) return null;
            found = candidate;
        }
        return found;
    }
}
