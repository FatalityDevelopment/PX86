using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PX86;

// A game or category as the platform names it. An empty Id clears the category.
internal readonly record struct StreamCategory(string Id, string Name);

// What the channel shows now.
internal readonly record struct StreamChannel(string Title, string[] Tags);

// What the browser needs to approve PX86: the page to open and the code it shows.
internal sealed record StreamSignIn(string Url, string UserCode, Func<CancellationToken, Task> Completed);

// An error whose text is written for the user.
internal sealed class StreamPlatformException(string message) : Exception(message);

// A streaming site, driven through its own API: sign-in, title, game and publish address.
// Add a site by deriving from this and listing it in All.
internal abstract class StreamPlatform
{
    internal const string SettingKey = "gameplay_stream_platform";
    internal static readonly StreamPlatform[] All = [new TwitchPlatform()];
    internal static string[] Names => All.Select(p => p.Name).ToArray();
    internal static StreamPlatform Selected => Named(Settings.GetString(SettingKey));
    internal static StreamPlatform Named(string? name) => Array.Find(All, p => p.Name == name) ?? All[0];

    // Unticked, a login lasts until PX86 closes and is never written to disk.
    internal const string SaveLoginKey = "gameplay_stream_save_login";
    private static bool SaveLogin => Settings.GetString(SaveLoginKey) != "0";
    private readonly object tokenLock = new();
    private string? currentToken;

    internal abstract string Name { get; }
    internal abstract int TitleLimit { get; }
    internal abstract int TagCount { get; }
    internal abstract int TagLength { get; }
    // False while this build has no application ID for the site.
    internal abstract bool CanSignIn { get; }
    // The signed-in channel, empty when signed out.
    internal abstract string Account { get; }
    internal bool SignedIn => Account.Length != 0;

    // Continues a saved sign-in. False when there is none or the site ended it.
    internal abstract Task<bool> Restore(CancellationToken cancellation);
    internal abstract Task<StreamSignIn> SignIn(CancellationToken cancellation);
    internal abstract Task SignOut();
    internal abstract Task<StreamChannel> CurrentChannel(CancellationToken cancellation);
    internal abstract Task<StreamCategory[]> FindCategories(string text, CancellationToken cancellation);
    // Sets the title, game and tags, then gives the address to publish to.
    internal abstract Task<StreamDestination> Prepare(string title, StreamCategory category, string[] tags, CancellationToken cancellation);

    // The game changed during the stream. The title stays as it is.
    internal abstract Task SetGame(StreamCategory category, string[] tags, CancellationToken cancellation);

    private static int gameChanges;
    internal static void GameStarted(string game, Consoles console) => ChangeGame(async platform =>
    {
        StreamCategory[] found = await platform.FindCategories(game, default).ConfigureAwait(false);
        StreamCategory category = found.Length != 0 && MatchKey(found[0].Name) == MatchKey(game) ? found[0] : new StreamCategory("", "");
        return (category, FixedTags(console));
    });

    // Back in the library: no game or console is shown.
    internal static void GameStopped() => ChangeGame(_ => Task.FromResult((new StreamCategory("", ""), OwnTags)));

