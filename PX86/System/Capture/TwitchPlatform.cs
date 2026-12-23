using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace PX86;

// Twitch through its public API. Sign-in is the device flow for public clients: the
// browser approves PX86, and no client secret exists. Refresh tokens work once, so each
// new one is saved before the access token is used.
internal sealed class TwitchPlatform : StreamPlatform
{
    // PX86's application at dev.twitch.tv (client type Public). Not a secret.
    internal static string ClientId = "rlqbo0bne3fyrqi0hr9auy66tlkgyd";
    internal static string AuthServer = "https://id.twitch.tv/oauth2/", ApiServer = "https://api.twitch.tv/helix/";
    private const string Ingest = "rtmps://ingest.global-contribute.live-video.net/app";
    private const string Scopes = "channel:manage:broadcast channel:read:stream_key";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim refreshing = new(1, 1);
    private volatile string access = "", account = "";
    private string userId = "";

    internal override string Name => "Twitch";
    internal override int TitleLimit => 140;
    internal override int TagCount => 10;
    internal override int TagLength => 25;
    internal override bool CanSignIn => ClientId.Length != 0;
    internal override string Account => account;

    internal override async Task<bool> Restore(CancellationToken cancellation)
    {
        if (SignedIn) return true;
        if (!CanSignIn || !await Refresh(access, cancellation).ConfigureAwait(false)) return false;
        await Identify(cancellation).ConfigureAwait(false);
        return true;
    }

