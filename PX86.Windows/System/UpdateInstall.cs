using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace PX86
{
    // Installs the version that UpdateCheck found. This PX86 downloads it into the folder "update" beside
    // PX86.exe. The new PX86 starts from there without a window, waits until this one has closed,
    // puts its files in place and opens the installed PX86.
    internal static class UpdateInstall
    {
        internal const string Option = "-install-update", FailedOption = "-update-failed";
        private const string Ready = "ready", Go = "go";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PX86";
        private const string NotInstalled = "The update could not be installed. PX86 is unchanged.";

        internal enum State { Idle, Downloading, Installing, Ready, Failed }
        internal sealed record Progress(State State, string Text = "", int Percent = 0)
        {
            internal bool Working => State is State.Downloading or State.Installing or State.Ready;
        }

        private static volatile Progress latest = new(State.Idle);
        internal static Progress Latest => latest;

        private static CancellationTokenSource? cancel;
        private static Process? installer;

        private static string Folder => Path.Combine(AppContext.BaseDirectory, "update");
        private static bool IsRelease => ProgramFolder.Files != AppContext.BaseDirectory;

        private sealed class UpdateException(string text) : Exception(text);

        internal static void Start()
        {
            UpdateCheck.Result update = UpdateCheck.Latest;
            if (latest.Working || update.State != UpdateCheck.State.Available) return;
            latest = new(State.Downloading, $"Downloading PX86 {update.Version}");
            CancellationTokenSource source = cancel = new();
            _ = Task.Run(async () => latest = await Prepare(update, source.Token).ConfigureAwait(false));
        }

        internal static void Cancel() => cancel?.Cancel();

        private static async Task<Progress> Prepare(UpdateCheck.Result update, CancellationToken stop)
        {
            FileStream? busy = null;
            Process? started = null;
            bool ready = false;
            try
            {
                if (!IsRelease) throw new UpdateException("This PX86 was built from the source code. Only a downloaded PX86 can update itself.");
                if (OthersFrom(AppContext.BaseDirectory)) throw new UpdateException("PX86 is open more than once. Close the other one and try again.");
                bool dotnet = Directory.Exists(Path.Combine(ProgramFolder.Files, "dotnet"));
                UpdateCheck.Asset asset = Array.Find(update.Assets, a => a.Name.EndsWith(dotnet ? "-win-x64.zip" : "-win-x64-without-dotnet.zip", StringComparison.Ordinal))
                    ?? throw new UpdateException("GitHub does not have all files of this version yet. Try again later.");

                Directory.CreateDirectory(Folder);
                busy = Lock() ?? throw new UpdateException("Another PX86 is installing an update.");
                Clear();
                string zip = Path.Combine(Folder, "PX86.zip");
                await Download(asset, zip, $"Downloading PX86 {update.Version}", stop).ConfigureAwait(false);

                latest = new(State.Installing, $"Installing PX86 {update.Version}", 100);
                await ZipFile.ExtractToDirectoryAsync(zip, Folder, stop).ConfigureAwait(false);
                File.Delete(zip);

                string fresh = Path.Combine(Folder, "PX86");
                ProcessStartInfo start = new(Path.Combine(fresh, "PX86.exe"))
                {
                    WorkingDirectory = fresh, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
                };
                start.ArgumentList.Add(Option);
                start.ArgumentList.Add(Environment.ProcessId.ToString());
                started = Process.Start(start) ?? throw new UpdateException(NotInstalled);
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                string? answer = await started.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false);
                if (answer != Ready) throw new UpdateException(NotInstalled);
                stop.ThrowIfCancellationRequested();
                installer = started;
                ready = true;
                return new(State.Ready, "PX86 starts again now.", 100);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return new(State.Idle); }
            catch (UpdateException ex) { return new(State.Failed, ex.Message); }
            catch (Exception ex) when (ex is HttpRequestException or HttpIOException or OperationCanceledException)
            {
                return new(State.Failed, "The download stopped. Check your internet connection and try again.");
            }
            catch (UnauthorizedAccessException) { return new(State.Failed, "PX86 is not allowed to change its own folder."); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 0x70 or 0x27) { return new(State.Failed, "There is not enough free space on the drive."); }
            catch (Exception ex)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Update failed: " + ex.Message);
                return new(State.Failed, NotInstalled);
            }
            finally
            {
                if (!ready)
                {
                    if (started != null)
                    {
                        // Without an answer it closes by itself.
                        started.StandardInput.Close();
                        started.WaitForExit(10000);
                        started.Dispose();
                    }
                    if (busy != null) { Clear(); busy.Dispose(); TryRemove(Folder); }
                }
            }
        }

        private static async Task Download(UpdateCheck.Asset asset, string file, string text, CancellationToken stop)
        {
            using HttpClient client = new() { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.Add("User-Agent", "PX86");
            // The limit counts from the last data that came.
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            TimeSpan silence = TimeSpan.FromSeconds(30);
            limit.CancelAfter(silence);
            using HttpResponseMessage answer = await client.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            answer.EnsureSuccessStatusCode();
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using Stream from = await answer.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            await using FileStream to = File.Create(file);
            byte[] buffer = new byte[1 << 17];
            long done = 0;
            for (int count; (count = await from.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) != 0;)
            {
                limit.CancelAfter(silence);
                if ((done += count) > asset.Size) break;
                hash.AppendData(buffer, 0, count);
                await to.WriteAsync(buffer.AsMemory(0, count), limit.Token).ConfigureAwait(false);
                int percent = (int)(done * 100 / asset.Size);
                if (percent != latest.Percent) latest = new(State.Downloading, text, percent);
            }
            if (done != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Hash, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("The download is not complete or was changed. Try again.");
        }

        // The last thing this PX86 does. False: the installer is gone.
        internal static bool Finish()
        {
            if (latest.State != State.Ready || installer == null) return false;
            try
            {
                if (installer.HasExited) return false;
                installer.StandardInput.WriteLine(Go);
                installer.StandardInput.Flush();
                return true;
            }
            catch (IOException) { return false; }
        }

        internal static void ReportFailure() => latest = new(State.Failed, NotInstalled);

        // What an update left behind, when PX86 starts.
        internal static void CleanUp()
        {
            if (!IsRelease || !Directory.Exists(Folder)) return;
            _ = Task.Run(() =>
            {
                try
                {
                    string fresh = Path.Combine(Folder, "PX86", "PX86.exe");
                    foreach (Process process in Process.GetProcessesByName("PX86"))
                        using (process)
                            if (IsFrom(process, fresh)) process.WaitForExit(10000);
                    using (FileStream? busy = Lock())
                    {
                        if (busy == null) return;
                        Clear();
                    }
                    TryRemove(Folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            });
        }

        private static string LockFile => Path.Combine(Folder, "busy");
        private static FileStream? Lock()
        {
            try { return new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return null; }
        }

        private static void Clear()
        {
            foreach (string folder in Directory.GetDirectories(Folder)) TryRemove(folder);
            foreach (string file in Directory.GetFiles(Folder))
                if (file != LockFile)
                    try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryRemove(string folder)
        {
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static bool IsFrom(Process process, string file)
        {
            try { return string.Equals(process.MainModule?.FileName, file, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        }

        private static bool OthersFrom(string folder)
        {
            bool found = false;
            foreach (Process process in Process.GetProcessesByName("PX86"))
                using (process) found |= process.Id != Environment.ProcessId && IsFrom(process, Path.Combine(folder, "PX86.exe"));
            return found;
        }

        // From here on: the new PX86, in update\PX86.
        internal static int Install(string[] args)
        {
            string from = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            string? update = Path.GetDirectoryName(from), folder = Path.GetDirectoryName(update);
            if (!IsRelease || folder == null || Path.GetFileName(update) != "update" || args.Length != 2 || !int.TryParse(args[1], out int id) ||
                !File.Exists(Path.Combine(folder, "app", "PX86.dll"))) return 2;
            string fresh = Path.Combine(update!, "new"), old = Path.Combine(update!, "old");
            try
            {
                using Process running = Process.GetProcessById(id);
                Gather(from, fresh, Path.Combine(folder, "app"));
                Console.Out.WriteLine(Ready);
                Console.Out.Flush();
                if (Console.In.ReadLine() != Go) return 1;
                if (!running.WaitForExit(120000)) return 1;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return 1; }

            bool installed = Replace(folder, fresh, old);
            if (installed) Registered(folder);
            ProcessStartInfo start = new(Path.Combine(folder, "PX86.exe")) { WorkingDirectory = folder, UseShellExecute = true };
            if (!installed) start.ArgumentList.Add(FailedOption);
            Process.Start(start)?.Dispose();
            return installed ? 0 : 1;
        }

        // Everything as it will be, before anything present is touched.
        private static void Gather(string from, string fresh, string app)
        {
            foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetRelativePath(from, file);
                // Consoles that were removed stay removed.
                if (Path.GetDirectoryName(name) == "app" && File.Exists(Path.Combine(app, "removed", Path.GetFileName(name))) &&
                    !File.Exists(Path.Combine(app, Path.GetFileName(name)))) name = Path.Combine("app", "removed", Path.GetFileName(name));
                string target = Path.Combine(fresh, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }
            string uninstall = Path.Combine(app, "Uninstall.exe");
            if (File.Exists(uninstall)) File.Copy(uninstall, Path.Combine(fresh, "app", "Uninstall.exe"), true);
        }

        private static bool Replace(string folder, string fresh, string old)
        {
            List<(string From, string To)> done = [];
            try
            {
                List<string> names = ["app"];
                foreach (string file in Directory.EnumerateFiles(fresh, "*", SearchOption.AllDirectories))
                {
                    string name = Path.GetRelativePath(fresh, file);
                    if (!name.StartsWith("app" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) names.Add(name);
                }
                foreach (string name in names)
                {
                    string place = Path.Combine(folder, name);
                    if (Path.Exists(place)) Move(place, Path.Combine(old, name));
                    Move(Path.Combine(fresh, name), place);
                }
                // Shaders that are compiled already
                string cache = Path.Combine(old, "app", "vk_shader_cache");
                if (Directory.Exists(cache))
                    try { Directory.Move(cache, Path.Combine(folder, "app", "vk_shader_cache")); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                for (int i = done.Count - 1; i >= 0; i--)
                    try { MoveOnce(done[i].To, done[i].From); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return false;
            }

            // A virus scanner can hold a file for a moment.
            void Move(string from, string to)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Stopwatch time = Stopwatch.StartNew();
                while (true)
                    try { MoveOnce(from, to); done.Add((from, to)); return; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && time.ElapsedMilliseconds < 15000) 
                    {
                        long next = time.ElapsedMilliseconds + 100;
                        while (time.ElapsedMilliseconds < next) Thread.SpinWait(64);
                    }
            }
            static void MoveOnce(string from, string to)
            {
                if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
            }
        }

        // The version in the Windows list of apps, when Setup installed this copy.
        private static void Registered(string folder)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallKey, true);
                if (key?.GetValue("InstallLocation") is string place && string.Equals(Path.TrimEndingDirectorySeparator(place), folder, StringComparison.OrdinalIgnoreCase))
                    key.SetValue("DisplayVersion", UpdateCheck.RunningVersion);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }
}
