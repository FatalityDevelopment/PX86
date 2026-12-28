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

        // The files of a folder and its subfolders that can be looked into for games
        internal static string[] GameFilesIn(string folder, CancellationToken cancel = default)
        {
            const int SmallestFile = 64;
            List<string> files = [];
            try
            {
                FileSystemEnumerable<string> found = new(Path.GetFullPath(folder), (ref FileSystemEntry entry) => entry.ToFullPath(), new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                })
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && (entry.Length >= SmallestFile || (entry.Attributes & FileAttributes.ReparsePoint) != 0),
                    // A link can lead back to where it is.
                    ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                        (entry.Attributes & FileAttributes.ReparsePoint) == 0 || new DirectoryInfo(entry.ToFullPath()).LinkTarget == null
                };
                foreach (string file in found)
                {
                    if (cancel.IsCancellationRequested) break;
                    files.Add(file);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return WithoutTracks(files, cancel);
        }

        // Each file once. The track files of a CUE or GDI among them belong to it.
        internal static string[] WithoutTracks(IEnumerable<string> paths, CancellationToken cancel = default)
        {
            const int LargestSheet = 0x10000;
            List<string> files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            HashSet<string> tracks = new(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                if (cancel.IsCancellationRequested) break;
                try
                {
                    if (new FileInfo(file).Length > LargestSheet || GameFile.KindOf(file) is not (GameFileKind.Cue or GameFileKind.Gdi)) continue;
                    foreach (Match track in TrackFile.Matches(File.ReadAllText(file)))
                        tracks.Add(Path.GetFullPath(track.Groups.Values.Skip(1).First(group => group.Success).Value, Path.GetDirectoryName(file)!));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }
            files.RemoveAll(tracks.Contains);
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files.ToArray();
        }

        // The games among files, each with its console, without asking GameDB. Stopping keeps what was found so far.
        internal static async Task<List<(byte Console, string Path, bool Program)>> IdentifyConsolesAsync(string[] files, CancellationToken cancel, Action<int>? found = null)
        {
            List<(byte, string, bool)> games = [];
            foreach (string file in files)
            {
                if (cancel.IsCancellationRequested) break;
                if (await IdentifyGameFileAsync(file, default, lookup: false).ConfigureAwait(false) is not { ConsoleType: { } console } game) continue;
                games.Add((console, file, game.MediaType == 1));
                found?.Invoke(games.Count);
            }
            return games;
        }

        // What a single file is, without asking GameDB
        internal static GameInfo? IdentifyGameFile(string path) => IdentifyGameFileAsync(path, default, lookup: false).GetAwaiter().GetResult();
    }
}
