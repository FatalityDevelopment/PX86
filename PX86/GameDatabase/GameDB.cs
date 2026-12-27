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
        public static GameInfo? ResolveGameROM(string path) => ResolveGameROMAsync(path).GetAwaiter().GetResult();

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

        private static async Task<GameInfo?> IdentifyGameFileAsync(string path, CancellationToken cancellationToken, bool hash = true)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            string extension = Path.GetExtension(path);
            if (extension.Equals(".iso", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".cue", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".gdi", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".chd", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".img", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".gcm", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".rvz", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".xiso", StringComparison.OrdinalIgnoreCase))
            {
                GameInfo? disc = IdentifyGameISO(path);
                if (disc != null || extension.Equals(".chd", StringComparison.OrdinalIgnoreCase)) return disc;
            }

            GameInfo? rom = await IdentifyGameROMAsync(path, cancellationToken, hash).ConfigureAwait(false);
            if (rom != null) return rom;

            if (!IsExecutableExtension(extension)) return null;

            byte? console = null;
            byte[] header = new byte[0x100];
            int count;
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                count = (int)Math.Min(file.Length, header.Length);
                file.ReadExactly(header.AsSpan(0, count));
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            if (count >= 8 && header.AsSpan(0, 8).SequenceEqual("PS-X EXE"u8)) console = (byte)Consoles.PS1;
            else if (count >= 4 && header.AsSpan(0, 4).SequenceEqual("XBEH"u8)) console = (byte)Consoles.Xbox;
            else if (count >= 0x100 && extension.Equals(".dol", StringComparison.OrdinalIgnoreCase) && LooksLikeDol(header))
                console = (byte)Consoles.GameCube;
            else if (count >= 20 && header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F' }))
            {
                // ELF identifies an executable, but the processor alone cannot distinguish every console.
                if (!extension.Equals(".elf", StringComparison.OrdinalIgnoreCase)) return null;
            }
            else return null;

            return new GameInfo
            {
                ConsoleType = console, MediaType = 1, FilePath = path,
                Title = Path.GetFileNameWithoutExtension(path)
            };
        }

        private static bool IsExecutableExtension(string extension) =>
            extension.Equals(".elf", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".xbe", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".dol", StringComparison.OrdinalIgnoreCase);

        private static bool LooksLikeDol(byte[] header)
        {
            // DOL has nonzero text/data offsets and their sizes in its fixed-size header.
            uint firstOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            uint firstSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x90, 4));
            return firstOffset >= 0x100 && firstSize > 0 && firstSize <= 64 * 1024 * 1024;
        }
    }
}
