using System.Text.Json;
using System.Text.Json.Nodes;
using PX86.Menus.ConsoleSettings;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// The active console's settings, as its settings page declares and stores them.
internal static partial class Cdp
{
    private static void RegisterSettings()
    {
        Handle<V1.GetSettingsRequest, V1.GetSettingsReply>("Settings/Get", (request, cancel) => Task.FromResult(GetSettings(request)));
        Handle<V1.SetSettingsRequest, V1.SetSettingsReply>("Settings/Set", (request, cancel) => Task.FromResult(SetSettings(request)));
        Handle<V1.ResetSettingsRequest, V1.ResetSettingsReply>("Settings/Reset", (request, cancel) => Task.FromResult(ResetSettings(request)));
    }

    // The page of the active console: pages belong to the UI, so a windowless run has none.
    private static (ConsoleSettingsPage Page, SettingsPage.SettingInfo[] Schema)? SettingsOf(Consoles console)
    {
        if (SettingsPage.PageFor(console) is not { ConsoleName: not null } page) return null;
        return (page, page.SettingSchema());
    }

    private static (ConsoleSettingsPage Page, SettingsPage.SettingInfo[] Schema) ActiveSettings()
    {
        if (GameConsole.ActiveConsole == null) throw RpcError.Unavailable("No active debug target");
        return SettingsOf(GameConsole.ActiveType) ?? throw RpcError.Unsupported();
    }

    // JSON Schema (draft 2020-12): one property per stored key; x-cdp-section groups them as the page does.
    internal static string SettingsSchemaJson(Consoles console)
    {
        if (SettingsOf(console) is not { } settings) return "";
        var properties = new JsonObject();
        foreach (var setting in settings.Schema)
        {
            var property = new JsonObject { ["title"] = setting.Label };
            switch (setting.Type)
            {
                case SettingsPage.SettingType.Toggle:
                    property["type"] = "boolean";
                    property["default"] = setting.Default == "1";
                    break;
                case SettingsPage.SettingType.Integer:
                    property["type"] = "integer";
                    property["minimum"] = 0;
                    if (setting.Maximum >= 0) property["maximum"] = setting.Maximum;
                    if (ulong.TryParse(setting.Default, out ulong number)) property["default"] = number;
                    break;
                case SettingsPage.SettingType.Choice:
                    property["type"] = "string";
                    property["enum"] = new JsonArray(setting.Options.Select(option => (JsonNode)option!).ToArray());
                    property["default"] = setting.Default;
                    break;
                default:
                    property["type"] = "string";
                    property["default"] = setting.Default;
                    break;
            }
            if (setting.Section.Length != 0) property["x-cdp-section"] = setting.Section;
            if (setting.Secret) property["writeOnly"] = true;
            properties[setting.Key] = property;
        }
        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = settings.Page.Title, ["type"] = "object", ["properties"] = properties
        }.ToJsonString();
    }

    private static string ValueJson(SettingsPage.SettingInfo setting, string value) => setting.Type switch
    {
        SettingsPage.SettingType.Toggle => value == "1" ? "true" : "false",
        SettingsPage.SettingType.Integer when ulong.TryParse(value, out ulong number) => number.ToString(),
        _ => JsonSerializer.Serialize(value)
    };

    private static V1.GetSettingsReply GetSettings(V1.GetSettingsRequest request)
    {
        var (page, schema) = ActiveSettings();
        var known = schema.ToDictionary(setting => setting.Key, StringComparer.Ordinal);
        string[] keys = request.Keys.Count == 0 ? known.Keys.ToArray() : request.Keys.ToArray();
        foreach (string key in keys)
            if (!known.ContainsKey(key)) throw RpcError.Invalid("Unknown setting: " + key);
        string?[] stored = global::PX86.Settings.GetValues(keys, page.ConsoleName);
        var reply = new V1.GetSettingsReply { SchemaJson = SettingsSchemaJson(GameConsole.ActiveType) };
        for (int i = 0; i < keys.Length; i++)
        {
            var setting = known[keys[i]];
            if (!setting.Secret) reply.ValuesJson[keys[i]] = ValueJson(setting, stored[i] ?? setting.Default);
        }
        return reply;
    }

    // The stored text of a JSON value, or why it is refused.
    private static string? StoredValue(SettingsPage.SettingInfo setting, string json, out string error)
    {
        error = "";
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException) { error = "not JSON"; return null; }
        if (node is not JsonValue value) { error = "not a JSON scalar"; return null; }
        switch (setting.Type)
        {
            case SettingsPage.SettingType.Toggle:
                if (value.TryGetValue(out bool flag)) return flag ? "1" : "0";
                error = "expected true or false";
                return null;
            case SettingsPage.SettingType.Integer:
                if (value.TryGetValue(out ulong number) && (setting.Maximum < 0 || number <= (ulong)setting.Maximum))
                    return number.ToString();
                error = setting.Maximum < 0 ? "expected a whole number" : $"expected 0 to {setting.Maximum}";
                return null;
            default:
                if (!value.TryGetValue(out string? text)) { error = "expected a string"; return null; }
                if (text.Contains('\n') || text.Contains('\r') || text.Contains('\0')) { error = "line breaks are not allowed"; return null; }
                if (setting.Type == SettingsPage.SettingType.Choice && !setting.Options.Contains(text))
                {
                    error = "not one of the choices";
                    return null;
                }
                return text;
        }
    }

    private static V1.SetSettingsReply SetSettings(V1.SetSettingsRequest request)
    {
        var (page, schema) = ActiveSettings();
        var known = schema.ToDictionary(setting => setting.Key, StringComparer.Ordinal);
        var reply = new V1.SetSettingsReply();
        Dictionary<string, string> updates = new(StringComparer.Ordinal);
        foreach (var (key, json) in request.ValuesJson)
        {
            if (!known.TryGetValue(key, out var setting)) { reply.Errors[key] = "unknown setting"; continue; }
            if (StoredValue(setting, json, out string error) is string value) updates[key] = value;
            else reply.Errors[key] = error;
        }
        if (updates.Count == 0) return reply;
        if (!global::PX86.Settings.SetValues(updates, page.ConsoleName)) throw RpcError.Unavailable("Unable to save console settings");
        // A running game read its settings at launch.
        if (CdpContext.Active(game: false).Loaded) reply.NeedsRestart.AddRange(updates.Keys);
        return reply;
    }

    private static V1.ResetSettingsReply ResetSettings(V1.ResetSettingsRequest request)
    {
        var (page, schema) = ActiveSettings();
        string[] keys = request.Keys.Count == 0 ? schema.Select(setting => setting.Key).ToArray() : request.Keys.ToArray();
        foreach (string key in keys)
            if (!schema.Any(setting => setting.Key == key)) throw RpcError.Invalid("Unknown setting: " + key);
        // Without a stored value the page's own default applies.
        if (!global::PX86.Settings.DeleteValues(keys, page.ConsoleName)) throw RpcError.Unavailable("Unable to save console settings");
        return new V1.ResetSettingsReply();
    }
}
