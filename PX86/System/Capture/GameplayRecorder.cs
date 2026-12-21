namespace PX86
{
    // Publish credentials belong to the current process only. Keep the key
    // separate from the server address, including in diagnostics.
    internal sealed class StreamDestination
    {
        internal readonly string Server, Key;
        private StreamDestination(string server, string key) => (Server, Key) = (server, key);

        internal static StreamDestination? Create(string server, string key)
        {
            if (!Uri.TryCreate(server, UriKind.Absolute, out Uri? uri) ||
                uri.Scheme is not ("rtmp" or "rtmps") || uri.Host.Length == 0 || uri.Port == 0 ||
                uri.AbsolutePath.Trim('/').Length == 0 || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 || server.Any(char.IsWhiteSpace))
                return null;
            // A stream key is one printable token; the RTMP publish name carries it.
            if (key.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(key) > 960 ||
                key.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return null;
            return new StreamDestination(uri.AbsoluteUri.TrimEnd('/'), key);
        }
    }

    // One host owns the outputs. Both consume the same Vulkan transfer and the
    // final stereo mix, even on consoles which generate PCM from native code.
    public sealed class GameplayRecorder : ICaptureSink
    {
        private readonly object sync = new();
        private readonly CaptureSession?[] outputs = new CaptureSession?[2];
        private volatile CapturePipeline? pipeline;
        internal volatile VulkanCapture? Source;
        internal volatile StreamDestination? Destination;
        internal bool Active => pipeline is { Stopping: false };
        bool ICaptureSink.NeedsKey => Volatile.Read(ref outputs[0])?.NeedsKey == true || Volatile.Read(ref outputs[1])?.NeedsKey == true;
        private volatile string notice = "";
        internal string Indicator =>
            (Volatile.Read(ref outputs[0])?.Status("REC") ?? "") +
            (Volatile.Read(ref outputs[1])?.Status("LIVE") ?? "") + notice;

        private async Task Notice(SidePanel panel, string text)
        {
            notice = text;
            panel.SignalHost();
            await Task.Delay(4000).ConfigureAwait(false);
            if (notice != text) return;
            notice = "";
            panel.SignalHost();
        }

        internal void Toggle(SidePanel panel, string console, bool stream)
        {
            int index = stream ? 1 : 0;
            lock (sync)
            {
                if (outputs[index] is CaptureSession running)
                {
                    if (!running.Open) return;
                    if (outputs[1 - index]?.Open == true) _ = running.FinishAt(GameConsole.Audio.CaptureTime);
                    else pipeline?.Stop();
                    panel.SignalHost();
                    return;
                }
                int rate = GameConsole.Audio.SampleRate;
                if (rate <= 0)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Start or resume a game before capturing.");
                    _ = Notice(panel, "Resume game first  ");
                    return;
                }
                StreamDestination? endpoint = stream ? Destination : null;
                if (stream && endpoint == null)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Set your broadcast server and stream key in System Settings > Gameplay.");
                    _ = Notice(panel, "Set server and key in Gameplay  ");
                    return;
                }
                var source = Source;
                if (source?.Available != true)
                {
                    _ = Notice(panel, "Vulkan H.264 unavailable  ");
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, "This renderer cannot capture Vulkan H.264 on the active device.");
                    return;
                }
                if (pipeline?.Stopping == true) { _ = Notice(panel, "Finishing capture  "); return; }
                notice = "";
                bool first = pipeline == null;
                if (first)
                {
                    int height = Settings.GetString("gameplay_capture_size") == "1080p" ? 1080 : 720;
                    int fps = Settings.GetString("gameplay_capture_fps") == "30" ? 30 : 60;
                    int mbps = int.TryParse(Settings.GetString("gameplay_video_mbps"), out int value) ? Math.Clamp(value, 1, 50) : 6;
                    pipeline = new(this, source, height, fps, (ulong)mbps * 1000000);
                }
                var capture = pipeline!;
                var session = new CaptureSession(console, endpoint, panel.SignalHost);
                string button = stream ? "Stream" : "Record";
                Volatile.Write(ref outputs[index], session);
                panel.SetButtonState(button, 1);
                if (first) capture.Completion = Task.Factory.StartNew(() =>
                {
                    try { capture.Run(); }
                    catch (Exception ex)
                    {
                        _ = Notice(panel, "Vulkan capture failed  ");
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "Capture failed: " + ex.Message);
                    }
                    finally
                    {
                        lock (sync)
                        {
                            foreach (var output in outputs) output?.Stop();
                            pipeline = null;
                        }
                    }
                }, TaskCreationOptions.LongRunning);
                session.Completion = Task.Factory.StartNew(() =>
                {
                    try { session.Run(capture); }
                    catch (Exception ex)
                    {
                        _ = Notice(panel, button + " failed  ");
                        ConsoleOutput.PrintLine(ConsoleColor.Red, stream ? "Stream failed. Check the server and key." :
                            "Recording failed: " + ex.Message);
                    }
                    finally
                    {
                        lock (sync)
                        {
                            Volatile.Write(ref outputs[index], null);
                            if (outputs[1 - index]?.Open != true) capture.Stop();
                            panel.SetButtonState(button, 0);
                        }
                    }
                }, TaskCreationOptions.LongRunning);
            }
        }

        void ICaptureSink.Publish(CaptureSession.Packet packet)
        {
            for (int i = 0; i < outputs.Length; i++)
                Volatile.Read(ref outputs[i])?.Push(packet);
        }

        internal void Audio(int[] samples, int read, int write, int rate, long epoch, float gain) =>
            pipeline?.Audio(samples, read, write, rate, epoch, gain);

        internal void Stop(string? error = null, bool wait = false)
        {
            Task[] tasks;
            lock (sync)
            {
                if (error != null) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
                // The pipeline finishes the last access units before closing the outputs.
                pipeline?.Stop();
                tasks = wait ? outputs.OfType<CaptureSession>().Select(o => o.Completion)
                    .Append(pipeline?.Completion ?? Task.CompletedTask).ToArray() : [];
            }
            if (wait) Task.WaitAll(tasks, TimeSpan.FromSeconds(12));
        }
    }
}
