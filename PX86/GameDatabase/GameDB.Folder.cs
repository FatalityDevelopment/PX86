using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PX86.GameDatabase
{
    public static partial class GameDB
    {
        private static readonly Regex TrackFile = new("\"([^\"]+)\"|^\\s*FILE\\s+([^\"\\s]\\S*)|^\\s*\\d+\\s+\\d+\\s+\\d+\\s+\\d+\\s+([^\"\\s]\\S*)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

        // The files of a folder and its subfolders that may be games of a console here. The track files of a CUE or GDI
        // belong to it. An ELF does not say which console it is for, so it counts only where the chosen console runs one.
        internal static string[] GameFilesIn(string folder, byte chosen, IEnumerable<byte> consoles, CancellationToken cancel = default)
        {
            HashSet<string> extensions = new(consoles.Append(chosen).SelectMany(console => ConsoleLibrary.GetDefaultFileExtensions(console).Split(';')), StringComparer.OrdinalIgnoreCase);
            if (!ConsoleLibrary.GetDefaultFileExtensions(chosen).Split(';').Contains(".elf")) extensions.Remove(".elf");
            extensions.Remove("");
            List<string> files = [];
            HashSet<string> tracks = new(StringComparer.OrdinalIgnoreCase);
            try
            {
                FileSystemEnumerable<string> found = new(Path.GetFullPath(folder), (ref FileSystemEntry entry) => entry.ToFullPath(), new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                })
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && extensions.Contains(Path.GetExtension(entry.FileName).ToString()),
                    // A link can lead back to where it is.
                    ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                        (entry.Attributes & FileAttributes.ReparsePoint) == 0 || new DirectoryInfo(entry.ToFullPath()).LinkTarget == null
                };
                foreach (string file in found)
                {
                    if (cancel.IsCancellationRequested) break;
                    files.Add(file);
                    if (!file.EndsWith(".cue", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".gdi", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if (new FileInfo(file).Length > 1 << 20) continue;
                        foreach (Match track in TrackFile.Matches(File.ReadAllText(file)))
                            tracks.Add(Path.GetFullPath(track.Groups.Values.Skip(1).First(group => group.Success).Value, Path.GetDirectoryName(file)!));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            files.RemoveAll(tracks.Contains);
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files.ToArray();
        }

        // The games among files, each with its console, without asking GameDB. Stopping keeps what was found so far.
        internal static async Task<List<(byte Console, string Path)>> IdentifyConsolesAsync(string[] files, byte chosen, CancellationToken cancel, Action<int>? found = null)
        {
            List<(byte, string)> games = [];
            foreach (string file in files)
            {
                if (cancel.IsCancellationRequested) break;
                if (await IdentifyGameFileAsync(file, default, hash: false).ConfigureAwait(false) is not { } game) continue;
                games.Add((game.ConsoleType ?? chosen, file));
                found?.Invoke(games.Count);
            }
            return games;
        }
    }
}
