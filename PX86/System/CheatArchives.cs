using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PX86
{
    // The public code database at CheatArchives.net. It is asked only when a player searches, and
    // is told the console and the title or disc ID, nothing else.
    internal static partial class CheatArchives
    {
        internal sealed record Game(long Id, string Title, string Details, int Codes);
        internal sealed record Code(string Name, string Category, string Author, string Note, string Text)
        {
            internal string Off = string.Empty;
            internal readonly string? Problem = CheatText.Problem(Text);
            internal PatchFile.Entry Entry => new() { Name = Name, Code = Text, Off = Off, Author = Author == Nobody ? string.Empty : Author };
        }
        internal sealed record CodeSet(string Device, List<Code> Codes, int CannotRun);
        internal sealed class Unavailable(string message) : Exception(message);

        internal const string Site = "CheatArchives.net", Nobody = "Unknown";
        private const string Address = "https://cheatarchives.net/api/";
        private const int PageLimit = 20;
        // These change a save file, not a running game.
        private static readonly string[] SaveTools = ["Save Editor", "SaveWizard", "Apollo"];

        private static readonly HttpClient client = Client();

        private static HttpClient Client()
        {
            HttpClient made = new() { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 32 * 1024 * 1024 };
            made.DefaultRequestHeaders.Add("User-Agent", "PX86");
            return made;
        }

        private static string ConsoleName(Consoles type) => type switch
        {
            Consoles.PS1 => "PlayStation 1",
            Consoles.PS2 => "PlayStation 2",
            Consoles.GBA => "Game Boy Advance",
            Consoles.NDS => "Nintendo DS",
            Consoles.Sega => "Sega Genesis",
            Consoles.GameBoy => "Game Boy",
            Consoles.GameBoyColor => "Game Boy Color",
            Consoles.NES => "Nintendo Entertainment System",
            Consoles.SNES => "Super Nintendo",
            Consoles.N64 => "Nintendo 64",
            Consoles.GameCube => "Nintendo GameCube",
            Consoles.Saturn => "Sega Saturn",
            Consoles.Dreamcast => "Sega Dreamcast",
            _ => type.ToString()
        };

        [GeneratedRegex(@"\s*[(\[][^)\]]*[)\]]")]
        private static partial Regex Tags();

        // A library title without what its file name says about the copy.
        internal static string PlainTitle(string title)
        {
            string plain = Tags().Replace(title, "").Trim();
            return plain.Length == 0 ? title.Trim() : plain;
        }

        // By the game's disc when a file is given, else, or when the disc is not known there, by title.
        internal static async Task<(List<Game> Games, bool ByDisc)> Search(Consoles type, string title, string? file, CancellationToken cancel)
        {
            string console = "?console=" + Uri.EscapeDataString(ConsoleName(type)) + "&limit=100";
            if (file != null && type is Consoles.PS1 or Consoles.PS2 && GameDatabase.GameDB.DiscSerialOf(file) is { Length: > 0 } serial)
            {
                List<Game> found = await Games(console + "&disc=" + Uri.EscapeDataString(serial), cancel).ConfigureAwait(false);
                if (found.Count != 0) return (found, true);
            }
            return (title.Length == 0 ? [] : await Games(console + "&title=" + Uri.EscapeDataString(title), cancel).ConfigureAwait(false), false);
        }

        private static async Task<List<Game>> Games(string query, CancellationToken cancel)
        {
            using JsonDocument answer = await Ask(query, cancel).ConfigureAwait(false);
            return Read(() =>
            {
                List<Game> games = new();
                foreach (JsonElement game in answer.RootElement.GetProperty("games").EnumerateArray())
                {
                    string details = Text(game, "region");
                    if (game.TryGetProperty("discs", out JsonElement discs) && discs.GetArrayLength() != 0) details += ", " + discs[0].GetString();
                    games.Add(new Game(game.GetProperty("id").GetInt64(), Text(game, "title"), details, game.GetProperty("codes").GetInt32()));
                }
                return games;
            });
        }

        // A game's codes, a set for each cheat device, under headings of the archive's categories.
        internal static async Task<List<CodeSet>> Codes(Consoles type, long game, CancellationToken cancel)
        {
            Dictionary<string, List<Code>> devices = new();
            bool more = true;
            for (int page = 1; more && page <= PageLimit; page++)
            {
                using JsonDocument answer = await Ask($"?game={game}&limit=1000&page={page}", cancel).ConfigureAwait(false);
                more = Read(() =>
                {
                    foreach (JsonElement found in answer.RootElement.GetProperty("games").EnumerateArray())
                        foreach (JsonElement code in found.GetProperty("codes").EnumerateArray())
                        {
                            string device = Text(code, "device");
                            if (SaveTools.Contains(device)) continue;
                            if (Read(type, device, code) is not { } entry) continue;
                            if (!devices.TryGetValue(device, out var codes)) devices.Add(device, codes = new());
                            codes.Add(entry);
                        }
                    return answer.RootElement.TryGetProperty("next", out JsonElement next) && next.ValueKind == JsonValueKind.String;
                });
            }
            return [.. devices.OrderByDescending(device => device.Value.Count).Select(device =>
            {
                PairOff(device.Value);
                return Set(device.Key, device.Value);
            })];
        }

        private static Code? Read(Consoles type, string device, JsonElement code)
        {
            List<string> lines = new();
            bool values = false;
            foreach (JsonElement line in code.GetProperty("lines").EnumerateArray())
            {
                string text = (line.GetString() ?? "").Trim();
                if (text.Length == 0) continue;
                // Published PlayStation 2 codes of these types start the cheat device itself. The line
                // after some other types holds their values, so it is not a code of its own.
                bool command = !values;
                values = type == Consoles.PS2 && (text[0] == '6' || command && (text[0] is '4' or '5' or '8' || text.StartsWith("304") || text.StartsWith("305")) || values && lines.Count != 0 && lines[0][0] == '6');
                if (type == Consoles.PS2 && command && text[0] is '9' or 'F' or 'f' && CheatText.CodeLine(text) != null) continue;
                lines.Add(CheatText.CodeLine(text) ?? text);
            }
            if (lines.Count == 0) return null;
            string name = CheatText.Name(Plain(Text(code, "name"))), author = Text(code, "credits").Replace(">", " > ");
            return new Code(name.Length == 0 ? "Unnamed Code" : name, CheatText.Name(Plain(Text(code, "category"))),
                author is "" or "None" ? Nobody : Plain(author), Plain(Text(code, "note")), CheatText.ToEngine(type, string.Join('\n', lines), device));
        }

        // Categories in the archive's order, codes without one first.
        internal static CodeSet Set(string device, List<Code> codes)
        {
            codes = [.. codes.GroupBy(code => code.Category).OrderBy(group => group.Key.Length != 0).SelectMany(group => group)];
            return new CodeSet(device, codes, codes.Count(code => code.Problem != null));
        }

        [GeneratedRegex(@"[(\[]\s*(on|off)\s*[)\]]|(?<![\w/=:'-])(on|off)(?![\w/=:'-])", RegexOptions.IgnoreCase)]
        private static partial Regex Switch();
        [GeneratedRegex(@"\s*[(\[][^)\]]*[)\]]")]
        private static partial Regex Brackets();
        [GeneratedRegex("<[^>]*>")]
        private static partial Regex Markup();

        private static string Plain(string text) => Markup().Replace(System.Net.WebUtility.HtmlDecode(System.Net.WebUtility.HtmlDecode(text)), " ").Replace("\uFFFD", "").Trim();

        // The archive keeps an OFF code as a code of its own, named like its ON code. One that has
        // exactly one match becomes a part of it.
        private static void PairOff(List<Code> codes)
        {
            static (string Key, bool? On) Parts(Code code)
            {
                MatchCollection words = Switch().Matches(code.Name);
                string name = words.Count == 1 ? code.Name.Remove(words[0].Index, words[0].Length) : code.Name;
                name = string.Join(' ', Brackets().Replace(name, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant().TrimEnd(' ', '-', ':');
                return (name, words.Count != 1 ? null : !words[0].Value.Contains("off", StringComparison.OrdinalIgnoreCase));
            }
            HashSet<Code> paired = new(ReferenceEqualityComparer.Instance);
            foreach (var group in codes.Select(code => (Code: code, Name: Parts(code))).GroupBy(code => (code.Code.Category, code.Name.Key)))
            {
                foreach (var off in group.Where(code => code.Name.On == false).GroupBy(code => code.Code.Author))
                {
                    if (off.Count() != 1 || group.Key.Key.Length == 0) continue;
                    foreach (bool? wanted in (bool?[])[true, null])
                    {
                        List<Code> on = [.. group.Where(code => code.Name.On == wanted && code.Code.Author == off.Key).Select(code => code.Code)];
                        if (on.Count == 0 && group.Count(code => code.Name.On == false) == 1) on = [.. group.Where(code => code.Name.On == wanted).Select(code => code.Code)];
                        if (on.Count == 0) continue;
                        if (on.Count == 1 && on[0].Off.Length == 0)
                        {
                            on[0].Off = off.First().Code.Text;
                            paired.Add(off.First().Code);
                        }
                        break;
                    }
                }
            }
            codes.RemoveAll(paired.Contains);
        }

        private static string Text(JsonElement of, string name) =>
            of.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "").Trim() : "";

        private static T Read<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new Unavailable($"The answer from {Site} could not be read.");
            }
        }

        private static async Task<JsonDocument> Ask(string query, CancellationToken cancel)
        {
            try
            {
                using HttpResponseMessage answer = await client.GetAsync(Address + query, cancel).ConfigureAwait(false);
                if (!answer.IsSuccessStatusCode) throw new Unavailable($"{Site} is busy. Try again later.");
                return JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
            }
            catch (JsonException) { throw new Unavailable($"The answer from {Site} could not be read."); }
            catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !cancel.IsCancellationRequested)
            {
                throw new Unavailable($"{Site} could not be reached. Check your internet connection.");
            }
        }
    }
}
