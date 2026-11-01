using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace PX86.PS2Emulator
{
    // DNAS templates retained from the original PS2 serial database.
    // Title, artwork and general game identification are owned by PX86.GameDatabase.
    // Move this data into the shared database when the DNAS integration is migrated.
    public static class ELFSerials
    {
        private const string ResourceSuffix = "BootLoader.ELFSerialDatabase.json";
        private static readonly Dictionary<string, string> dnasBySerial = LoadDatabase();

        public static string? GetDNASIDBySerial(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial))
                return null;

            string key = serial.Trim().ToUpperInvariant().Replace('_', '-');
            if (key.Contains('-'))
                key = key.Replace(".", string.Empty);

            return dnasBySerial.TryGetValue(key, out string? value) ? value : null;
        }

        private static Dictionary<string, string> LoadDatabase()
        {
            Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
            Assembly assembly = typeof(ELFSerials).Assembly;
            string? resource = null;
            foreach (string name in assembly.GetManifestResourceNames())
            {
                if (name.EndsWith(ResourceSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    resource = name;
                    break;
                }
            }

            if (resource == null)
                return result;

            using Stream? stream = assembly.GetManifestResourceStream(resource);
            if (stream == null)
                return result;

            try
            {
                Dictionary<string, string>? loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
                if (loaded == null)
                    return result;

                foreach (KeyValuePair<string, string> entry in loaded)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                        result[entry.Key] = entry.Value;
                }
            }
            catch (JsonException) { }
            catch (IOException) { }

            return result;
        }
    }
}
