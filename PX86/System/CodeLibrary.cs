using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PX86
{
    // Every code PX86 has come across for a game, one file for each. What a search finds is added
    // to it, and it answers when CheatArchives.net cannot. The console's archive knows them all.
    internal sealed class CodeLibrary
    {
        private const string ArchiveFile = "Archive.clb";

        private readonly record struct Known(CodeGameInfo Game, long Id, int Codes, string Path);

        private readonly Consoles type;
        private readonly string folder;
        private readonly List<Known> archive = new();
        private readonly bool unreadable;

        internal CodeLibrary(Consoles type, string console)
        {
            this.type = type;
            folder = CodeListArchive.Folder(console);
            unreadable = PX86File.Load(Path.Combine(folder, ArchiveFile), PX86FileType.CodeArchive, _ => { }, reader =>
                archive.Add(new(PX86File.ReadGame(reader), reader.ReadInt64(), (int)reader.ReadUInt32(), PX86File.ReadText(reader)))) == PX86File.Result.Unreadable;
        }

        // The sets after joining what is known already: a code the site still has is replaced by its
        // newest version, one it no longer has stays. Without a file the game is not one of the
        // player's, and its title stands in for it.
        internal List<CheatArchives.CodeSet> Add(CheatArchives.Game found, string file, List<CheatArchives.CodeSet> sets)
        {
            CodeGameInfo game = new(found.Title, found.Details, Path.GetFileName(file));
            string name = PatchFile.GameHash(game.File.Length != 0 ? game.File : $"{game.Title} ({game.Details})") + ".clb", path = Path.Combine(folder, name);
            Known before = archive.Find(known => known.Id == found.Id);
            List<(string Device, CheatArchives.Code Code)> codes = [.. sets.SelectMany(set => set.Codes.Select(code => (set.Device, code)))];
            foreach (string known in (string?[])[name, before.Path is { } moved && moved != name ? moved : null])
            {
                if (known == null || Read(known) is not { } old) continue;
                HashSet<(string, string, string, string)> present = [.. codes.Select(Key)];
                codes.AddRange(old.Where(code => !present.Contains(Key(code))));
            }
            if (codes.Count == 0 || unreadable) return sets;
            bool saved = PX86File.Save(path, PX86FileType.CodeLibrary, type, writer => PX86File.Write(writer, game), codes.Count, (writer, i) =>
            {
                var (device, code) = codes[i];
                PX86File.Write(writer, code.Name);
                PX86File.Write(writer, code.Author);
                PX86File.WriteCode(writer, code.Text);
                PX86File.WriteCode(writer, code.Off);
                PX86File.Write(writer, device);
                PX86File.Write(writer, code.Category);
                PX86File.Write(writer, code.Note);
            });
            if (!saved) return Sets(codes);
            archive.RemoveAll(known => known.Id == found.Id);
            archive.Add(new(game, found.Id, codes.Count, name));
            PX86File.Save(Path.Combine(folder, ArchiveFile), PX86FileType.CodeArchive, type, _ => { }, archive.Count, (writer, i) =>
            {
                PX86File.Write(writer, archive[i].Game);
                writer.Write(archive[i].Id);
                writer.Write((uint)archive[i].Codes);
                PX86File.Write(writer, archive[i].Path);
            });
            if (before.Path is { } left && left != name && !archive.Exists(known => known.Path == left))
            {
                try { File.Delete(Path.Combine(folder, left)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return Sets(codes);
        }

        private static (string, string, string, string) Key((string Device, CheatArchives.Code Code) code) =>
            (code.Device, code.Code.Category, code.Code.Name, code.Code.Author);

        internal List<CheatArchives.CodeSet>? Codes(long id) =>
            archive.Find(known => known.Id == id).Path is { } name && Read(name) is { } codes ? Sets(codes) : null;

        // The game with this file first, then those by title.
        internal List<CheatArchives.Game> Search(string title, string? file) =>
            [.. archive.Where(known => file is { Length: > 0 } && CodeListArchive.SameFile(known.Game.File, file) || title.Length != 0 && known.Game.Title.Contains(title, StringComparison.CurrentCultureIgnoreCase))
                .OrderByDescending(known => file is { Length: > 0 } && CodeListArchive.SameFile(known.Game.File, file)).ThenBy(known => known.Game.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(known => new CheatArchives.Game(known.Id, known.Game.Title, known.Game.Details, known.Codes))];

        internal static List<PatchFile.Entry>? ReadEntries(BinaryReader reader)
        {
            List<PatchFile.Entry> entries = new();
            return PX86File.Read(reader, PX86FileType.CodeLibrary, file => PX86File.ReadGame(file), file => entries.Add(ReadCode(file).Code.Entry)) ? entries : null;
        }

        private List<(string Device, CheatArchives.Code Code)>? Read(string name)
        {
            List<(string, CheatArchives.Code)> codes = new();
            return PX86File.Load(Path.Combine(folder, name), PX86FileType.CodeLibrary, reader => PX86File.ReadGame(reader), reader => codes.Add(ReadCode(reader))) == PX86File.Result.Read ? codes : null;
        }

        private static (string Device, CheatArchives.Code Code) ReadCode(BinaryReader reader)
        {
            string name = PX86File.ReadText(reader), author = PX86File.ReadText(reader), on = PX86File.ReadCode(reader), off = PX86File.ReadCode(reader);
            string device = PX86File.ReadText(reader), category = PX86File.ReadText(reader), note = PX86File.ReadText(reader);
            return (device, new CheatArchives.Code(name, category, author, note, on) { Off = off });
        }

        private static List<CheatArchives.CodeSet> Sets(List<(string Device, CheatArchives.Code Code)> codes) =>
            [.. codes.GroupBy(code => code.Device).Select(set => CheatArchives.Set(set.Key, [.. set.Select(code => code.Code)])).OrderByDescending(set => set.Codes.Count)];
    }
}
