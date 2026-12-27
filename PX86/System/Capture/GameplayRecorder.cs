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

    // One host owns the outputs. A recording follows its game. A stream outlives it: it shows the
    // game, the menus or PX86's own screen, and changes between them without disconnecting.
    public sealed class GameplayRecorder : ICaptureSink
    {
        internal const string ShowLibraryKey = "gameplay_stream_show_library", EndWithGameKey = "gameplay_stream_end_with_game";
        internal enum View { Game, Library, Screen }
        private readonly object sync = new();
        private readonly CapturePipeline?[] pipelines = new CapturePipeline?[3];
        private volatile CaptureSession? recording, stream;
        private (int Height, int Fps, ulong Bitrate) format;
        private VulkanCapture? refused;
        private volatile bool paused, showLibrary, endWithGame;
        private volatile string notice = "";
        // The running game's renderer, and the menus'.
        internal volatile VulkanCapture? Source, Library;
        // Where the game's cursor is over the host window (any thread).
        internal Func<CaptureCursor>? Cursor;
        // The host window: the caption and the side panel show these states.
        internal Action? Changed;

        internal bool Recording => recording != null;
        internal bool Streaming => stream != null;
        internal bool Paused => stream != null && paused;
        internal View Showing { get; private set; }
        internal bool Active => Volatile.Read(ref pipelines[(int)View.Game]) is { Stopping: false };
        internal string Indicator => (recording?.Status("REC") ?? "") + (stream?.Status(paused ? "PAUSED" : "LIVE") ?? "") + notice;

        bool ICaptureSink.NeedsKey(CapturePipeline from) => recording?.NeedsKey(from) == true || stream?.NeedsKey(from) == true;
        void ICaptureSink.Publish(CaptureSession.Packet packet, CapturePipeline from)
        {
            recording?.Push(packet, from);
            stream?.Push(packet, from);
        }
        bool ICaptureSink.Shows(CapturePipeline from)
        {
            Route();
            return stream?.Uses(from) == true;
        }

        internal void LoadOptions()
        {
            endWithGame = Settings.GetString(EndWithGameKey) == "1";
            showLibrary = !endWithGame && Settings.GetString(ShowLibraryKey) == "1";
        }

        private async Task Notice(string text)
        {
            notice = text;
            Changed?.Invoke();
            await Task.Delay(4000).ConfigureAwait(false);
            if (notice != text) return;
            notice = "";
            Changed?.Invoke();
        }

        // Says why not on the caption when the game cannot be captured now.
        internal bool CanStart()
        {
            if (GameConsole.Audio.SampleRate <= 0)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Start or resume a game before capturing.");
                _ = Notice("Resume game first  ");
                return false;
            }
            if (Source?.Available != true)
            {
                _ = Notice("Vulkan H.264 unavailable  ");
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, "This renderer cannot capture Vulkan H.264 on the active device.");
                return false;
            }
            return true;
        }

        // A stream that ends with its game cannot start without one.
        internal bool CanStartFromLibrary => !endWithGame && Library?.Available == true;

        // The library offers Go Live only when a stream may show it. A running stream keeps
        // its button there: that is where it is ended.
        internal bool OfferedInLibrary => Streaming || showLibrary;

        private CapturePipeline Start(View view, VulkanCapture? source)
        {
            if (pipelines.All(p => p == null))
                format = (Settings.GetString("gameplay_capture_size") == "1080p" ? 1080 : 720,
                    Settings.GetString("gameplay_capture_fps") == "30" ? 30 : 60,
                    (ulong)(int.TryParse(Settings.GetString("gameplay_video_mbps"), out int value) ? Math.Clamp(value, 1, 50) : 6) * 1000000);
            var pipeline = new CapturePipeline(this, source, format.Height, format.Fps, format.Bitrate, view == View.Screen ? new StreamScreen() : null, view == View.Game);
            Volatile.Write(ref pipelines[(int)view], pipeline);
            pipeline.Completion = Task.Factory.StartNew(() =>
            {
                try { pipeline.Run(); }
                catch (Exception ex)
                {
                    lock (sync) refused = source;
                    _ = Notice("Vulkan capture failed  ");
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Capture failed: " + ex.Message);
                }
                finally
                {
                    lock (sync)
                    {
                        Volatile.Write(ref pipelines[(int)view], null);
                        if (view == View.Game) recording?.Stop();
                        else if (view == View.Screen) stream?.Stop();
                    }
                }
            }, TaskCreationOptions.LongRunning);
            return pipeline;
        }

        private void Run(CaptureSession session, CapturePipeline config, string failure, Action closed) =>
            session.Completion = Task.Factory.StartNew(() =>
            {
                try { session.Run(config); }
                catch (Exception ex)
                {
                    _ = Notice(failure + " failed  ");
                    ConsoleOutput.PrintLine(ConsoleColor.Red, failure == "Stream" ? "Stream failed: the platform closed or refused the connection." :
                        "Recording failed: " + ex.Message);
                }
                finally
                {
                    lock (sync) closed();
                    Changed?.Invoke();
                }
            }, TaskCreationOptions.LongRunning);

        internal void ToggleRecording(string console)
        {
            lock (sync)
            {
                CapturePipeline? game = pipelines[(int)View.Game];
                if (recording is CaptureSession running)
                {
                    if (!running.Open) return;
                    if (game != null && stream?.Uses(game) == true) _ = running.FinishAt(GameConsole.Audio.CaptureTime);
                    else game?.Stop();
                }
                else
                {
                    if (!CanStart()) return;
                    if (game?.Stopping == true) { _ = Notice("Finishing capture  "); return; }
                    notice = "";
                    game ??= Start(View.Game, Source);
                    var session = new CaptureSession(console, null, () => Changed?.Invoke());
                    session.Follow(game);
                    recording = session;
                    Run(session, game, "Record", () =>
                    {
                        recording = null;
                        if (stream == null) pipelines[(int)View.Game]?.Stop();
                    });
                }
            }
            Changed?.Invoke();
        }

        internal void StartStream(StreamDestination destination)
        {
            lock (sync)
            {
                if (stream != null) return;
                if (pipelines[(int)View.Screen] != null) { _ = Notice("Finishing capture  "); return; }
                LoadOptions();
                notice = "";
                paused = false;
                refused = null;
                // PX86's screen stays ready for the whole stream: it covers every gap.
                CapturePipeline screen = Start(View.Screen, null);
                var session = new CaptureSession("", destination, () => Changed?.Invoke());
                stream = session;
                Route();
                Run(session, screen, "Stream", () => { stream = null; Route(); });
            }
            Changed?.Invoke();
        }

        internal void SetPaused(bool value)
        {
            lock (sync)
            {
                if (stream == null) return;
                paused = value;
                Route();
            }
            Changed?.Invoke();
        }

        internal void EndStream()
        {
            lock (sync) stream?.Stop();
            Changed?.Invoke();
        }

        private bool Usable(VulkanCapture? source, int within) => source != null && source != refused && source.Presenting(within);

        // Points the stream at what viewers should see now. PX86's screen runs this while a
        // stream is open; it also stops what is no longer shown.
        private void Route()
        {
            lock (sync)
            {
                CapturePipeline? game = pipelines[(int)View.Game], library = pipelines[(int)View.Library], screen = pipelines[(int)View.Screen];
                if (stream is not { Open: true } live)
                {
                    library?.Stop();
                    screen?.Stop();
                    if (recording == null) game?.Stop();
                    return;
                }
                CapturePipeline? shown = null;
                View view = View.Screen;
                if (paused) { }
                else if (GameConsole.Audio.SampleRate > 0)
                {
                    if (Usable(Source, 2000)) (view, shown) = (View.Game, game ??= Start(View.Game, Source));
                }
                else if (showLibrary && Usable(Library, 1000)) (view, shown) = (View.Library, library ??= Start(View.Library, Library));
                if (shown == null || shown.Stopping) (view, shown) = (View.Screen, screen);
                if (shown == null) return;
                live.Follow(shown);
                Showing = view;
                if (library != null && !live.Uses(library)) library.Stop();
                if (game != null && recording == null && !live.Uses(game)) game.Stop();
            }
        }

        internal void Audio(int[] samples, int read, int write, int rate, long epoch, float gain) =>
            Volatile.Read(ref pipelines[(int)View.Game])?.Audio(samples, read, write, rate, epoch, gain);

        // The game paused or stopped. Its recording ends there; a stream goes on without it.
        // A restart does not come here (AudioSystem.Restarting).
        internal void GameHalted()
        {
            lock (sync) pipelines[(int)View.Game]?.Stop();
        }

        // Back in the menus.
        internal void GameEnded()
        {
            LoadOptions();
            if (endWithGame) EndStream();
            else StreamPlatform.GameStopped();
        }

        internal void StopAll()
        {
            Task[] tasks;
            lock (sync)
            {
                stream?.Stop();
                foreach (var pipeline in pipelines) pipeline?.Stop();
                tasks = [.. new[] { recording?.Completion, stream?.Completion }.Concat(pipelines.Select(p => p?.Completion)).OfType<Task>()];
            }
            Task.WaitAll(tasks, TimeSpan.FromSeconds(12));
        }
    }
}
