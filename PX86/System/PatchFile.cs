using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PX86
{
    // Patch Code File (.pcf): the patches of one game, a px86 file of the type PatchCodes. Each entry
    // is a name and its code.
    public static class PatchFile
    {
        public struct Entry
        {
            public string Name;
            public string Code; // Lines separated by '\n'.
            public string? Off; // Undoes the code, when there is one.
            public string? Author;
            public OnceRun? Once; // Set for a code that runs a single time.
        }

        public sealed class OnceRun
        {
            public volatile bool Done;
        }

        // Named like the game's save-state folder: the hash of its complete filename.
        // Empty when the game has no file.
        public static string PathFor(string console, string gameFile)
        {
            string name = Path.GetFileName(gameFile ?? string.Empty);
            if (string.IsNullOrWhiteSpace(console) || string.IsNullOrWhiteSpace(name)) return string.Empty;
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "Patches", GameHash(name) + ".pcf");
        }

        internal static string GameHash(string name) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)));

        // Choices made since PX86 started, by patch file: the library is written in the background.
        private static readonly ConcurrentDictionary<string, GameLibrary.GameSettings> chosen = new(StringComparer.OrdinalIgnoreCase);

        public static void Choose(string path, GameLibrary.GameSettings settings)
        {
            if (path.Length != 0) chosen[path] = settings;
        }

        // What the console applies to a game: its selected patches, the codes that are on in its
        // code list, and those a debugger added.
        public static List<Entry> Selected(Consoles type, string console, string gameFile)
        {
            List<Entry> entries = SavedSelection(type, console, gameFile);
            CodeListArchive.AppendEnabled(type, console, gameFile, entries);
            Grpc.Cdp.AppendCheats(gameFile ?? string.Empty, entries);
            return entries;
        }

        // The selected entries of the game's file, while its patches are enabled.
        private static List<Entry> SavedSelection(Consoles type, string console, string gameFile)
        {
            string path = PathFor(console, gameFile);
            if (path.Length == 0 || !File.Exists(path)) return new();
            if (!chosen.TryGetValue(path, out GameLibrary.GameSettings settings))
            {
                GameLibrary library = new((byte)type);
                library.Load(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "Games.gdb"));
                string name = Path.GetFileName(gameFile);
                foreach (GameLibrary.GameEntry game in library.Games ?? [])
                    if (string.Equals(Path.GetFileName(game.FilePath), name, StringComparison.OrdinalIgnoreCase)) { settings = game.Settings; break; }
            }
            if (!settings.PatchesEnabled || Load(path, type, new CodeGameInfo(Path.GetFileNameWithoutExtension(gameFile), string.Empty, Path.GetFileName(gameFile))) is not { } entries) return new();
            HashSet<string> names = new((settings.Patches ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            entries.RemoveAll(entry => !names.Contains(entry.Name));
            return entries;
        }

        // The 0-based number of the first blank line in a code block, or -1.
        public static int BlankLine(string code)
        {
            string[] lines = code.Split('\n');
            return Array.FindIndex(lines, string.IsNullOrWhiteSpace);
        }

        // A game without a patch file has no entries. Null means the file exists but
        // could not be read, so it must not be overwritten.
        internal static List<Entry>? Load(string path, Consoles type, CodeGameInfo game)
        {
            List<Entry> entries = new();
            if (path.Length == 0) return entries;
            PX86File.Result result = PX86File.Load(path, PX86FileType.PatchCodes, reader => PX86File.ReadGame(reader), reader => entries.Add(ReadEntry(reader)));
            return result == PX86File.Result.Unreadable ? null : entries;
        }

        internal static Entry ReadEntry(BinaryReader reader) => new() { Name = PX86File.ReadText(reader), Code = PX86File.ReadCode(reader) };

        internal static bool Save(string path, Consoles type, CodeGameInfo game, List<Entry> entries) => path.Length != 0 &&
            PX86File.Save(path, PX86FileType.PatchCodes, type, writer => PX86File.Write(writer, game), entries.Count, (writer, i) =>
            {
                PX86File.Write(writer, entries[i].Name);
                PX86File.WriteCode(writer, entries[i].Code);
            });
    }
}
