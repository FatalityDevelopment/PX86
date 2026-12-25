using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PX86.Menus.ConsoleSettings
{
    // First Boot asks where a console's system software comes from: PX86 has its own, or the user
    // has the files of a real console. It uses the page's own rows for the files. What is changed
    // there waits until First Boot is finished.
    public abstract partial class SettingsPage
    {
        private const int SetupHeight = 256;
        private const string RenderSizeKey = "render_size";
        private const string SystemKey = "setup_system", ProvidedSystem = "PX86", OwnSystem = "My Own Files";

        private bool setup, setupRowsAdded;
        private string initialRenderSize = string.Empty;

        // The rows of the files. A console without any has nothing to set up.
        protected virtual string[] SetupFiles => [];
        // Otherwise PX86 stands in for each file that is missing.
        protected virtual bool SetupNeedsEveryFile => true;
        internal string SetupText => SetupIntroduction;
        protected virtual string SetupIntroduction =>
            $"PX86 has its own system software for the {ConsoleName}, so games need no files from you. You can also use the files of your own console.";
        protected virtual string ProvidedSystemHelp => "Games start directly, without the console's start-up screen.";
        protected virtual string OwnSystemHelp => "Files copied from your own console. They bring its start-up screen and menus.";
        protected virtual bool UsesOwnSystem => IsOn("use_bios");
        protected virtual void UseOwnSystem(bool own) => Set("use_bios", own ? "1" : "0");

        internal bool HasSetup => SetupFiles.Length != 0;
        internal bool HasRenderSize => defaults.ContainsKey(RenderSizeKey);

        private int SectionCount => setup ? 0 : sections.Count;
        private bool OwnSystemChosen => Is(SystemKey, OwnSystem);
        private bool HasSystemFiles => SetupNeedsEveryFile ? Array.TrueForAll(SetupFiles, file => Value(file).Length != 0) : Array.Exists(SetupFiles, file => Value(file).Length != 0);
        private bool InSelection(Row row) => !setup ? !row.SetupOnly : row.SetupOnly || OwnSystemChosen && Array.IndexOf(SetupFiles, row.Key) >= 0;

        internal void BeginSetup()
        {
            if (HasSetup && !setupRowsAdded)
            {
                setupRowsAdded = true;
                rows.InsertRange(0,
                [
                    new Row { Type = Kind.Choice, Key = SystemKey, Label = "System Software", Options = [ProvidedSystem, OwnSystem], SetupOnly = true },
                    new Row { Type = Kind.Note, Caption = () => OwnSystemChosen ? OwnSystemHelp : ProvidedSystemHelp, Height = 24, SetupOnly = true }
                ]);
                rows.Add(new Row { Type = Kind.Note, Label = "PX86's own software is used until " + (SetupNeedsEveryFile && SetupFiles.Length > 1 ? "every" : "a") + " file is chosen.",
                    Height = 24, SetupOnly = true, VisibleWhen = () => OwnSystemChosen && !HasSystemFiles });
            }
            setup = true;
            OnSelected();
            if (HasSetup) Set(SystemKey, UsesOwnSystem ? OwnSystem : ProvidedSystem, false);
            pending.Clear(); // Only what is changed here is saved.
            initialRenderSize = Value(RenderSizeKey);
        }

        internal void CloseSetupPopups() => ClosePopups();

        internal void EndSetup()
        {
            ClosePopups();
            pending.Clear();
            setup = false;
        }

        internal bool SaveSetup()
        {
            ClosePopups();
            // Without the files the console would not start.
            if (HasSetup && OwnSystemChosen && !HasSystemFiles && (pending.Contains(SystemKey) || Array.Exists(SetupFiles, pending.Contains))) UseOwnSystem(false);
            pending.Remove(SystemKey);
            OnDeselected();
            return pending.Count == 0;
        }

        // The render size for a picture of this many lines: 0 is the console's own size, null
        // what it was before. A console with fixed sizes takes the first that is high enough.
        internal void PresetRenderSize(int? lines)
        {
            if (!HasRenderSize) return;
            Row row = rows.Find(item => item.Key == RenderSizeKey)!;
            string[] sizes = DropOptions(row);
            string size = lines switch
            {
                null => initialRenderSize,
                0 => sizes[0],
                _ => sizes.FirstOrDefault(option => option.Contains($"({lines}p", StringComparison.Ordinal) ||
                        option.Contains($", {lines}p)", StringComparison.Ordinal)) ??
                    sizes.FirstOrDefault(option => LinesOf(option) >= lines) ?? sizes[^1]
            };
            SetChanged(RenderSizeKey, size);
        }

        // "480x320 (2x)" has 320.
        private static int LinesOf(string size)
        {
            string[] parts = size.Split(' ')[0].Split('x');
            return parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int lines) ? lines : 0;
        }
    }
}
