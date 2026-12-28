using System;
using System.Collections.Generic;
using System.IO;

namespace PX86
{
    public static class Settings
    {
        private static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "Devices", "System", "Settings.cfg");
        private static readonly object FileLock = new();
        internal static event Action? SidePanelSettingsUpdated;
        internal static event Action? MetricsSettingsUpdated;
        internal static event Action? SystemInputUpdated;
        public static event Action<string>? ConsoleSettingsUpdated;

        // One console's settings for the game being loaded alone (firmware given with the load):
        // read in place of the stored ones, and never written over them.
        private static (string? Console, IReadOnlyDictionary<string, string> Values)? forGame;
        internal static void SetForGame(string? console, IReadOnlyDictionary<string, string>? values)
        {
            lock (FileLock) forGame = values is { Count: > 0 } ? (console, values) : null;
        }
        // One more of them, for a game that is running: hardware or a save medium changed in this
        // session. Read when the console next reads its settings.
        public static void ChangeForGame(string console, string key, string value)
        {
            lock (FileLock)
            {
                var values = new Dictionary<string, string>(ForGame(console) ?? new Dictionary<string, string>()) { [key] = value };
                forGame = (console, values);
            }
        }
        private static IReadOnlyDictionary<string, string>? ForGame(string? console) =>
            forGame is { } game && game.Console == console ? game.Values : null;

        // Picture settings of a run without a window: read in place of every console's stored ones.
        // A change to one of them lasts for the run and is not stored.
        private static Dictionary<string, string>? forRun;
        internal static void SetForRun(Dictionary<string, string> values)
        {
            lock (FileLock) forRun = values;
        }