    internal override async Task<StreamSignIn> SignIn(CancellationToken cancellation)
    {
        using var reply = await Post("device", cancellation, ("client_id", ClientId), ("scopes", Scopes)).ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode) throw new StreamPlatformException("Twitch refused the login request.");
        using var json = await Read(reply, cancellation).ConfigureAwait(false);
        string device = Text(json.RootElement, "device_code"), url = Text(json.RootElement, "verification_uri");
        int interval = Math.Clamp(json.RootElement.GetProperty("interval").GetInt32(), 1, 30);
        int lifetime = Math.Clamp(json.RootElement.GetProperty("expires_in").GetInt32(), 1, 3600);
        // Only ever hand Twitch's own page to the browser.
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? page) || page.Scheme != "https" ||
            page.Host != "twitch.tv" && !page.Host.EndsWith(".twitch.tv", StringComparison.Ordinal))
            throw new StreamPlatformException("Twitch sent an unexpected login page.");
        return new StreamSignIn(page.AbsoluteUri, Text(json.RootElement, "user_code"),
            token => WaitForApproval(device, interval, lifetime, token));
    }

    private async Task WaitForApproval(string device, int interval, int lifetime, CancellationToken cancellation)
    {
        for (int waited = 0; waited < lifetime; waited += interval)
        {
            await Task.Delay(interval * 1000, cancellation).ConfigureAwait(false);
            using var reply = await Post("token", cancellation, ("client_id", ClientId), ("scopes", Scopes), ("device_code", device),
                ("grant_type", "urn:ietf:params:oauth:grant-type:device_code")).ConfigureAwait(false);
            using var json = await Read(reply, cancellation).ConfigureAwait(false);
            if (reply.IsSuccessStatusCode)
            {
                Accept(json.RootElement);
                await Identify(cancellation).ConfigureAwait(false);
                return;
            }
            string message = Text(json.RootElement, "message");
            if (message == "slow_down") interval += 5;
            else if (message != "authorization_pending") throw new StreamPlatformException("The Twitch login was not approved.");
        }
        throw new StreamPlatformException("The Twitch login code expired.");
    }

    internal override async Task SignOut()
    {
        string token = access;
        Forget();
        if (token.Length == 0) return;
        try { (await Post("revoke", default, ("client_id", ClientId), ("token", token)).ConfigureAwait(false)).Dispose(); }
        catch (StreamPlatformException) { } // Signed out here either way.
    }

    internal override async Task<StreamChannel> CurrentChannel(CancellationToken cancellation)
    {
        using var json = await Call(HttpMethod.Get, "channels?broadcaster_id=" + Uri.EscapeDataString(userId), null, cancellation).ConfigureAwait(false);
        JsonElement data = json!.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0) return new StreamChannel("", []);
        string[] tags = data[0].TryGetProperty("tags", out JsonElement list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(t => t.GetString() ?? "").Where(t => t.Length != 0).ToArray() : [];
        return new StreamChannel(Text(data[0], "title"), tags);
    }

    internal override async Task<StreamCategory[]> FindCategories(string text, CancellationToken cancellation)
    {
        text = SearchText(text);
        if (text.Length == 0) return [];
        List<StreamCategory> found = [];
        // An exact name always leads; the search can rank it below its sequels.
        foreach (string path in new[] { "games?name=", "search/categories?first=20&query=" })
        {
            using var json = await Call(HttpMethod.Get, path + Uri.EscapeDataString(text), null, cancellation).ConfigureAwait(false);
            foreach (JsonElement item in json!.RootElement.GetProperty("data").EnumerateArray())
            {
                StreamCategory category = new(Text(item, "id"), Text(item, "name"));
                if (category.Id.Length != 0 && !found.Contains(category)) found.Add(category);
            }
        }
        string key = MatchKey(text);
        return found.OrderBy(c => MatchKey(c.Name) == key ? 0 : 1).ToArray();
    }

    internal override async Task<StreamDestination> Prepare(string title, StreamCategory category, string[] tags, CancellationToken cancellation)
    {
        string channel = "?broadcaster_id=" + Uri.EscapeDataString(userId);
        (await Call(HttpMethod.Patch, "channels" + channel, new { game_id = category.Id, title, tags }, cancellation).ConfigureAwait(false))?.Dispose();
        using var json = await Call(HttpMethod.Get, "streams/key" + channel, null, cancellation).ConfigureAwait(false);
        JsonElement data = json!.RootElement.GetProperty("data");
        string key = data.GetArrayLength() == 0 ? "" : Text(data[0], "stream_key");
        return StreamDestination.Create(Ingest, key) ?? throw new StreamPlatformException("Twitch did not give a stream key.");
    }

    internal override async Task SetGame(StreamCategory category, string[] tags, CancellationToken cancellation) =>
        (await Call(HttpMethod.Patch, "channels?broadcaster_id=" + Uri.EscapeDataString(userId),
            new { game_id = category.Id, tags }, cancellation).ConfigureAwait(false))?.Dispose();

    // The channel this token belongs to, and proof that it has what streaming needs.
    private async Task Identify(CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AuthServer + "validate");
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", access);
        using var reply = await Send(request, cancellation).ConfigureAwait(false);
        using var json = await Read(reply, cancellation).ConfigureAwait(false);
        string[] granted = json.RootElement.TryGetProperty("scopes", out JsonElement scopes) && scopes.ValueKind == JsonValueKind.Array
            ? scopes.EnumerateArray().Select(s => s.GetString() ?? "").ToArray() : [];
        if (!reply.IsSuccessStatusCode || Scopes.Split(' ').Except(granted).Any())
        {
            Forget();
            throw new StreamPlatformException("The Twitch login is missing a permission. Log in again.");
        }
        userId = Text(json.RootElement, "user_id");
        account = Text(json.RootElement, "login");
    }

    private void Accept(JsonElement tokens)
    {
        SaveToken(Text(tokens, "refresh_token"));
        access = Text(tokens, "access_token");
    }

    private void Forget()
    {
        access = account = userId = "";
        DeleteToken();
    }

    // A second caller whose token was replaced meanwhile uses the new one: the saved
    // refresh token must never be sent twice.
    private async Task<bool> Refresh(string expired, CancellationToken cancellation)
    {
        await refreshing.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (access != expired) return access.Length != 0;
            string? saved = LoadToken();
            if (saved == null) return false;
            // Not cancellable: closing the window must not lose the replacement token.
            using var reply = await Post("token", default, ("client_id", ClientId), ("grant_type", "refresh_token"),
                ("refresh_token", saved)).ConfigureAwait(false);
            if (reply.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) { Forget(); return false; }
            if (!reply.IsSuccessStatusCode) throw new StreamPlatformException("Twitch is not answering. Try again.");
            using var json = await Read(reply, default).ConfigureAwait(false);
            Accept(json.RootElement);
            return true;
        }
        finally { refreshing.Release(); }
    }

    private async Task<JsonDocument?> Call(HttpMethod method, string path, object? body, CancellationToken cancellation)
    {
        for (bool retried = false; ; retried = true)
        {
            string token = access;
            using var request = new HttpRequestMessage(method, ApiServer + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("Client-Id", ClientId);
            if (body != null) request.Content = JsonContent.Create(body);
            using var reply = await Send(request, cancellation).ConfigureAwait(false);
            if (reply.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (!retried && await Refresh(token, cancellation).ConfigureAwait(false)) continue;
                Forget();
                throw new StreamPlatformException("Your Twitch login ended. Log in again.");
            }
            if (reply.StatusCode == HttpStatusCode.NoContent) return null;
            JsonDocument json = await Read(reply, cancellation).ConfigureAwait(false);
            if (reply.IsSuccessStatusCode) return json;
            string message = Text(json.RootElement, "message");
            json.Dispose();
            throw new StreamPlatformException("Twitch: " + (message.Length == 0 ? "error " + (int)reply.StatusCode : message));
        }
    }

    private static Task<HttpResponseMessage> Post(string path, CancellationToken cancellation, params (string Name, string Value)[] fields) =>
        Send(new HttpRequestMessage(HttpMethod.Post, AuthServer + path)
            { Content = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value))) }, cancellation);

    private static async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken cancellation)
    {
        try { return await Http.SendAsync(request, cancellation).ConfigureAwait(false); }
        catch (HttpRequestException) { throw new StreamPlatformException("Could not reach Twitch."); }
        catch (TaskCanceledException) when (!cancellation.IsCancellationRequested) { throw new StreamPlatformException("Twitch did not answer in time."); }
    }

    private static async Task<JsonDocument> Read(HttpResponseMessage reply, CancellationToken cancellation)
    {
        try { return JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false)); }
        catch (JsonException) { throw new StreamPlatformException("Twitch sent an unreadable answer."); }
    }

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
