using System.Globalization;

namespace PX86;

// One processor's running count as a speed in millions per second. Asked every second,
// so the first answer after the overlay is turned on is already right.
public struct SpeedMeter
{
    private long last;
    public double Take(long count, double seconds)
    {
        double speed = Math.Max(0, count - last) / seconds / 1_000_000.0;
        last = count;
        return speed;
    }
}

// Readings drawn over the running game, chosen under System Settings, Metrics Overlay.
// The picture is built on a pool thread when a reading changes; the renderer that shows
// the game only copies the finished picture (VulkanCapture.Overlay.cs). Off, it costs
// the renderer one flag check per present and nothing else runs.
public static class MetricsOverlay
{
    public const string EnabledKey = "ui_overlay_enabled", PositionKey = "ui_overlay_position";
    internal static readonly string[] Positions =
        ["Top Left", "Top Middle", "Top Right", "Left Middle", "Right Middle", "Bottom Left", "Bottom Middle", "Bottom Right"];
    // Label, setting, and whether a new installation shows it once the overlay is on.
    internal static readonly (string Label, string Key, bool Initial)[] Items =
    [
        ("FPS", "ui_overlay_fps", true),
        ("VBS", "ui_overlay_vbs", true),
        ("CPU Usage", "ui_overlay_cpu", false),
        ("RAM Usage", "ui_overlay_ram", false),
        ("GPU Usage", "ui_overlay_gpu", false),
        ("GPU Temperature", "ui_overlay_gpu_temperature", false),
        ("VRAM Usage", "ui_overlay_vram", false),
        ("Emulated Processor Speeds", "ui_overlay_processors", false)
    ];

    private static volatile bool enabled, showFps, showVbs, showProcessors;
    private static volatile int position, version;
    private static readonly HostMetrics host = new(Refresh);
    private static volatile string rates = string.Empty;
    private static volatile (string Name, double Speed, string Unit)[] processors = [];
    private static volatile VulkanCapture? surface;
    private static int surfaceWidth, surfaceHeight;
    private static int refreshPending;

    private static readonly object composing = new(), publishing = new();
    private static readonly OverlayPicture painter = new();
    private static uint[] front = [], back = [];
    private static int frontWidth, frontHeight;

    internal static bool Enabled => enabled;
    internal static int Position => position;
    // Changes whenever the screen should be drawn again.
    internal static int Version => version;

    internal static void LoadOptions()
    {
        bool On(int item) => (Settings.GetString(Items[item].Key) ?? (Items[item].Initial ? "1" : "0")) == "1";
        showFps = On(0);
        showVbs = On(1);
        showProcessors = On(7);
        position = Math.Max(0, Array.IndexOf(Positions, Settings.GetString(PositionKey)));
        enabled = Settings.GetString(EnabledKey) == "1";
        host.Select(enabled, On(2), On(3), On(4), On(5), On(6));
        if (!enabled) processors = [];
        Interlocked.Increment(ref version);
        if (enabled) Refresh();
    }

    // The title bar's text, "x FPS | y VBS"; empty once a console closes.
    internal static void SetRates(string text)
    {
        if (text.Length == 0) processors = [];
        if (rates == text) return;
        rates = text;
        if (enabled) Refresh();
    }

    // A console asks this before it works out its processors' speeds.
    public static bool WantsProcessorSpeeds => enabled && showProcessors;
    // Millions per second. Given before the same second's rates, so both appear together.
    public static void SetProcessorSpeeds(params (string Name, double Speed, string Unit)[] speeds) => processors = speeds;

    // The metrics window opened or closed.
    internal static void SetWindowShown(bool shown) => host.ShowInWindow(shown);
    // The computer's readings for a console's metrics window, each on a new line after the frame rates.
    public static string WindowLines
    {
        get
        {
            List<(string Label, string Value)> lines = [];
            host.AddLines(lines, true);
            return string.Concat(lines.Select(line => $"\n{line.Label} {line.Value}"));
        }
    }

    // Renderer thread: the renderer whose graphics card and presents the readings follow.
    internal static void AttachReadings(VulkanCapture capture) => host.Attach(capture);

    // Renderer thread: the game picture about to be shown.
    internal static void Attach(VulkanCapture capture, uint width, uint height)
    {
        if (surface == capture && surfaceWidth == (int)width && surfaceHeight == (int)height) return;
        surfaceWidth = (int)width;
        surfaceHeight = (int)height;
        surface = capture;
        Refresh();
    }

    internal static void Detach(VulkanCapture capture)
    {
        host.Detach(capture);
        if (surface == capture) surface = null;
    }

    // The side of the screen the lines are placed against.
    private static HostText.Align Side => ((position + (position >= 4 ? 1 : 0)) % 3) switch
        { 0 => HostText.Align.Left, 1 => HostText.Align.Center, _ => HostText.Align.Right };

    // Any thread. Requests made while one is waiting to run are the same request.
    private static void Refresh()
    {
        if (surface == null || Interlocked.Exchange(ref refreshPending, 1) != 0) return;
        ThreadPool.UnsafeQueueUserWorkItem(static _ => Compose(), null);
    }

    private static void Compose()
    {
        lock (composing)
        {
            Volatile.Write(ref refreshPending, 0);
            if (!enabled || surface == null) return;
            if (!painter.Paint(Lines(), surfaceWidth, surfaceHeight, Side, ref back, out int width, out int height)) return;
            lock (publishing)
            {
                (front, back) = (back, front);
                frontWidth = width;
                frontHeight = height;
                Interlocked.Increment(ref version);
            }
        }
    }

    private static List<(string Label, string Value)> Lines()
    {
        List<(string, string)> lines = [];
        foreach (string rate in rates.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int space = rate.LastIndexOf(' ');
            if (space <= 0) continue;
            string unit = rate[(space + 1)..];
            if (unit == "FPS" ? showFps : unit == "VBS" && showVbs) lines.Add((unit, rate[..space].Trim()));
        }
        host.AddLines(lines, false);
        if (showProcessors)
            foreach (var (name, speed, unit) in processors)
                lines.Add((name, speed.ToString("0.00", CultureInfo.InvariantCulture) + " " + unit));
        return lines;
    }

    // Renderer thread: never waits; a picture being published is taken at the next present.
    internal static unsafe bool TryCopy(byte* target, int capacity, ref int seen, out int width, out int height)
    {
        width = height = 0;
        if (!Monitor.TryEnter(publishing)) return false;
        try
        {
            int pixels = frontWidth * frontHeight;
            if (pixels > capacity) return false;
            front.AsSpan(0, pixels).CopyTo(new Span<uint>(target, pixels));
            width = frontWidth;
            height = frontHeight;
            seen = version;
            return true;
        }
        finally { Monitor.Exit(publishing); }
    }
}
