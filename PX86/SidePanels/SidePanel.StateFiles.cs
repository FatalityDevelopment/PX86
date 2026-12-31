using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PX86
{
    public partial class SidePanel
    {
        private const int StateCount = 10;

        private static string StateDirectory(string console, string hash)
        {
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "SaveStates", hash);
        }

        internal static string[] ReadSlotNames(string directory)
        {
            string[] names = new string[StateCount];
            Array.Fill(names, string.Empty);
            string path = Path.Combine(directory, "Slots.cfg");
            if (!File.Exists(path)) return names;
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    int equals = line.IndexOf('=');
                    if (equals < 0) continue;
                    string key = line[..equals].Trim();
                    if (!key.StartsWith("slot", StringComparison.OrdinalIgnoreCase) ||
                        !int.TryParse(key.AsSpan(4), out int index) || index < 0 || index >= StateCount)
                        continue;
                    string value = line[(equals + 1)..].Trim();
                    if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                    {
                        value = value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
                        names[index] = value;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return names;
        }

        private static bool WriteSlotNames(string directory, string[] names)
        {
            string path = Path.Combine(directory, "Slots.cfg");
            string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(directory);
                string[] lines = new string[StateCount + 1];
                int lastSlot = ReadQuickPlayIndex(directory);
                lines[StateCount] = $"lastslot = {lastSlot}";
                for (int i = 0; i < StateCount; i++)
                {
                    string name = names[i].Replace('\r', ' ').Replace('\n', ' ')
                        .Replace("\\", "\\\\").Replace("\"", "\\\"");
                    lines[i] = $"slot{i} = \"{name}\"";
                }
                File.WriteAllLines(temporary, lines, new UTF8Encoding(false));
                File.Move(temporary, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool IsStateFileForGame(string? path, string console, string hash, int slot)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string expected = Path.Combine(StateDirectory(console, hash), $"Slot{slot}.sav");
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
        }

        // The main-menu Quick Play selector uses the same ten-slot file layout.
        public static (int Slot, string Name)[] GetQuickPlaySlots(string console, string fileName)
        {
            string name = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(name)) return [];
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)));
            string directory = StateDirectory(console, hash);
            // Most library titles have never been played. Avoid probing ten
            // individual state files and Slots.cfg in a nonexistent directory.
            if (!Directory.Exists(directory)) return [];
            string[] names = ReadSlotNames(directory);
            List<(int Slot, string Name)> slots = new();
            for (int i = 0; i < StateCount; i++)
                if (File.Exists(Path.Combine(directory, $"Slot{i}.sav")))
                    slots.Add((i, names[i].Length == 0 ? $"Slot {i}" : names[i]));
            return slots.ToArray();
        }

        // A numbered slot's file for a game, whether or not it has been saved yet.
        public static string StateSlotPath(string console, string fileName, int slot)
        {
            if (slot < 0 || slot >= StateCount || string.IsNullOrWhiteSpace(fileName)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            return Path.Combine(StateDirectory(console, hash), $"Slot{slot}.sav");
        }

        public static string GetQuickPlayPath(string console, string fileName, int slot)
        {
            if (slot < 0 || slot >= StateCount || string.IsNullOrWhiteSpace(fileName)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            string path = Path.Combine(StateDirectory(console, hash), $"Slot{slot}.sav");
            return File.Exists(path) ? path : string.Empty;
        }

        public static int GetQuickPlayIndex(string console, string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return -1;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            return ReadQuickPlayIndex(StateDirectory(console, hash));
        }

        private static int ReadQuickPlayIndex(string directory)
        {
            try
            {
                string path = Path.Combine(directory, "Slots.cfg");
                if (File.Exists(path))
                    foreach (string line in File.ReadLines(path))
                    {
                        int equals = line.IndexOf('=');
                        if (equals < 0 || !line[..equals].Trim().Equals("lastslot", StringComparison.OrdinalIgnoreCase)) continue;
                        if (int.TryParse(line[(equals + 1)..].Trim(), out int index) && index >= 0 && index < StateCount)
                            return index;
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return -1;
        }

        public static bool SetQuickPlayIndex(string console, string fileName, int slot)
        {
            if (slot < 0 || slot >= StateCount || string.IsNullOrWhiteSpace(fileName)) return false;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            string directory = StateDirectory(console, hash);
            if (!File.Exists(Path.Combine(directory, $"Slot{slot}.sav"))) return false;
            string path = Path.Combine(directory, "Slots.cfg");
            try
            {
                Directory.CreateDirectory(directory);
                List<string> lines = File.Exists(path) ? new List<string>(File.ReadAllLines(path)) : [];
                lines.RemoveAll(line => line.Split('=')[0].Trim().Equals("lastslot", StringComparison.OrdinalIgnoreCase));
                lines.Add($"lastslot = {slot}");
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // System Settings > Gameplay > Screenshots; relative paths are under the application.
        internal static string NewScreenshotPath(string console)
        {
            string folder = Settings.GetString("gameplay_screenshot_folder") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(folder)) folder = "Screenshots";
            return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, folder, console + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png"));
        }
    }
}
