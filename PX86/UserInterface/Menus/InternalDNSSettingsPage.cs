using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    internal sealed class InternalDNSSettingsPage : SettingsPage
    {
        private static readonly string RoutingPath = Path.Combine(AppContext.BaseDirectory, "Devices", "Network", "DNSRouting.cfg");
        private readonly List<Entry> servers = new();
        private readonly List<Entry> routes = new();
        private readonly List<string> preserved = new();
        private int selectedServer = -1;
        private int selectedRoute = -1;
        private int editingIndex = -1;
        private EditType editing;

        private enum EditType { None, Server, Route }

        private sealed class Entry
        {
            public string Name = string.Empty;
            public string Target = string.Empty;
        }

        public InternalDNSSettingsPage() : base(null, "Internal DNS")
        {
            Section("Internal DNS");
            Toggle("dns_enabled", string.Empty);

            Subsection("Servers");
            EntryList("Server Name", "Server IP", ServerRows, () => selectedServer, index => selectedServer = index);
            ActionButtons(["Add", "Edit", "Delete"], [AddServer, EditServer, DeleteServer],
                [() => true, () => selectedServer >= 0, () => selectedServer >= 0]);
            Heading("Server", () => editing == EditType.Server);
            TextField("dns_edit_server_name", "Server Name", visible: () => editing == EditType.Server);
            TextField("dns_edit_server_ip", "Server IP", visible: () => editing == EditType.Server);
            ActionButtons(["Save", "Cancel"], [SaveEditing, CancelEditing], [() => true, () => true],
                () => editing == EditType.Server);

            Subsection("Routes");
            EntryList("Domain Name", "Route Target", RouteRows, () => selectedRoute, index => selectedRoute = index);
            ActionButtons(["Add", "Edit", "Delete"], [AddRoute, EditRoute, DeleteRoute],
                [() => true, () => selectedRoute >= 0, () => selectedRoute >= 0]);
            Heading("Route", () => editing == EditType.Route);
            TextField("dns_edit_route_name", "Domain Name", visible: () => editing == EditType.Route);
            TextField("dns_edit_route_target", "Route Target", visible: () => editing == EditType.Route);
            ActionButtons(["Save", "Cancel"], [SaveEditing, CancelEditing], [() => true, () => true],
                () => editing == EditType.Route);
        }

        private (string First, string Second)[] ServerRows() => servers.Select(entry => (entry.Name, entry.Target)).ToArray();
        private (string First, string Second)[] RouteRows() => routes.Select(entry => (entry.Name, entry.Target)).ToArray();

        public override void OnSelected()
        {
            servers.Clear();
            routes.Clear();
            preserved.Clear();
            selectedServer = selectedRoute = -1;
            editing = EditType.None;
            editingIndex = -1;
            LoadSettings(string.Empty);
            Set("dns_enabled", "0", false);

            if (File.Exists(RoutingPath))
            {
                try
                {
                    List<string> normalized = new();
                    foreach (string line in File.ReadLines(RoutingPath))
                    {
                        string value = StripComments(line).Trim();
                        int equals = value.IndexOf('=');
                        if (equals <= 0)
                        {
                            preserved.Add(line);
                            continue;
                        }

                        string key = value[..equals].Trim();
                        string target = value[(equals + 1)..].Trim();
                        if (key.Length == 0 || target.Length == 0)
                        {
                            preserved.Add(line);
                            continue;
                        }
                        normalized.Add($"{key} = {target}");
                    }

                    // Keep the existing Settings configurator authoritative for key/value parsing.
                    Dictionary<string, string> entries = global::PX86.Settings.GetAllValuesFromString(string.Join('\n', normalized));
                    foreach (KeyValuePair<string, string> value in entries)
                    {
                        if (value.Key.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                        {
                            Set("dns_enabled", value.Value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Value == "1" ? "1" : "0", false);
                            continue;
                        }

                        bool server = value.Key.StartsWith("server ", StringComparison.OrdinalIgnoreCase);
                        string name = server ? value.Key[7..].Trim() : value.Key;
                        if (name.Length >= 2 && name[0] == '"' && name[^1] == '"')
                        {
                            Entry entry = new() { Name = name[1..^1], Target = value.Value };
                            (server ? servers : routes).Add(entry);
                        }
                        else preserved.Add($"{value.Key} = {value.Value}");
                    }
                }
                catch (IOException) { ShowNotice("Unable to read DNSRouting.cfg."); }
                catch (UnauthorizedAccessException) { ShowNotice("Unable to read DNSRouting.cfg."); }
            }
            if (servers.Count > 0) selectedServer = 0;
            if (routes.Count > 0) selectedRoute = 0;
            DiscardPendingChanges();
        }

        public override void OnDeselected() { }

        private void AddServer() => BeginEditing(EditType.Server, -1);
        private void EditServer() { if (selectedServer >= 0 && selectedServer < servers.Count) BeginEditing(EditType.Server, selectedServer); }
        private void DeleteServer()
        {
            if (selectedServer < 0 || selectedServer >= servers.Count) return;
            CancelEditing();
            servers.RemoveAt(selectedServer);
            selectedServer = servers.Count == 0 ? -1 : Math.Min(selectedServer, servers.Count - 1);
        }

        private void AddRoute() => BeginEditing(EditType.Route, -1);
        private void EditRoute() { if (selectedRoute >= 0 && selectedRoute < routes.Count) BeginEditing(EditType.Route, selectedRoute); }
        private void DeleteRoute()
        {
            if (selectedRoute < 0 || selectedRoute >= routes.Count) return;
            CancelEditing();
            routes.RemoveAt(selectedRoute);
            selectedRoute = routes.Count == 0 ? -1 : Math.Min(selectedRoute, routes.Count - 1);
        }

        private void BeginEditing(EditType type, int index)
        {
            FinishSettingsEdit();
            editing = type;
            editingIndex = index;
            Entry? entry = index < 0 ? null : (type == EditType.Server ? servers : routes)[index];
            string prefix = type == EditType.Server ? "dns_edit_server_" : "dns_edit_route_";
            Set(prefix + "name", entry?.Name ?? string.Empty, false);
            Set(prefix + (type == EditType.Server ? "ip" : "target"), entry?.Target ?? string.Empty, false);
        }

        private void CancelEditing()
        {
            FinishSettingsEdit();
            editing = EditType.None;
            editingIndex = -1;
        }

        private void SaveEditing()
        {
            if (editing == EditType.None) return;
            FinishSettingsEdit();
            bool server = editing == EditType.Server;
            string prefix = server ? "dns_edit_server_" : "dns_edit_route_";
            string name = Value(prefix + "name").Trim();
            string target = Value(prefix + (server ? "ip" : "target")).Trim();
            if (name.Length == 0 || target.Length == 0 || name.Contains('"') || name.Contains('=') ||
                name.Contains('#') || name.Contains(';') || name.Contains("//", StringComparison.Ordinal) ||
                target.Contains('"') || target.Contains('#') || target.Contains(';') ||
                target.Contains("//", StringComparison.Ordinal) || target.Contains('='))
            {
                ShowNotice("Invalid DNS entry.");
                return;
            }
            if (server && !NetworkSettings.IsIPv4(target))
            {
                ShowNotice("Server IP must be a valid IPv4 address.");
                return;
            }

            List<Entry> list = server ? servers : routes;
            if (list.Where((entry, index) => index != editingIndex).Any(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowNotice("That DNS name already exists.");
                return;
            }
            if (editingIndex >= 0)
            {
                list[editingIndex].Name = name;
                list[editingIndex].Target = target;
            }
            else list.Add(new Entry { Name = name, Target = target });
            if (server) selectedServer = editingIndex >= 0 ? editingIndex : list.Count - 1;
            else selectedRoute = editingIndex >= 0 ? editingIndex : list.Count - 1;
            editing = EditType.None;
            editingIndex = -1;
        }

        internal bool Apply()
        {
            if (editing != EditType.None)
            {
                SaveEditing();
                if (editing != EditType.None) return false;
            }
            FinishSettingsEdit();
            List<string> output = ["enabled = " + (IsOn("dns_enabled") ? "true" : "false")];
            foreach (Entry entry in servers)
                output.Add($"server \"{entry.Name}\" = {entry.Target}");
            foreach (Entry entry in routes)
                output.Add($"\"{entry.Name}\" = {entry.Target}");
            output.AddRange(preserved);

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RoutingPath)!);
                File.WriteAllLines(RoutingPath, output);
                DiscardPendingChanges();
                return true;
            }
            catch (IOException) { ShowNotice("Unable to save DNSRouting.cfg."); return false; }
            catch (UnauthorizedAccessException) { ShowNotice("Unable to save DNSRouting.cfg."); return false; }
        }

        private static string StripComments(string line)
        {
            int hash = line.IndexOf('#');
            int semicolon = line.IndexOf(';');
            int slash = line.IndexOf("//", StringComparison.Ordinal);
            if (semicolon >= 0 && (hash < 0 || semicolon < hash)) hash = semicolon;
            if (slash >= 0 && (hash < 0 || slash < hash)) hash = slash;
            return hash < 0 ? line : line[..hash];
        }
    }
}