    private static readonly SemaphoreSlim changing = new(1);
    private static void ChangeGame(Func<StreamPlatform, Task<(StreamCategory Category, string[] Tags)>> read)
    {
        if (!GameConsole.Recorder.Streaming) return;
        StreamPlatform platform = Selected;
        int change = Interlocked.Increment(ref gameChanges);
        _ = Task.Run(async () =>
        {
            // One at a time, so the latest change is also the last one sent.
            await changing.WaitAsync().ConfigureAwait(false);
            try
            {
                if (change != Volatile.Read(ref gameChanges)) return;
                var (category, own) = await read(platform).ConfigureAwait(false);
                // The extra tags stay; the previous console's does not.
                string[] extra = ExtraTags(GameConsole.ActiveType, (await platform.CurrentChannel(default).ConfigureAwait(false)).Tags);
                string[] tags = [.. own.Concat(extra).Take(platform.TagCount)];
                if (change == Volatile.Read(ref gameChanges)) await platform.SetGame(category, tags, default).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, platform.Name + " still shows the previous game: " +
                    (ex is StreamPlatformException ? ex.Message : ex.GetType().Name));
            }
            finally { changing.Release(); }
        });
    }

    private static readonly string[] OwnTags = ["PX86", "Emulator"];
    private static string ConsoleTag(Consoles console) => console switch
    {
        Consoles.GBA => "GBA", Consoles.Sega => "Genesis", _ => console.ToString()
    };

    // Every stream carries these, in this order.
    internal static string[] FixedTags(Consoles console) => [.. OwnTags, ConsoleTag(console)];

    // The channel's other tags. With PX86's tag there, a console tag is the one it set for
    // an earlier stream.
    internal static string[] ExtraTags(Consoles console, string[] current) =>
        current.Except(current.Contains(OwnTags[0], StringComparer.OrdinalIgnoreCase)
            ? [.. OwnTags, .. Enum.GetValues<Consoles>().Select(ConsoleTag)] : FixedTags(console), StringComparer.OrdinalIgnoreCase).ToArray();

    // The fixed tags, then the extra ones as typed: separated by spaces or commas, with or without a #.
    internal string[] AllTags(Consoles console, string extra)
    {
        string[] own = FixedTags(console);
        string[] tags = extra.Split([' ', ',', '#'], StringSplitOptions.RemoveEmptyEntries)
            .Except(own, StringComparer.OrdinalIgnoreCase).ToArray();
        int room = TagCount - own.Length;
        if (tags.Length > room) throw new StreamPlatformException($"{Name} has room for {room} extra tags; you have {tags.Length}.");
        foreach (string tag in tags)
        {
            if (!tag.All(char.IsLetterOrDigit)) throw new StreamPlatformException($"The tag \"{tag}\" can only have letters and numbers.");
            if (tag.Length > TagLength) throw new StreamPlatformException($"The tag \"{tag}\" is longer than {TagLength} characters.");
        }
        return [.. own, .. tags];
    }

    // "Legend of Zelda, The - Phantom Hourglass (USA) [!]" -> "The Legend of Zelda Phantom Hourglass"
    internal static string SearchText(string title)
    {
        StringBuilder text = new();
        int depth = 0;
        foreach (char c in title)
        {
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') { if (depth > 0) depth--; }
            else if (depth == 0) text.Append(c);
        }
        string[] parts = text.ToString().Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
            foreach (string article in new[] { "The", "A", "An" })
                if (parts[i].EndsWith(", " + article, StringComparison.OrdinalIgnoreCase))
                {
                    parts[i] = article + " " + parts[i][..^(article.Length + 2)];
                    break;
                }
        return string.Join(' ', parts);
    }

    // Letters and digits only, so punctuation and accents never decide a match.
    internal static string MatchKey(string name)
    {
        StringBuilder key = new();
        foreach (char c in SearchText(name).Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) key.Append(char.ToLowerInvariant(c));
        return key.ToString();
    }

    // Brings the saved logins in line with a changed Save Login setting.
    internal static void ApplySaveLogin()
    {
        foreach (StreamPlatform platform in All)
            lock (platform.tokenLock)
                if (!SaveLogin) platform.DeleteTokenFile();
                else if (platform.currentToken != null) platform.WriteTokenFile(platform.currentToken);
    }

    // Saved logins are encrypted for this Windows account only.
    private string TokenPath => Path.Combine(AppContext.BaseDirectory, "Devices", "System", Name + ".auth");

    protected string? LoadToken()
    {
        lock (tokenLock) return currentToken ?? (SaveLogin ? ReadTokenFile() : null);
    }

    protected void SaveToken(string token)
    {
        lock (tokenLock)
        {
            currentToken = token;
            if (SaveLogin) WriteTokenFile(token);
        }
    }

    protected void DeleteToken()
    {
        lock (tokenLock)
        {
            currentToken = null;
            DeleteTokenFile();
        }
    }

    private string? ReadTokenFile()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            byte[] plain = Protect(File.ReadAllBytes(TokenPath), false);
            string token = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return token.Length == 0 ? null : token;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { return null; }
    }

    private void WriteTokenFile(string token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
            byte[] plain = Encoding.UTF8.GetBytes(token);
            File.WriteAllBytes(TokenPath, Protect(plain, true));
            CryptographicOperations.ZeroMemory(plain);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, Name + " login could not be saved; log in again next time.");
        }
    }

    private void DeleteTokenFile()
    {
        try { File.Delete(TokenPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    private static unsafe byte[] Protect(byte[] input, bool encrypt)
    {
        fixed (byte* bytes = input)
        {
            Blob source = new() { Size = input.Length, Data = (IntPtr)bytes };
            const uint NoPrompt = 1; // CRYPTPROTECT_UI_FORBIDDEN
            if (!(encrypt ? CryptProtectData(ref source, null, 0, 0, 0, NoPrompt, out Blob result)
                : CryptUnprotectData(ref source, 0, 0, 0, 0, NoPrompt, out result)))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            byte[] output = new byte[result.Size];
            Marshal.Copy(result.Data, output, 0, result.Size);
            new Span<byte>((void*)result.Data, result.Size).Clear();
            LocalFree(result.Data);
            return output;
        }
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
