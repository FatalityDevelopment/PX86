using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.IO.Compression;
using System.Linq;
using System.Net.Http.Json;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PX86.GameDatabase
{
    public static partial class GameDB
    {
        // PX86 GameDB API uses direct HTTP on port 86. Discord artwork uses
        // its separate public HTTPS hostname through Nginx on port 443.
        // PX86_GAMEDB_URL can override this API endpoint.
        private static readonly HttpClient Client = new()
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("PX86_GAMEDB_URL") ?? "http://gamedb.fatalitygaming.net:86/"),
            Timeout = TimeSpan.FromSeconds(75)
        };

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private const int MaximumArtworkSize = 8 * 1024 * 1024;
        private const int MaximumBatchBytes = 128 * 1024 * 1024;
        private const int MaximumBatchRequestBytes = 256 * 1024;

        private sealed class ServerGame
        {
            public long Id { get; set; }
            public string Console { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string Serial { get; set; } = string.Empty;
            public string Region { get; set; } = string.Empty;
            public bool HasArtwork { get; set; }
            public long ArtworkId { get; set; }
            public string MatchType { get; set; } = string.Empty;
            public bool Modded { get; set; }
        }

        private sealed class ServerBatchMatch
        {
            public int Index { get; set; }
            public ServerGame? Game { get; set; }
            public string? ArtworkFile { get; set; }
        }

        private static string ConsoleName(byte? consoleType)
        {
            if (!consoleType.HasValue) return string.Empty;
            return (Consoles)consoleType.Value switch
            {
                Consoles.PS1 => "PS1", Consoles.PS2 => "PS2", Consoles.Xbox => "XBOX",
                Consoles.GameCube => "GC", Consoles.GameBoy => "GB", Consoles.GameBoyColor => "GBC", Consoles.GBA => "GBA",
                Consoles.SNES => "SNES", Consoles.NES => "NES", Consoles.N64 => "N64", Consoles.NDS => "NDS", Consoles.Sega => "GENESIS",
                Consoles.Saturn => "SATURN", Consoles.Dreamcast => "DREAMCAST",
                _ => string.Empty
            };
        }

        private static string GameConsoleName(GameInfo game) => game.Console.Length > 0 ? game.Console : ConsoleName(game.ConsoleType);

        // Use the same normalized lookup-key convention as the public artwork route.
        // Keep the original title, serial, region, and hashes for the server's normal
        // hash -> serial -> name resolution; only the lookup-name hint is normalized.
        private static string ImportLookupName(string filePath)
        {
            string name = Path.GetFileNameWithoutExtension(filePath);
            name = Regex.Replace(name,
                @"[\(\[]\s*(?:GBC\s*,\s*SGB\s+Enhanced|GBC\s+Enhanced|SGB\s+Enhanced|GB\s+Compatible|GBC\s+Compatible|USA|Europe|World|Japan|Australia|Korea|Asia|Canada|Brazil|France|Germany|Spain|Italy|UK|EU|NTSC|PAL|U|E|J|W)(?:\s*[,/+-]\s*(?:USA|Europe|World|Japan|Australia|Korea|Asia|Canada|Brazil|France|Germany|Spain|Italy|UK|EU|NTSC|PAL|U|E|J|W))*\s*[\)\]]",
                " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            // Revision tags are file metadata, not title characters. GameDB also
            // needs the revision-independent key when searching for shared covers.
            name = Regex.Replace(name, @"[\(\[]\s*Rev(?:ision)?\s*[0-9]+\s*[\)\]]", " ",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            string decomposed = name.Normalize(NormalizationForm.FormKD);
            var result = new StringBuilder(decomposed.Length);
            foreach (char character in decomposed)
            {
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
                if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark) continue;
                if (char.IsLetterOrDigit(character)) result.Append(char.ToLowerInvariant(character));
            }
            return result.ToString();
        }

        private static object RequestFor(GameInfo game)
        {
            string console = GameConsoleName(game);
            string region = game.Region.Trim().ToUpperInvariant();
            string serial = game.Serial.Trim();

            // Genesis cartridge headers contain country codes, not the regions accepted by GameDB.
            if (console == "GENESIS")
            {
                region = region switch
                {
                    "J" or "1" or "JAP" or "JPN" => "JAPAN",
                    "U" or "4" => "USA",
                    "E" or "8" or "EUR" => "EUROPE",
                    _ => region
                };
            }

            // The server accepts optional hints. Do not send unsupported or ambiguous
            // region codes, or invalid serials, which invalidate the entire batch.
            if (region is not ("USA" or "WORLD" or "JAPAN" or "EUROPE" or "KOREA" or "AUSTRALIA" or "ASIA"))
                region = string.Empty;
            if (serial.Length > 48 || serial.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                serial = string.Empty;

            return new
            {
                console,
                region,
                serial,
                title = game.Title,
                lookupName = ImportLookupName(game.FilePath),
                hashes = game.Hashes
            };
        }

        // Disc identity belongs to the local media when GameDB returns only the base title.
        // Accept compact and separated markers, without requiring a space before "disc".
        private static readonly Regex DiscNumber = new(@"disc[\s._\-:#(\[]*([0-9]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static string ResolvedTitle(GameInfo local, ServerGame? match)
        {
            if (match == null || string.IsNullOrWhiteSpace(match.Title)) return local.Title;

            string title = match.Title;
            bool modified = title.EndsWith(" (M)", StringComparison.Ordinal);
            if (!DiscNumber.IsMatch(title))
            {
                Match disc = DiscNumber.Match(Path.GetFileNameWithoutExtension(local.FilePath));
                if (disc.Success)
                {
                    if (modified) title = title[..^4];
                    string number = disc.Groups[1].Value.TrimStart('0');
                    if (number.Length == 0) number = "0";
                    title = $"{title.TrimEnd()} (Disc {number})";
                    if (modified) title += " (M)";
                }
            }
            if (match.Modded && !modified) title = title.TrimEnd() + " (M)";
            return title;
        }

        private static GameInfo ApplyGame(GameInfo local, ServerGame? match, byte[] artwork) => new()
        {
            ConsoleType = local.ConsoleType, Console = local.Console, MediaType = local.MediaType, FilePath = local.FilePath,
            Title = ResolvedTitle(local, match),
            LookupTitle = local.LookupTitle,
            Serial = local.Serial, Region = string.IsNullOrWhiteSpace(match?.Region) ? local.Region : match.Region,
            Hashes = local.Hashes, DatabaseId = match?.Id ?? 0,
            Artwork = artwork.Length > 0 ? artwork : local.Artwork
        };

        private static async Task<GameInfo> ResolveGameMetadataAsync(GameInfo local, CancellationToken token)
        {
            if (!local.ConsoleType.HasValue || local.MediaType == 1) return local;
            if (local.Hashes.Length == 0 && local.Serial.Length == 0 && local.Title.Length == 0) return local;
            try
            {
                using HttpResponseMessage response = await Client.PostAsJsonAsync("api/games/resolve", RequestFor(local), JsonOptions, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 128 * 1024)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                        $"GameDB single lookup: HTTP {(int)response.StatusCode} at {Client.BaseAddress}api/games/resolve " +
                        $"for {GameConsoleName(local)} | {local.Title} | lookupName={ImportLookupName(local.FilePath)} | serial={local.Serial}.");
                    return local;
                }
                await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                ServerGame? match = await JsonSerializer.DeserializeAsync<ServerGame>(stream, JsonOptions, token).ConfigureAwait(false);
                if (match == null || !MatchesConsole(GameConsoleName(local), match))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"GameDB single lookup: invalid result for {local.Title}.");
                    return local;
                }
                byte[] artwork = match.HasArtwork ? await ReadArtworkAsync(match.ArtworkId, token).ConfigureAwait(false) : [];
                ConsoleOutput.PrintLine(match.HasArtwork && artwork.Length == 0 ? ConsoleColor.Yellow : ConsoleColor.Gray,
                    $"GameDB single: {local.Title} | match={match.MatchType} | id={match.Id} | " +
                    $"artwork={match.ArtworkId} | received={artwork.Length} bytes.");
                return ApplyGame(local, match, artwork);
            }
            catch (HttpRequestException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB single request failed: " + ex.Message); return local; }
            catch (TaskCanceledException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB single request canceled: " + ex.Message); return local; }
            catch (JsonException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB single response invalid: " + ex.Message); return local; }
            catch (IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB single response I/O failed: " + ex.Message); return local; }
        }

        // Refresh covers in an existing game library without reading or hashing ROMs.
        // Games.gdb keeps the user-visible title and path but not the header serial.
        public static async Task<List<GameInfo>> ResolveLibraryArtworkAsync(GameLibrary.GameEntry[] entries, byte consoleType, Action<double, string>? progress = null)
        {
            string console = ConsoleName(consoleType);
            var unresolved = new List<GameInfo>();
            if (console.Length == 0) return unresolved;

            foreach (GameLibrary.GameEntry entry in entries)
            {
                if (entry.MediaType == 1 || entry.ArtworkLength > 0 ||
                    string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.FilePath))
                    continue;

                unresolved.Add(new GameInfo
                {
                    ConsoleType = consoleType,
                    Console = console,
                    MediaType = entry.MediaType,
                    FilePath = entry.FilePath,
                    Title = entry.Name
                });
            }

            for (int offset = 0; offset < unresolved.Count; offset += 500)
            {
                int first = offset;
                await ResolveGameBatchAsync(unresolved, offset, Math.Min(500, unresolved.Count - offset), CancellationToken.None,
                    progress == null ? null : (fraction, stage) => progress((first + Math.Min(500, unresolved.Count - first) * fraction) / unresolved.Count, stage)).ConfigureAwait(false);
            }

            return unresolved;
        }

        private static async Task<bool> ResolveGameBatchAsync(List<GameInfo> games, int offset, int count, CancellationToken token, Action<double, string>? progress = null)
        {
            int first = offset;
            int total = count;
            int end = offset + count;
            Action<double, string>? reportProgress = progress;
            try
            {
                while (offset < end)
                {
                    count = end - offset;
                    object[] items = games.Skip(offset).Take(count).Select(RequestFor).ToArray();
                    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { items, artwork = true }, JsonOptions);
                    while (payload.Length > MaximumBatchRequestBytes && count > 1)
                    {
                        count /= 2;
                        items = items.Take(count).ToArray();
                        payload = JsonSerializer.SerializeToUtf8Bytes(new { items, artwork = true }, JsonOptions);
                    }
                    if (payload.Length > MaximumBatchRequestBytes)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB batch request exceeds the server body limit.");
                        return false;
                    }

                    int completed = offset - first;
                    int current = count;
                    progress = reportProgress == null ? null : (fraction, stage) =>
                        reportProgress((completed + current * fraction) / total, stage);
                    progress?.Invoke(0, $"Requesting {count} games from GameDB...");
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        token.ThrowIfCancellationRequested();
                        using HttpRequestMessage request = new(HttpMethod.Post, "api/games/batch")
                        {
                            Content = new ByteArrayContent(payload)
                        };
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                        using HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                        if ((response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) && attempt < 2)
                        {
                            TimeSpan delay = response.Headers.RetryAfter?.Delta ??
                                (response.Headers.RetryAfter?.Date is DateTimeOffset retryDate
                                    ? retryDate - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(attempt == 0 ? 2 : 4));
                            delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 65));
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                                $"GameDB batch temporarily unavailable (HTTP {(int)response.StatusCode}); retrying in {Math.Ceiling(delay.TotalSeconds):0} seconds (attempt {attempt + 2}/3).");
                            progress?.Invoke(0, $"Waiting for GameDB ({Math.Ceiling(delay.TotalSeconds):0}s)...");
                            await Task.Delay(delay, token).ConfigureAwait(false);
                            continue;
                        }
                        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBatchBytes)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                                $"GameDB batch lookup failed: HTTP {(int)response.StatusCode} ({response.StatusCode}), " +
                                $"content length {response.Content.Headers.ContentLength?.ToString() ?? "unknown"}; " +
                                $"request {count} items, {payload.Length} bytes.");
                            return false;
                        }

                        await using Stream body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                        long responseSize = response.Content.Headers.ContentLength.GetValueOrDefault();
                        using MemoryStream data = new((int)responseSize);
                        byte[] buffer = new byte[65536];
                        int lastReportedPercent = -1;
                        int read;
                        while ((read = await body.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                        {
                            if (data.Length + read > MaximumBatchBytes) return false;
                            data.Write(buffer, 0, read);
                            if (responseSize > 0)
                            {
                                int received = (int)Math.Min(100, 100 * data.Length / responseSize);
                                if (received != lastReportedPercent)
                                {
                                    lastReportedPercent = received;
                                    progress?.Invoke(0.65 * received / 100, $"Downloading artwork ({received}%)");
                                }
                            }
                        }

                        progress?.Invoke(0.65, "Processing downloaded artwork...");
                        data.Position = 0;
                        using ZipArchive zip = new(data, ZipArchiveMode.Read, leaveOpen: true);
                        ZipArchiveEntry? manifest = zip.GetEntry("manifest.json");
                        if (manifest == null || manifest.Length > 512 * 1024)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB batch response has no valid manifest.json.");
                            return false;
                        }
                        await using Stream jsonStream = manifest.Open();
                        List<ServerBatchMatch>? matches = await JsonSerializer.DeserializeAsync<List<ServerBatchMatch>>(jsonStream, JsonOptions, token).ConfigureAwait(false);
                        if (matches == null || matches.Count != count)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                                $"GameDB batch manifest mismatch: expected {count} entries, got {matches?.Count ?? 0}.");
                            return false;
                        }

                        int matchedCount = 0;
                        int artworkCount = 0;
                        int matchedWithoutArtwork = 0;
                        int processed = 0;
                        foreach (ServerBatchMatch match in matches)
                        {
                            processed++;
                            if (match.Index < 0 || match.Index >= count || match.Game == null)
                            {
                                progress?.Invoke(0.65 + 0.35 * processed / matches.Count, $"Processing covers ({processed}/{matches.Count})");
                                continue;
                            }
                            GameInfo local = games[offset + match.Index];
                            if (!MatchesConsole(GameConsoleName(local), match.Game)) continue;
                            matchedCount++;

                            byte[] artwork = [];
                            if (match.ArtworkFile == $"artwork/{match.Index}.bin")
                            {
                                ZipArchiveEntry? image = zip.GetEntry(match.ArtworkFile);
                                if (image != null && image.Length <= MaximumArtworkSize)
                                {
                                    await using Stream imageStream = image.Open();
                                    using MemoryStream bytes = new();
                                    await imageStream.CopyToAsync(bytes, token).ConfigureAwait(false);
                                    if (bytes.Length <= MaximumArtworkSize) artwork = bytes.ToArray();
                                }
                            }
                            if (artwork.Length > 0)
                                artworkCount++;
                            else if (match.Game.HasArtwork)
                                matchedWithoutArtwork++;

                            games[offset + match.Index] = ApplyGame(local, match.Game, artwork);
                            progress?.Invoke(0.65 + 0.35 * processed / matches.Count, $"Processing covers ({processed}/{matches.Count})");
                        }

                        ConsoleOutput.PrintLine(ConsoleColor.Gray,
                            $"GameDB: {matchedCount}/{count} matched; {artworkCount} covers received; " +
                            $"{matchedWithoutArtwork} matched covers missing from batch; {count - matchedCount} unmatched.");
                        if (matchedCount < count)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"GameDB endpoint: {Client.BaseAddress}");
                            int reported = 0;
                            foreach (ServerBatchMatch match in matches)
                            {
                                if (match.Game != null || match.Index < 0 || match.Index >= count)
                                    continue;
                                GameInfo missing = games[offset + match.Index];
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                                    $"GameDB unmatched: {missing.Console} | {missing.Title} | lookupName={ImportLookupName(missing.FilePath)} | serial={missing.Serial} | SHA1={string.Join(", ", missing.Hashes)}");
                                if (++reported == 5)
                                    break;
                            }
                        }
                        progress?.Invoke(1, $"Processed {count} games");
                        break;
                    }
                    offset += count;
                }
                return true;
            }
            catch (HttpRequestException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB request failed: " + ex.Message); }
            catch (TaskCanceledException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB request timed out or was canceled: " + ex.Message); }
            catch (JsonException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB response JSON invalid: " + ex.Message); }
            catch (IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB response I/O failed: " + ex.Message); }
            catch (InvalidDataException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "GameDB response ZIP invalid: " + ex.Message); }
            return false;
        }

        private static byte? ConsoleId(string console)
        {
            return console.ToUpperInvariant() switch
            {
                "PS1" => (byte)Consoles.PS1,
                "PS2" => (byte)Consoles.PS2,
                "XBOX" => (byte)Consoles.Xbox,
                "GC" => (byte)Consoles.GameCube,
                "GB" => (byte)Consoles.GameBoy,
                "GBC" => (byte)Consoles.GameBoyColor,
                "GBA" => (byte)Consoles.GBA,
                "SNES" => (byte)Consoles.SNES,
                "NES" => (byte)Consoles.NES,
                "N64" => (byte)10,
                "NDS" => (byte)Consoles.NDS,
                "GENESIS" => (byte)Consoles.Sega,
                "SATURN" => (byte)Consoles.Saturn,
                "DREAMCAST" => (byte)Consoles.Dreamcast,
                _ => null
            };
        }

        private static bool MatchesConsole(string console, ServerGame game)
        {
            // The server's game records include a console name. Keep hash lookups
            // platform-specific once the ROM header has identified the system.
            return string.Equals(game.Console, console, StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<byte[]> ReadArtworkAsync(long id, CancellationToken token)
        {
            if (id <= 0) return [];
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    using HttpResponseMessage response = await Client.GetAsync($"api/artworks/{id}", HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if ((response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) && attempt < 2)
                    {
                        TimeSpan delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt + 1);
                        delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 15));
                        await Task.Delay(delay, token).ConfigureAwait(false);
                        continue;
                    }
                    if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumArtworkSize)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"GameDB artwork {id}: HTTP {(int)response.StatusCode}.");
                        return [];
                    }

                    await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using MemoryStream data = new();
                    byte[] buffer = new byte[32768];
                    int received;
                    while ((received = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        if (data.Length + received > MaximumArtworkSize)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"GameDB artwork {id}: image exceeds maximum size.");
                            return [];
                        }
                        data.Write(buffer, 0, received);
                    }
                    return data.ToArray();
                }
            }
            catch (HttpRequestException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"GameDB artwork {id}: " + ex.Message); }
            catch (TaskCanceledException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"GameDB artwork {id} canceled: " + ex.Message); }
            catch (IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"GameDB artwork {id}: " + ex.Message); }
            return [];
        }
    }
}
