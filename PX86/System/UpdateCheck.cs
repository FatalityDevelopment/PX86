using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PX86
{
    // Asks GitHub for the published versions of PX86 and tells about a newer one, with what changed;
    // UpdateInstall installs it. The request runs elsewhere, and its answer is one object that the
    // pages read when they draw.
    internal static partial class UpdateCheck
    {
        internal const string AutomaticKey = "update_check_automatic";
        // The version the library has already told about.
        private const string ToldKey = "update_told_version";
        private const string Releases = "https://api.github.com/repos/FatalityDevelopment/PX86/releases?per_page=30";
        private const string Downloads = "https://github.com/FatalityDevelopment/PX86/releases/download/";
        private const int NotesLimit = 6000;

        internal enum State { Idle, Checking, Current, Available, Failed }

        // Text: what changed, or why the check failed.
        internal sealed record Result(State State, string Version = "", string Text = "", string Tag = "")
        {
            internal Asset[] Assets { get; init; } = [];
        }
        // A file of the release; Hash is its SHA-256.
        internal sealed record Asset(string Name, string Url, long Size, string Hash);

        private static volatile Result latest = new(State.Idle);
        private static bool startedAutomatically;
        private static volatile bool news;
        internal static Result Latest => latest;

        internal static string RunningVersion { get; } =
            typeof(UpdateCheck).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

        internal static string Status
        {
            get
            {
                Result now = latest;
                return now.State switch
                {
                    State.Checking => "Checking for a new version.",
                    State.Current => $"PX86 {RunningVersion} is the newest version.",
                    State.Available => $"PX86 {now.Version} is available. You have {RunningVersion}.",
                    State.Failed => now.Text,
                    _ => $"You have PX86 {RunningVersion}."
                };
            }
        }

        // Once each time PX86 runs, when the library opens.
        internal static void StartAutomatic()
        {
            if (startedAutomatically || Settings.GetString(AutomaticKey) != "1") return;
            startedAutomatically = true;
            Start(true);
        }

        // PX86 was started again without the new version: the library shows why.
        internal static void StartAfterFailure()
        {
            startedAutomatically = true;
            Start(true, true);
        }

        internal static void Start(bool automatic = false, bool always = false)
        {
            if (latest.State == State.Checking) return;
            latest = new(State.Checking);
            _ = Task.Run(async () =>
            {
                Result result = await Ask().ConfigureAwait(false);
                // Nobody asked, so nobody hears that there was no connection.
                if (automatic && result.State == State.Failed) result = new(State.Idle);
                latest = result;
                if (result.State != State.Available) return;
                if (!automatic) Told(); // Settings shows it.
                else news = always || Settings.GetString(ToldKey) != result.Version;
            });
        }

        private static async Task<Result> Ask()
        {
            try
            {
                using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
                client.DefaultRequestHeaders.Add("User-Agent", "PX86");
                client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
                using HttpResponseMessage answer = await client.GetAsync(Releases).ConfigureAwait(false);
                if (answer.StatusCode == HttpStatusCode.NotFound) return new(State.Failed, Text: "No published version was found.");
                if (!answer.IsSuccessStatusCode) return new(State.Failed, Text: "GitHub is busy. Try again later.");
                return Read(await answer.Content.ReadAsStringAsync().ConfigureAwait(false), RunningVersion);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                return new(State.Failed, Text: "GitHub could not be reached. Check your internet connection.");
            }
            catch (Exception ex)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Update check failed: " + ex.GetType().Name);
                return new(State.Failed, Text: "The answer from GitHub could not be read.");
            }
        }

        // Every published version after the running one, newest first, with its notes.
        internal static Result Read(string json, string running)
        {
            if (Order(running) is not { } own) return new(State.Failed, Text: "This copy of PX86 has no version number.");
            using JsonDocument document = JsonDocument.Parse(json);
            List<((int, int, int, char) Order, string Tag, string Notes, Asset[] Assets)> newer = [];
            bool any = false;
            foreach (JsonElement release in document.RootElement.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
                string tag = release.GetProperty("tag_name").GetString() ?? "";
                if (Order(tag) is not { } order) continue;
                any = true;
                if (order.CompareTo(own) > 0) newer.Add((order, tag, Notes(release.GetProperty("body").GetString() ?? ""), Assets(release)));
            }
            if (!any) return new(State.Failed, Text: "No published version was found.");
            if (newer.Count == 0) return new(State.Current);

            newer.Sort((a, b) => b.Order.CompareTo(a.Order));
            StringBuilder text = new();
            foreach (var (_, tag, notes, _) in newer)
            {
                if (notes.Length == 0) continue;
                string part = newer.Count == 1 ? notes : $"PX86 {tag.TrimStart('v')}\n{notes}";
                if (text.Length + part.Length > NotesLimit)
                {
                    int end = part.LastIndexOf('\n', Math.Max(0, Math.Min(part.Length - 1, NotesLimit - text.Length)));
                    if (end > 0) text.Append(part, 0, end).Append("\n\n");
                    text.Append("The download page has the complete list.");
                    break;
                }
                text.Append(part).Append("\n\n");
            }
            string changes = text.ToString().TrimEnd();
            return new(State.Available, newer[0].Tag.TrimStart('v'),
                changes.Length != 0 ? changes : "The download page tells what changed.", newer[0].Tag) { Assets = newer[0].Assets };
        }

        private static Asset[] Assets(JsonElement release)
        {
            if (!release.TryGetProperty("assets", out JsonElement assets)) return [];
            List<Asset> files = [];
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string url = asset.GetProperty("browser_download_url").GetString() ?? "";
                string hash = asset.TryGetProperty("digest", out JsonElement digest) ? digest.GetString() ?? "" : "";
                long size = asset.GetProperty("size").GetInt64();
                if (size > 0 && url.StartsWith(Downloads, StringComparison.Ordinal) && hash.StartsWith("sha256:", StringComparison.Ordinal))
                    files.Add(new(asset.GetProperty("name").GetString() ?? "", url, size, hash["sha256:".Length..]));
            }
            return [.. files];
        }

        // 1.0.2a, 1.0.2b, 1.0.3a, 1.3a: the numbers count most, then the letter.
        internal static (int Major, int Minor, int Fix, char Letter)? Order(string version)
        {
            Match match = VersionPattern().Match(version);
            return match.Success && int.TryParse(match.Groups[1].Value, out int major) && int.TryParse(match.Groups[2].Value, out int minor) &&
                int.TryParse(match.Groups[3].Success ? match.Groups[3].Value : "0", out int fix)
                ? (major, minor, fix, match.Groups[4].Value[0]) : null;
        }

        // The "What's New" part of a release page as plain text; a page without one is all notes.
        internal static string Notes(string page)
        {
            string[] lines = page.Replace("\r", "").Split('\n');
            int start = Array.FindIndex(lines, line => line.StartsWith("## What's New", StringComparison.OrdinalIgnoreCase));
            int end = start < 0 ? lines.Length : Array.FindIndex(lines, start + 1, line => line.StartsWith("## ", StringComparison.Ordinal));
            StringBuilder text = new();
            foreach (string line in lines[(start + 1)..(end < 0 ? lines.Length : end)])
            {
                string plain = LinkPattern().Replace(line, "$1").Replace("**", "").Replace("`", "").TrimEnd();
                string trimmed = plain.TrimStart();
                if (trimmed.StartsWith('#')) plain = trimmed.TrimStart('#').TrimStart();
                else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                    plain = "\u2022 " + trimmed[2..].TrimStart();
                text.Append(plain).Append('\n');
            }
            return BlankLines().Replace(text.ToString(), "\n\n").Trim();
        }

        [GeneratedRegex(@"^v?([0-9]+)\.([0-9]+)(?:\.([0-9]+))?([a-z])\z")] private static partial Regex VersionPattern();
        [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)")] private static partial Regex LinkPattern();
        [GeneratedRegex(@"\n{3,}")] private static partial Regex BlankLines();

        // The library tells about each version once; Settings has it at any time.
        internal static bool HasNews => news;
        internal static void Told()
        {
            news = false;
            Settings.SetValue(ToldKey, latest.Version);
        }
    }
}
