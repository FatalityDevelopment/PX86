using System;
using System.Collections.Generic;
using System.Linq;

namespace PX86.Menus.ConsoleSettings
{
    // What a page stores, for clients that edit settings without the page (the debugger).
    // Rows and defaults are fixed once the page is built; values always come from the file.
    public abstract partial class SettingsPage
    {
        internal enum SettingType { Text, Toggle, Choice, Integer }

        internal readonly record struct SettingInfo(string Key, string Label, string Section, SettingType Type,
            string Default, string[] Options, int Maximum, bool Secret);

        internal SettingInfo[] SettingSchema()
        {
            Dictionary<string, SettingInfo> described = new(StringComparer.Ordinal);
            string section = string.Empty;
            foreach (Row row in rows)
            {
                if (row.Type == Kind.Section) section = row.Label;
                if (row.Key.Length == 0 || !defaults.ContainsKey(row.Key)) continue;
                (SettingType type, string[] options, int maximum) = row.Type switch
                {
                    Kind.Toggle or Kind.ActionToggle or Kind.ScreenPosition => (SettingType.Toggle, Array.Empty<string>(), 0),
                    Kind.Choice or Kind.ScreenLayout or Kind.Dropdown when row.OptionsProvider == null =>
                        (SettingType.Choice, row.Options.Except(row.GroupHeaders).ToArray(), 0),
                    Kind.Slider or Kind.Turbo => (SettingType.Integer, Array.Empty<string>(), row.Maximum),
                    Kind.Number => (SettingType.Integer, Array.Empty<string>(), -1),
                    _ => (SettingType.Text, Array.Empty<string>(), 0)
                };
                described.TryAdd(row.Key, new SettingInfo(row.Key, row.Label, section, type, defaults[row.Key],
                    options, maximum, row.Masked));
                if (row.Type == Kind.ScreenPosition)
                    described.TryAdd(row.AuxKey, new SettingInfo(row.AuxKey, row.Hint, section, SettingType.Choice,
                        defaults[row.AuxKey], row.Options, 0, false));
            }
            // Keys a row keeps beside its main one (bindings, enable flags, levels).
            foreach (var (key, initial) in defaults)
                described.TryAdd(key, new SettingInfo(key, key, string.Empty, SettingType.Text, initial, [], 0, false));
            return described.Values.ToArray();
        }

        // The settings page of each console the UI registered.
        private static readonly Dictionary<Consoles, ConsoleSettingsPage> registered = new();
        private static readonly object registeredLock = new();

        internal static void RegisterPage(Consoles console, ConsoleSettingsPage page)
        {
            lock (registeredLock) registered[console] = page;
        }

        internal static ConsoleSettingsPage? PageFor(Consoles console)
        {
            lock (registeredLock) return registered.GetValueOrDefault(console);
        }
    }
}