        private static string ResolvePath(string? console)
        {
            if (console == null) return SettingsPath;
            if (string.IsNullOrWhiteSpace(console) || console == "." || console == ".." ||
                console.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                console.Contains('/') || console.Contains('\\'))
                throw new ArgumentException("Console must be a single directory name.", nameof(console));

            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "Settings.cfg");
        }

        private static string? TryGetKeyValue(string key, string? console)
        {
            string path = ResolvePath(console);
            lock (FileLock)
            {
                if (ForGame(console)?.TryGetValue(key, out string? given) == true) return given;
                if (forRun?.TryGetValue(key, out given) == true) return given;
                try
                {
                    if (!File.Exists(path)) return null;

                    string prefix = $"{key} = ";

                    foreach (string line in File.ReadLines(path))
                    {
                        if (line.StartsWith(prefix))
                        {
                            ReadOnlySpan<char> valueSpan = line.AsSpan(prefix.Length);
                            return valueSpan.ToString();
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        // Read the full existing console configuration, including paths entered
        // manually by the user. Never manufacture a value for an absent path.
        public static Dictionary<string, string> GetAllValues(string? console = null)
        {
            string path = ResolvePath(console);
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            lock (FileLock)
            {
                try
                {
                    if (File.Exists(path))
                        foreach (string line in File.ReadLines(path))
                        {
                            int separator = line.IndexOf(" = ", StringComparison.Ordinal);
                            if (separator <= 0) continue;
                            values[line[..separator]] = line[(separator + 3)..];
                        }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (forRun != null)
                    foreach (var (key, given) in forRun) values[key] = given;
                if (ForGame(console) is { } game)
                    foreach (var (key, given) in game) values[key] = given;
            }
            return values;
        }

        // Read all requested keys in one pass. Missing keys retain their null entries.
        public static string?[] GetValues(string[] keys, string? console = null)
        {
            if (keys == null) throw new ArgumentNullException(nameof(keys));
            string?[] values = new string?[keys.Length];
            string path = ResolvePath(console);
            Dictionary<string, string> found = new(StringComparer.Ordinal);
            HashSet<string> requested = new(StringComparer.Ordinal);
            foreach (string? key in keys)
                if (key != null) requested.Add(key);
            if (requested.Count == 0) return values;

            lock (FileLock)
            {
                if (ForGame(console) is { } game)
                    foreach (string key in requested)
                        if (game.TryGetValue(key, out string? given)) found[key] = given;
                if (forRun != null)
                    foreach (string key in requested)
                        if (forRun.TryGetValue(key, out string? given)) found.TryAdd(key, given);
                try
                {
                    if (!File.Exists(path)) goto Done;

                    foreach (string line in File.ReadLines(path))
                    {
                        int separator = line.IndexOf(" = ", StringComparison.Ordinal);
                        if (separator < 0) continue;
                        string key = line[..separator];
                        if (requested.Contains(key)) found.TryAdd(key, line[(separator + 3)..]);
                        if (found.Count == requested.Count) break;
                    }
                }
                catch { }
            }

        Done:
            for (int i = 0; i < keys.Length; i++)
                if (keys[i] != null && found.TryGetValue(keys[i], out string? value)) values[i] = value;
            return values;
        }

        // Parse arbitrary settings text. This reader does not store defaults or inspect files.
        public static Dictionary<string, string> GetAllValuesFromString(string contents)
        {
            if (contents == null) throw new ArgumentNullException(nameof(contents));
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            using StringReader reader = new(contents);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                int separator = line.IndexOf(" = ", StringComparison.Ordinal);
                if (separator <= 0) continue;
                values[line[..separator]] = line[(separator + 3)..];
            }
            return values;
        }

        public static string?[] GetValuesFromString(string[] keys, string contents)
        {
            if (keys == null) throw new ArgumentNullException(nameof(keys));
            Dictionary<string, string> values = GetAllValuesFromString(contents);
            string?[] result = new string?[keys.Length];
            for (int i = 0; i < keys.Length; i++)
                if (keys[i] != null && values.TryGetValue(keys[i], out string? value)) result[i] = value;
            return result;
        }

        private static bool TrySetKeyValue(string key, string val, string? console)
        {
            string path = ResolvePath(console);
            lock (FileLock)
            {
                if (ForGame(console)?.TryGetValue(key, out string? given) == true && given == val) return true;
                if (forRun?.ContainsKey(key) == true)
                {
                    forRun[key] = val;
                    return true;
                }
                try
                {
                    string? folder = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                    string searchPrefix = $"{key} = ";
                    string newKeyValueLine = $"{key} = {val}";

                    List<string> updatedLines = File.Exists(path) ? new List<string>(File.ReadLines(path)) : [];
                    bool keyFound = false, changed = false;

                    for (int index = 0; index < updatedLines.Count; index++)
                    {
                        if (updatedLines[index].StartsWith(searchPrefix))
                        {
                            if (updatedLines[index] != newKeyValueLine) changed = true;
                            updatedLines[index] = newKeyValueLine;
                            keyFound = true;
                        }
                    }

                    if (!keyFound)
                    {
                        updatedLines.Add(newKeyValueLine);
                        changed = true;
                    }

                    if (changed) File.WriteAllLines(path, updatedLines);
                    return true;
                }
                catch { }
            }

            return false;
        }

        public static string? GetString(string key, string? console = null)
        {
            return TryGetKeyValue(key, console);
        }

        public static byte GetU8(string key, string? console = null)
        {
            string? val = TryGetKeyValue(key, console);
            return val != null && byte.TryParse(val, out byte result) ? result : (byte)0;
        }

        public static ushort GetU16(string key, string? console = null)
        {
            string? val = TryGetKeyValue(key, console);
            return val != null && ushort.TryParse(val, out ushort result) ? result : (ushort)0;
        }

        public static uint GetU32(string key, string? console = null)
        {
            string? val = TryGetKeyValue(key, console);
            return val != null && uint.TryParse(val, out uint result) ? result : 0u;
        }

        public static ulong GetU64(string key, string? console = null)
        {
            string? val = TryGetKeyValue(key, console);
            return val != null && ulong.TryParse(val, out ulong result) ? result : 0ul;
        }

        public static bool SetValue(string key, string val, string? console = null)
        {
            return TrySetKeyValue(key, val, console);
        }

        public static bool SetValue(string key, uint val, string? console = null)
        {
            return TrySetKeyValue(key, val.ToString(), console);
        }

        public static bool SetValue(string key, ulong val, string? console = null)
        {
            return TrySetKeyValue(key, val.ToString(), console);
        }

        // Write a group of settings together, preserving unrelated keys such as save slots.
        public static bool SetValues(IReadOnlyDictionary<string, string> settings, string? console = null)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (settings.Count == 0) return true;
            string path = ResolvePath(console);
            lock (FileLock)
            {
                // A page saves what it read: the game's own values stay out of the file.
                if (ForGame(console) is { } game)
                {
                    Dictionary<string, string> kept = new(StringComparer.Ordinal);
                    foreach (var (key, value) in settings)
                        if (!game.TryGetValue(key, out string? given) || given != value) kept[key] = value;
                    settings = kept;
                }
                if (forRun != null)
                {
                    Dictionary<string, string> kept = new(StringComparer.Ordinal);
                    foreach (var (key, value) in settings)
                        if (forRun.ContainsKey(key)) forRun[key] = value;
                        else kept[key] = value;
                    settings = kept;
                }
                try
                {
                    string? folder = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                    List<string> lines = File.Exists(path) ? new(File.ReadLines(path)) : [];
                    HashSet<string> updated = new(StringComparer.Ordinal);
                    bool changed = false;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        int separator = lines[i].IndexOf(" = ", StringComparison.Ordinal);
                        if (separator < 0) continue;
                        string key = lines[i][..separator];
                        if (!settings.TryGetValue(key, out string? value)) continue;
                        string line = $"{key} = {value}";
                        if (lines[i] != line) changed = true;
                        lines[i] = line;
                        updated.Add(key);
                    }
                    foreach (var setting in settings)
                        if (!updated.Contains(setting.Key))
                        {
                            lines.Add($"{setting.Key} = {setting.Value}");
                            changed = true;
                        }
                    if (changed) File.WriteAllLines(path, lines);
                }
                catch { return false; }
            }

            // Refresh the live panel only when its settings have actually been saved.
            // The notification is outside FileLock because the panel reads the same file.
            if (console == null && (settings.ContainsKey("sidepanel_size") ||
                settings.ContainsKey("sidepanel_position") || settings.ContainsKey("sidepanel_auto_hide")))
                SidePanelSettingsUpdated?.Invoke();
            if (console == null && (settings.ContainsKey("debug_metrics_enabled") ||
                settings.ContainsKey("debug_metrics_position")))
                MetricsSettingsUpdated?.Invoke();
            if (console == null && settings.ContainsKey(Input.ControllerSettings.DeviceKey(0)))
                SystemInputUpdated?.Invoke();
            if (console != null)
                ConsoleSettingsUpdated?.Invoke(console);
            return true;
        }

        // Remove several settings in one file operation (used for stale save slots).
        public static bool DeleteValues(string[] keys, string? console = null)
        {
            if (keys == null) throw new ArgumentNullException(nameof(keys));
            string path = ResolvePath(console);
            HashSet<string> remove = new(keys, StringComparer.Ordinal);
            if (remove.Count == 0) return true;

            lock (FileLock)
            {
                try
                {
                    if (!File.Exists(path)) return true;
                    List<string> lines = new(File.ReadLines(path));
                    int removed = lines.RemoveAll(line =>
                    {
                        int separator = line.IndexOf(" = ", StringComparison.Ordinal);
                        return separator >= 0 && remove.Contains(line[..separator]);
                    });
                    if (removed > 0) File.WriteAllLines(path, lines);
                    return true;
                }
                catch { return false; }
            }
        }

        public static bool DeleteValue(string key, string? console = null) => DeleteValues([key], console);

    }
}
