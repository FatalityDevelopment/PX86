using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PX86
{
    // Patch Code File (.pcf): the cheats and patches of one game, in plain text.
    // Each entry is its name on one line, then its code lines, then a blank line.
    // A blank line always ends an entry, so code itself never contains one.
    public static class PatchFile
    {
        public struct Entry
        {
            public string Name;
            public string Code; // Lines separated by '\n'.
        }

        // Named like the game's save-state folder: the hash of its complete filename.
        // Empty when the game has no file.
        public static string PathFor(string console, string gameFile)
        {
            string name = Path.GetFileName(gameFile ?? string.Empty);
            if (string.IsNullOrWhiteSpace(console) || string.IsNullOrWhiteSpace(name)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)));
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "Patches", hash + ".pcf");
        }

        // Choices made since PX86 started, by patch file: the library is written in the background.
        private static readonly ConcurrentDictionary<string, GameLibrary.GameSettings> chosen = new(StringComparer.OrdinalIgnoreCase);

        public static void Choose(string path, GameLibrary.GameSettings settings)
        {
            if (path.Length != 0) chosen[path] = settings;
        }

        // What the console applies to a game: its selected entries, and those a debugger added.
        public static List<Entry> Selected(Consoles type, string console, string gameFile)
        {
            List<Entry> entries = SavedSelection(type, console, gameFile);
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
            if (!settings.PatchesEnabled || Load(path) is not { } entries) return new();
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
        public static List<Entry>? Load(string path)
        {
            List<Entry> entries = new();
            if (path.Length == 0) return entries;
            string text;
            try { text = File.ReadAllText(path); }
            catch (FileNotFoundException) { return entries; }
            catch (DirectoryNotFoundException) { return entries; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            string? name = null;
            List<string> code = new();
            void Finish()
            {
                if (name != null) entries.Add(new Entry { Name = name, Code = string.Join('\n', code) });
                name = null;
                code.Clear();
            }
            foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ').Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) Finish();
                else if (name == null) name = line.Trim();
                else code.Add(line);
            }
            Finish();
            return entries;
        }

        public static bool Save(string path, List<Entry> entries)
        {
            if (path.Length == 0) return false;
            StringBuilder text = new();
            foreach (Entry entry in entries)
            {
                text.Append(entry.Name).Append("\r\n");
                if (entry.Code.Length != 0) text.Append(entry.Code.Replace("\n", "\r\n")).Append("\r\n");
                text.Append("\r\n");
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string tempPath = path + ".tmp";
                File.WriteAllText(tempPath, text.ToString());
                File.Move(tempPath, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
