using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PX86
{
    // A console's code lists. Each is a file of its own, with the game it is for and its codes;
    // the archive knows them all, where they are and which one a game uses.
    internal sealed class CodeListArchive
    {
        internal sealed class Code
        {
            private string? problem, offProblem;
            private bool isChecked, isOffChecked;
            public readonly string Name, Text; // Without text it is a heading.
            public readonly string Off; // Undoes the code, or empty.
            public readonly string Author; // Or empty.
            public bool On;

            public Code(string name, string text, string? off = null, string? author = null, bool on = false)
            {
                Name = name;
                Text = text;
                Off = off ?? string.Empty;
                Author = author ?? string.Empty;
                On = on;
            }

            public string? OffProblem
            {
                get
                {
                    if (!isOffChecked) offProblem = Off.Length == 0 ? null : CheatText.Problem(Off);
                    isOffChecked = true;
                    return offProblem;
                }
            }

            public PatchFile.Entry Entry => new() { Name = Name, Code = Text, Off = Off, Author = Author };

            public bool Heading => Text.Length == 0;

            // Why the console cannot run it, or null.
            public string? Problem
            {
                get
                {
                    if (!isChecked) problem = Heading ? null : CheatText.Problem(Text);
                    isChecked = true;
                    return problem;
                }
            }

            public bool CanRun => !Heading && Problem == null;
        }

        internal sealed class CodeList
        {
            public string Name = string.Empty, Path = string.Empty;
            public CodeGameInfo Game;
            public bool InUse; // By its game.
            private bool unreadable;
            private List<Code>? codes;

            // Read from the file when they are first asked for.
            public List<Code> Codes
            {
                get
                {
                    if (codes != null) return codes;
                    codes = new();
                    unreadable = PX86File.Load(Path, PX86FileType.CodeList, reader => ReadList(reader), reader => codes.Add(ReadCode(reader))) != PX86File.Result.Read;
                    if (unreadable) codes.Clear();
                    return codes;
                }
                init => codes = value;
            }

            public bool Unreadable => Codes.Count == 0 && unreadable;
        }

        private const string ArchiveFile = "ListLibrary.clb", ListFolder = "Lists", ListExtension = ".clb", OffMark = " [OFF]";
        internal const int MaxListName = 64, MaxCodeName = 96;

        private readonly string folder;
        private readonly Consoles type;
        private bool unreadable;
        internal readonly List<CodeList> Lists = new();

        private CodeListArchive(Consoles type, string folder)
        {
            this.type = type;
            this.folder = folder;
        }

        // Where a console keeps its code lists and the libraries of its games' codes.
        internal static string Folder(string console) => Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "Cheats");

        internal static CodeListArchive Open(Consoles type, string console)
        {
            CodeListArchive archive = new(type, console.Length == 0 ? string.Empty : Folder(console));
            if (console.Length == 0) return archive;
            archive.unreadable = PX86File.Load(Path.Combine(archive.folder, ArchiveFile), PX86FileType.CodeListArchive, _ => { }, reader =>
            {
                CodeList list = new() { Game = PX86File.ReadGame(reader), Name = PX86File.ReadText(reader), Path = Path.Combine(archive.folder, PX86File.ReadText(reader)), InUse = reader.ReadByte() != 0 };
                archive.Lists.Add(list);
            }) == PX86File.Result.Unreadable;
            if (archive.unreadable) archive.Lists.Clear();
            return archive;
        }

        // Takes in the lists that were put in the folder, and forgets those whose file is gone.
        internal void Refresh()
        {
            Lists.RemoveAll(list => !File.Exists(list.Path));
            HashSet<string> known = new(Lists.Select(list => Path.GetFullPath(list.Path)), StringComparer.OrdinalIgnoreCase);
            string lists = Path.Combine(folder, ListFolder);
            try
            {
                foreach (string file in Directory.Exists(lists) ? Directory.GetFiles(lists, "*" + ListExtension) : [])
                {
                    if (known.Contains(Path.GetFullPath(file))) continue;
                    CodeList list = new() { Path = file };
                    if (PX86File.Load(file, PX86FileType.CodeList, reader => (list.Game, list.Name) = ReadList(reader), null) != PX86File.Result.Read) continue;
                    if (Find(list.Name, list.Game) != null) list.Name = FreeName(list.Name, list.Game);
                    Lists.Add(list);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Sort();
        }

        // A game file that was renamed takes its lists with it: they know the game's title too.
        internal void Follow(IReadOnlyList<(string Title, string File)> games)
        {
            bool changed = false;
            foreach (CodeList list in Lists)
            {
                if (list.Game.File.Length == 0 || games.Any(game => SameFile(game.File, list.Game.File))) continue;
                var renamed = games.Where(game => string.Equals(game.Title, list.Game.Title, StringComparison.OrdinalIgnoreCase)).ToList();
                if (renamed.Count != 1) continue;
                list.Game = list.Game with { File = Path.GetFileName(renamed[0].File) };
                Save(list);
                changed = true;
            }
            if (changed) SaveArchive();
        }

        private void Sort() => Lists.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));

        internal static bool SameFile(string a, string b) => string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);

        private static (CodeGameInfo Game, string Name) ReadList(BinaryReader reader) => (PX86File.ReadGame(reader), PX86File.ReadText(reader));

        private static Code ReadCode(BinaryReader reader)
        {
            bool on = reader.ReadByte() != 0;
            string name = PX86File.ReadText(reader), author = PX86File.ReadText(reader);
            return new Code(name, PX86File.ReadCode(reader), PX86File.ReadCode(reader), author, on);
        }

        // The entries of a list that is somewhere else.
        internal static List<PatchFile.Entry>? ReadEntries(BinaryReader reader)
        {
            List<PatchFile.Entry> entries = new();
            return PX86File.Read(reader, PX86FileType.CodeList, file => ReadList(file), file => entries.Add(ReadCode(file).Entry)) ? entries : null;
        }

        internal CodeList? InUse(string gameFile) => gameFile.Length == 0 ? null : Lists.Find(list => list.InUse && SameFile(list.Game.File, gameFile));

        // Without a list the game uses none.
        internal void Use(string gameFile, CodeList? used)
        {
            foreach (CodeList list in Lists)
                if (list == used || SameFile(list.Game.File, gameFile)) list.InUse = list == used;
        }

        // The codes that are on, for the console's cheat engine.
        internal static void AppendEnabled(Consoles type, string console, string gameFile, List<PatchFile.Entry> entries)
        {
            entries.InsertRange(0, turnedOff);
            foreach (Code code in Open(type, console).InUse(gameFile ?? string.Empty)?.Codes ?? [])
            {
                if (!code.On || !code.CanRun) continue;
                entries.Add(new PatchFile.Entry { Name = code.Name, Code = code.Text });
                // An OFF code on a button is part of the running code.
                if (code.Off.Length != 0 && code.OffProblem == null && CheatText.ButtonPair(code.Text, code.Off))
                    entries.Add(new PatchFile.Entry { Name = code.Name + OffMark, Code = code.Off });
            }
        }

        private static List<PatchFile.Entry> turnedOff = [];

        // Hands the codes that are on to the running game, and the OFF codes of those that were
        // turned off, to run once.
        internal static void Apply(List<PatchFile.Entry> off)
        {
            turnedOff = off;
            try { GameConsole.ActiveConsole?.ApplyPatches(); }
            finally { turnedOff = []; }
        }

        // A code's OFF code follows it in text, under the same name with a mark.
        internal static List<PatchFile.Entry> Join(List<PatchFile.Entry> entries)
        {
            List<PatchFile.Entry> joined = new(entries.Count);
            foreach (PatchFile.Entry entry in entries)
            {
                PatchFile.Entry before = joined.Count == 0 ? default : joined[^1];
                if (entry.Code.Length != 0 && !string.IsNullOrEmpty(before.Code) && string.IsNullOrEmpty(before.Off) &&
                    string.Equals(entry.Name, before.Name + OffMark, StringComparison.OrdinalIgnoreCase))
                    joined[^1] = before with { Off = entry.Code };
                else joined.Add(entry);
            }
            return joined;
        }

        internal static IEnumerable<PatchFile.Entry> Split(IEnumerable<Code> codes)
        {
            foreach (Code code in codes)
            {
                yield return new PatchFile.Entry { Name = code.Name, Code = code.Text };
                if (code.Off.Length != 0) yield return new PatchFile.Entry { Name = code.Name + OffMark, Code = code.Off };
            }
        }

        internal CodeList? Find(string name, CodeGameInfo game) =>
            Lists.Find(list => string.Equals(list.Name, name, StringComparison.OrdinalIgnoreCase) && SameFile(list.Game.File, game.File));

        // Null when a list of the game can have the name.
        internal string? NameProblem(string name, CodeGameInfo game, CodeList? renamed = null)
        {
            if (name.Length == 0) return "Enter a name for the list.";
            return Find(name, game) is { } same && same != renamed ? $"There is already a list named '{same.Name}'." : null;
        }

        internal string FreeName(string wanted, CodeGameInfo game)
        {
            string name = string.Join(' ', wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (name.Length > MaxListName) name = name[..MaxListName].TrimEnd();
            if (name.Length == 0) name = "Codes";
            string free = name;
            for (int i = 2; Find(free, game) != null; i++) free = $"{name} ({i})";
            return free;
        }

        // The file is named after the list. Another list may have the name, for another game.
        private string FreePath(string wanted, string? current = null)
        {
            string name = string.Concat(wanted.Select(c => Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c)).TrimEnd('.', ' ');
            string free = Path.Combine(folder, ListFolder, name + ListExtension);
            for (int i = 2; File.Exists(free) && !string.Equals(free, current, StringComparison.OrdinalIgnoreCase); i++)
                free = Path.Combine(folder, ListFolder, $"{name} ({i}){ListExtension}");
            return free;
        }

        internal CodeList? Add(string name, CodeGameInfo game, List<PatchFile.Entry> entries)
        {
            CodeList list = new() { Name = name, Game = game with { File = Path.GetFileName(game.File) }, Path = FreePath(name), Codes = new() };
            Insert(list, 0, entries);
            if (unreadable || !Save(list)) return null;
            list.InUse = InUse(game.File) == null;
            Lists.Add(list);
            Sort();
            SaveArchive();
            return list;
        }

        // Codes are told apart by name, so a second one of the same name gets a number.
        internal void Insert(CodeList list, int index, List<PatchFile.Entry> entries)
        {
            HashSet<string> names = new(list.Codes.Select(code => code.Name), StringComparer.OrdinalIgnoreCase);
            foreach (PatchFile.Entry entry in entries)
            {
                string name = entry.Name;
                for (int i = 2; !names.Add(name); i++) name = $"{entry.Name} ({i})";
                list.Codes.Insert(index++, new Code(name, entry.Code, entry.Off, entry.Author));
            }
        }

        // Adds codes at the end of their categories, which are headings in the list. Those the list
        // has already are left out; the result is how many were added.
        internal int AddCodes(CodeList list, IEnumerable<(string Category, PatchFile.Entry Entry)> codes)
        {
            HashSet<string> texts = new(list.Codes.Select(code => code.Text));
            List<(string Category, PatchFile.Entry Entry)> added = [.. codes.Where(code => !texts.Contains(code.Entry.Code))];
            foreach (var group in added.GroupBy(code => code.Category, StringComparer.OrdinalIgnoreCase))
            {
                int at = group.Key.Length == 0 ? -1 : list.Codes.FindIndex(code => code.Heading && string.Equals(code.Name, group.Key, StringComparison.OrdinalIgnoreCase));
                List<PatchFile.Entry> entries = [.. group.Select(code => code.Entry)];
                if (at < 0 && group.Key.Length != 0)
                {
                    entries.Insert(0, new PatchFile.Entry { Name = group.Key, Code = string.Empty });
                    at = list.Codes.Count;
                }
                else if ((at = list.Codes.FindIndex(at + 1, code => code.Heading)) < 0) at = list.Codes.Count;
                Insert(list, at, entries);
            }
            return added.Count;
        }

        internal bool Save(CodeList list) => !list.Unreadable &&
            PX86File.Save(list.Path, PX86FileType.CodeList, type, writer =>
            {
                PX86File.Write(writer, list.Game);
                PX86File.Write(writer, list.Name);
            }, list.Codes.Count, (writer, i) =>
            {
                Code code = list.Codes[i];
                writer.Write(code.On);
                PX86File.Write(writer, code.Name);
                PX86File.Write(writer, code.Author);
                PX86File.WriteCode(writer, code.Text);
                PX86File.WriteCode(writer, code.Off);
            });

        internal bool Rename(CodeList list, string name)
        {
            string path = FreePath(name, list.Path), before = list.Name;
            list.Name = name;
            if (!Save(list))
            {
                list.Name = before;
                return false;
            }
            try
            {
                if (path != list.Path) File.Move(list.Path, path);
                list.Path = path;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Sort();
            return SaveArchive();
        }

        internal bool Delete(CodeList list)
        {
            try { File.Delete(list.Path); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            Lists.Remove(list);
            return SaveArchive();
        }

        // Paths are kept from the archive's folder, so PX86 can be moved.
        internal bool SaveArchive() => !unreadable && folder.Length != 0 &&
            PX86File.Save(Path.Combine(folder, ArchiveFile), PX86FileType.CodeListArchive, type, _ => { }, Lists.Count, (writer, i) =>
            {
                PX86File.Write(writer, Lists[i].Game);
                PX86File.Write(writer, Lists[i].Name);
                PX86File.Write(writer, Path.GetRelativePath(folder, Lists[i].Path));
                writer.Write(Lists[i].InUse);
            });
    }
}
