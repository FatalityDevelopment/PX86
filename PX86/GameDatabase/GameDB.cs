using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PX86.GameDatabase
{
    // File identification and metadata resolution shared by every console and UI page.
    public static partial class GameDB
    {
        public static GameInfo? ResolveGameISO(string path) => ResolveGameISOAsync(path).GetAwaiter().GetResult();

        public static async Task<GameInfo?> ResolveGameFileAsync(string path, CancellationToken cancellationToken = default)
        {
            GameInfo? identified = await IdentifyGameFileAsync(path, cancellationToken).ConfigureAwait(false);
            return identified == null ? null : await ResolveGameMetadataAsync(identified, cancellationToken).ConfigureAwait(false);
        }

        public static async Task<List<GameInfo>> ResolveGameFilesAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default, Action<int, string>? progress = null)
        {
            string[] uniquePaths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var games = new List<GameInfo>();
            int inspected = 0;
            progress?.Invoke(0, $"Identifying games (0/{uniquePaths.Length})");
            foreach (string path in uniquePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                GameInfo? identified = await IdentifyGameFileAsync(path, cancellationToken).ConfigureAwait(false);
                if (identified != null) games.Add(identified);
                inspected++;
                progress?.Invoke(60 * inspected / uniquePaths.Length, $"Identifying games ({inspected}/{uniquePaths.Length})");
            }

            // Batch size is a server-side security limit. Never make a request per file here.
            List<int> eligible = [];
            for (int i = 0; i < games.Count; i++)
            {
                GameInfo game = games[i];
                if (game.MediaType == 1 || !game.ConsoleType.HasValue) continue;
                if (game.Hashes.Length == 0 && game.Serial.Length == 0 && game.Title.Length == 0) continue;
                eligible.Add(i);
            }

            if (eligible.Count == 0)
                progress?.Invoke(95, "Preparing library entries...");

            // A one-file import should use the normal resolver and direct artwork
            // endpoint. It is not a batch operation and must not consume a batch
            // rate-limit slot simply because the caller is the Add dialog.
            if (eligible.Count == 1)
            {
                int index = eligible[0];
                progress?.Invoke(65, "Resolving game metadata...");
                games[index] = await ResolveGameMetadataAsync(games[index], cancellationToken).ConfigureAwait(false);
                progress?.Invoke(95, "Preparing library entries...");
                return games;
            }

            bool batchFailed = false;
            for (int offset = 0; offset < eligible.Count; offset += 500)
            {
                int count = Math.Min(500, eligible.Count - offset);
                var batch = new List<GameInfo>(count);
                for (int i = 0; i < count; i++) batch.Add(games[eligible[offset + i]]);

                int completedBeforeBatch = offset;
                bool resolved = await ResolveGameBatchAsync(batch, 0, count, cancellationToken, (fraction, stage) =>
                {
                    int completed = 60 + (int)(35 * (completedBeforeBatch + count * fraction) / eligible.Count);
                    progress?.Invoke(completed, stage);
                }).ConfigureAwait(false);
                if (!resolved)
                {
                    batchFailed = true;
                    break;
                }

                for (int i = 0; i < count; i++) games[eligible[offset + i]] = batch[i];
                progress?.Invoke(60 + 35 * (offset + count) / eligible.Count, $"Resolved {offset + count}/{eligible.Count} games");
            }
            progress?.Invoke(95, batchFailed
                ? "GameDB unavailable; unidentified games retained for later import."
                : "Preparing library entries...");
            return games;
        }

        private static async Task<GameInfo?> IdentifyGameFileAsync(string path, CancellationToken cancellationToken, bool lookup = true)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
                MediaIdentifier.Identify(path) is not { } system || ConsoleOf(system) is not { } console) return null;

            // A disc or cartridge also has to be stored in a way that the console here can open.
            if (GameFile.KindOf(path) != GameFileKind.Executable)
            {
                string serial = lookup ? GameIdentifier.Identify(system, path) ?? string.Empty : string.Empty;
                GameInfo? game = console is Consoles.PS1 or Consoles.PS2 or Consoles.Xbox or Consoles.GameCube or Consoles.Saturn or Consoles.Dreamcast
                    ? IdentifyGameISO(path, serial) : await IdentifyGameROMAsync(path, console, serial, cancellationToken, lookup).ConfigureAwait(false);
                return game?.ConsoleType == (byte)console ? game : null;
            }

            // An ELF can also be a module that does not start by itself.
            byte[] header = new byte[18];
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                file.ReadExactly(header);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            if (header.AsSpan().StartsWith("\u007fELF"u8) && header[16] != 2) return null;

            return new GameInfo
            {
                ConsoleType = (byte)console, MediaType = 1, FilePath = path,
                Title = Path.GetFileNameWithoutExtension(path)
            };
        }

        // The console here that a file is for, by its contents. Null: another system, or nothing says so.
        internal static Consoles? ConsoleOf(string path) => MediaIdentifier.Identify(path) is { } system ? ConsoleOf(system) : null;

        private static Consoles? ConsoleOf(MediaSystem system) => system switch
        {
            MediaSystem.PS1 => Consoles.PS1,
            MediaSystem.PS2 => Consoles.PS2,
            MediaSystem.Xbox => Consoles.Xbox,
            MediaSystem.GameCube => Consoles.GameCube,
            MediaSystem.GB => Consoles.GameBoy,
            MediaSystem.GBC => Consoles.GameBoyColor,
            MediaSystem.GBA => Consoles.GBA,
            MediaSystem.SNES => Consoles.SNES,
            MediaSystem.NES => Consoles.NES,
            MediaSystem.N64 => Consoles.N64,
            MediaSystem.NDS => Consoles.NDS,
            MediaSystem.Genesis => Consoles.Sega,
            MediaSystem.Saturn => Consoles.Saturn,
            MediaSystem.Dreamcast => Consoles.Dreamcast,
            _ => null
        };
    }
}
