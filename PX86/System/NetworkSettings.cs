using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace PX86
{
    // UI-owned persistence for the shared network override file. Network emulators
    // read the same format directly and never depend on System/Settings.cfg.
    public static class NetworkSettings
    {
        public const string RelativePath = "Devices/Network/NetOverride.cfg";
        private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "Devices", "Network", "NetOverride.cfg");
        private static readonly string[] AddressKeys = ["ps2_ip", "sub_mask", "gateway"];

        internal const string DnsPortKey = "network_dns_port", DnsPortEnabledKey = "network_dns_port_enabled";
        private const int StandardDnsPort = 53;
        private static volatile int dnsPort = SavedDnsPort();

        // Where the consoles' DNS requests go: port 53, or the one of DNS Re-Port.
        public static int DnsPort => dnsPort;
        public static ushort RePort(ushort port) => port == StandardDnsPort ? (ushort)dnsPort : port;

        internal static void LoadOptions() => dnsPort = SavedDnsPort();

        private static int SavedDnsPort() => Settings.GetString(DnsPortEnabledKey) == "1" &&
            ushort.TryParse(Settings.GetString(DnsPortKey), out ushort port) && port != 0 ? port : StandardDnsPort;

        public readonly struct AddressOverride
        {
            public readonly string Address;
            public readonly bool Enabled;
            public AddressOverride(string address, bool enabled)
            {
                Address = address;
                Enabled = enabled;
            }
        }

        public static AddressOverride[] Load()
        {
            Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(FilePath))
            {
                foreach (string raw in File.ReadLines(FilePath))
                {
                    string line = StripComment(raw);
                    int equal = line.IndexOf('=');
                    if (equal <= 0) continue;
                    values[line[..equal].Trim()] = line[(equal + 1)..].Trim();
                }
            }

            bool masterEnabled = values.TryGetValue("enabled", out string? master) && bool.TryParse(master, out bool enabled) && enabled;
            AddressOverride[] result = new AddressOverride[AddressKeys.Length];
            for (int i = 0; i < AddressKeys.Length; i++)
            {
                string key = AddressKeys[i];
                string address = values.TryGetValue(key, out string? stored) && IsIPv4(stored) ? stored : "0.0.0.0";
                bool fieldEnabled = masterEnabled && values.TryGetValue(key, out string? original) &&
                    !string.IsNullOrWhiteSpace(original);
                if (values.TryGetValue(key + "_enabled", out string? flag) && bool.TryParse(flag, out bool set))
                    fieldEnabled = masterEnabled && set;
                result[i] = new AddressOverride(address, fieldEnabled);
            }
            return result;
        }

        public static bool Save(AddressOverride[] fields)
        {
            if (fields.Length != AddressKeys.Length) return false;
            foreach (AddressOverride field in fields)
                if (!IsIPv4(field.Address)) return false;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                List<string> lines = File.Exists(FilePath) ? new(File.ReadAllLines(FilePath)) : [];
                Dictionary<string, string> updates = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["enabled"] = Array.Exists(fields, field => field.Enabled) || HasLegacyDNS(lines) ? "true" : "false"
                };
                for (int i = 0; i < fields.Length; i++)
                {
                    updates[AddressKeys[i]] = fields[i].Address;
                    updates[AddressKeys[i] + "_enabled"] = fields[i].Enabled ? "true" : "false";
                }

                HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < lines.Count; i++)
                {
                    string line = StripComment(lines[i]);
                    int equal = line.IndexOf('=');
                    if (equal <= 0) continue;
                    string key = line[..equal].Trim();
                    if (!updates.TryGetValue(key, out string? value)) continue;
                    lines[i] = $"{key} = {value}";
                    found.Add(key);
                }
                foreach (KeyValuePair<string, string> update in updates)
                    if (!found.Contains(update.Key)) lines.Add($"{update.Key} = {update.Value}");
                File.WriteAllLines(FilePath, lines);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool HasLegacyDNS(List<string> lines)
        {
            foreach (string raw in lines)
            {
                string line = StripComment(raw);
                int equal = line.IndexOf('=');
                if (equal > 0 && line[..equal].Trim().Equals("dns", StringComparison.OrdinalIgnoreCase) &&
                    line[(equal + 1)..].Trim().Length > 0) return true;
            }
            return false;
        }

        private static string StripComment(string line)
        {
            int comment = line.IndexOf('#');
            int slash = line.IndexOf("//", StringComparison.Ordinal);
            if (slash >= 0 && (comment < 0 || slash < comment)) comment = slash;
            return (comment >= 0 ? line[..comment] : line).Trim();
        }

        public static bool IsIPv4(string value) =>
            IPAddress.TryParse(value, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
            value.Split('.').Length == 4 && Array.TrueForAll(value.Split('.'), part => part.Length > 0 &&
                part.Length <= 3 && byte.TryParse(part, out _));
    }
}
