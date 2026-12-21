using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PX86.GameDatabase;

namespace PX86
{
    public class GameLibrary
    {
        private const byte GameFileType = 0x11;
        private const int MaxEntries = 100_000;
        private const int MaxTextBytes = 1024 * 1024;
        private const int MaxArtworkBytes = 32 * 1024 * 1024;

        private static readonly byte[] FileMagic = Encoding.ASCII.GetBytes(".px86");
        private readonly byte? expectedConsoleType;

        private struct LibraryHeader
        {
            // .px86
            public byte[] magic;

            // File Type:
            //      11 = Game Library
            public byte FileType;

            // Console Type:
            //      00 = Playstation 1
            //      01 = Playstation 2
            //      02 = XBox
            //      03 = GameCube
            //      04 = GameBoy
            //      05 = GameBoy Advance
            //      06 = Super Nintendo
            //      07 = Nintendo
            public byte ConsoleType;

            public uint EntryCount;
            public uint[] EntryList;
        }

        public struct GameEntry
        {
            public byte MediaType;
            public string Name;
            public string FilePath;
            public long DatabaseId;

            public ulong TimesPlayed;
            public ulong HoursPlayed;

            // Copies of a game entry share the same immutable artwork identity.
            // The backing location is changed only after a successful database save.
            internal ArtworkData? Cover;
            public byte[] Artwork
            {
                get => Cover?.Read() ?? [];
                set => Cover = value is { Length: > 0 } ? new ArtworkData(value) : null;
            }
            public int ArtworkLength => Cover?.Length ?? 0;
            public GameSettings Settings;
        }

        public struct GameSettings
        {
            public string ExpansionPack;
            public bool ExpansionEnabled;
            public bool PatchesEnabled;
            public string Patches;
        }

        // All file-backed artwork is addressed against a database generation.
        // Serialize database writers; readers only hold ArtworkGate during a
        // single read, or the short atomic replacement/offset publication.
        private static readonly object SaveGate = new();
        private static readonly object ArtworkGate = new();
        private static readonly Dictionary<string, ArtworkFile> ArtworkFiles = new(StringComparer.OrdinalIgnoreCase);

        internal sealed class ArtworkFile
        {
            internal readonly string Path;
            internal bool Valid = true;
            private long length;
            private DateTime written;

            internal ArtworkFile(string path, string? stampPath = null)
            {
                Path = path;
                UpdateStamp(stampPath ?? path);
            }

            internal void UpdateStamp(string path)
            {
                FileInfo info = new(path);
                length = info.Length;
                written = info.LastWriteTimeUtc;
            }

            // Never copy artwork through offsets into a database that another
            // process has replaced or edited while this library is loaded.
            internal bool Matches()
            {
                if (!Valid) return false;
                FileInfo info = new(Path);
                return info.Exists && info.Length == length && info.LastWriteTimeUtc == written;
            }
        }

        internal sealed class ArtworkData
        {
            private byte[]? bytes;
            private ArtworkFile? file;
            private long offset;
            internal readonly int Length;

            internal ArtworkData(byte[] bytes)
            {
                this.bytes = bytes;
                Length = bytes.Length;
            }

            internal ArtworkData(ArtworkFile file, long offset, int length)
            {
                this.file = file;
                this.offset = offset;
                Length = length;
            }

            internal byte[] Read()
            {
                lock (ArtworkGate)
                {
                    if (bytes != null) return bytes;
                    if (file == null || !file.Valid) return [];
                    try
                    {
                        if (!file.Matches()) return [];
                        using FileStream stream = new(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        stream.Position = offset;
                        byte[] result = new byte[Length];
                        stream.ReadExactly(result);
                        return result;
                    }
                    catch (IOException) { return []; }
                    catch (UnauthorizedAccessException) { return []; }
                }
            }

            // Called only by the serialized writer. Keep one reader per source
            // file and copy through a bounded workspace, not a full-cover buffer.
            internal void WriteTo(BinaryWriter writer, Dictionary<ArtworkFile, FileStream> readers, byte[] buffer)
            {
                if (bytes != null)
                {
                    writer.Write(bytes);
                    return;
                }
                if (file == null || !file.Valid) throw new IOException("Artwork database generation is no longer available.");
                if (!readers.TryGetValue(file, out FileStream? stream))
                {
                    if (!file.Matches()) throw new IOException("Artwork database changed outside PX86.");
                    stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    readers.Add(file, stream);
                }
                stream.Position = offset;
                int remaining = Length;
                while (remaining > 0)
                {
                    int count = Math.Min(remaining, buffer.Length);
                    stream.ReadExactly(buffer.AsSpan(0, count));
                    writer.Write(buffer, 0, count);
                    remaining -= count;
                }
            }

            // Save snapshots and the UI share this identity. Publishing here
            // releases imported byte arrays in both, without stale UI offsets.
            internal void Rebind(ArtworkFile destination, long newOffset)
            {
                file = destination;
                offset = newOffset;
                bytes = null;
            }
        }

        private LibraryHeader dbHeader;
        private string libraryPath = string.Empty;
        public GameEntry[] Games = [];

        public GameLibrary()
        {
        }

        public GameLibrary(byte consoleType)
        {
            expectedConsoleType = consoleType;
            dbHeader.ConsoleType = consoleType;
        }

        public void Sort(int mode, bool ascending)
        {
            if (Games == null || Games.Length < 2) return;

            // Sort Modes: 0 = Name; 1 = Times played; 2 = Hours played
            if (mode < 0 || mode > 2) return;
            int Compare(GameEntry a, GameEntry b)
            {
                int result = mode switch
                {
                    0 => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name),
                    1 => a.TimesPlayed.CompareTo(b.TimesPlayed),
                    _ => a.HoursPlayed.CompareTo(b.HoursPlayed)
                };
                if (result != 0) return ascending ? result : -Math.Sign(result);

                // Secondary ordering is always A-Z, even for descending statistics.
                result = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                if (result != 0) return result;
                return StringComparer.OrdinalIgnoreCase.Compare(a.FilePath, b.FilePath);
            }
            // Most console switches revisit an already-sorted array. Check it
            // in linear time; also detects direct title/statistics edits.
            for (int i = 1; i < Games.Length; i++)
                if (Compare(Games[i - 1], Games[i]) > 0)
                {
                    Array.Sort(Games, Compare);
                    break;
                }
        }

        public void AddGameFromISO(byte consoleType, string path)
        {
            AddGameFromISOAsync(consoleType, path).GetAwaiter().GetResult();
        }

        public async Task AddGameFromISOAsync(byte consoleType, string path, CancellationToken cancellationToken = default)
        {
            if (ContainsFilePath(path)) return;

            GameInfo? game = await GameDB.ResolveGameISOAsync(path, cancellationToken).ConfigureAwait(false);
            if (game == null || game.ConsoleType != consoleType || cancellationToken.IsCancellationRequested) return;

            AddGame(game.MediaType, game.Title, path, game.Artwork, game.DatabaseId);
        }

        public void AddGame(byte mediaType, string name, string filePath, byte[] artwork, long databaseId = 0)
        {
            // Media Type: 00 = Game Disc; 01 = Executable File; 02 = ROM.
            if (mediaType > 2) return;
            if (string.IsNullOrWhiteSpace(name)) return;
            if (string.IsNullOrWhiteSpace(filePath) || ContainsFilePath(filePath)) return;
            if (Encoding.UTF8.GetByteCount(name) > MaxTextBytes) return;
            if (Encoding.UTF8.GetByteCount(filePath ?? string.Empty) > MaxTextBytes) return;
            if ((artwork?.Length ?? 0) > MaxArtworkBytes) return;

            Games ??= [];
            if (Games.Length >= MaxEntries) return;

            Array.Resize(ref Games, Games.Length + 1);

            Games[^1] = new GameEntry
            {
                MediaType = mediaType,
                Name = name,
                FilePath = filePath ?? string.Empty,
                DatabaseId = Math.Max(0, databaseId),
                TimesPlayed = 0,
                HoursPlayed = 0,
                Artwork = artwork ?? []
            };

            dbHeader.EntryCount = (uint)Games.Length;
        }

        // A single import batch owns a growable list and path index. Publish one
        // exact-sized array at the end; callers never observe unused capacity.
        internal sealed class ImportBatch
        {
            private readonly List<GameEntry> entries;
            private readonly Dictionary<string, int> paths = new(StringComparer.OrdinalIgnoreCase);

            internal ImportBatch(GameEntry[] games)
            {
                entries = new List<GameEntry>(games);
                for (int i = 0; i < games.Length; i++)
                {
                    string path = NormalizeFilePath(games[i].FilePath);
                    if (path.Length > 0) paths.TryAdd(path, i);
                }
            }

            internal bool AddOrUpdate(GameInfo game)
            {
                string path = NormalizeFilePath(game.FilePath);
                if (path.Length > 0 && paths.TryGetValue(path, out int index))
                {
                    if (string.IsNullOrWhiteSpace(game.Title) || game.Artwork.Length > MaxArtworkBytes ||
                        (game.DatabaseId <= 0 && game.Artwork.Length == 0)) return false;
                    GameEntry entry = entries[index];
                    entry.Name = game.Title;
                    if (game.DatabaseId > 0) entry.DatabaseId = game.DatabaseId;
                    if (game.Artwork.Length > 0) entry.Artwork = game.Artwork;
                    entries[index] = entry;
                    return true;
                }
                if (game.MediaType > 2 || string.IsNullOrWhiteSpace(game.Title) ||
                    string.IsNullOrWhiteSpace(game.FilePath) || Encoding.UTF8.GetByteCount(game.Title) > MaxTextBytes ||
                    Encoding.UTF8.GetByteCount(game.FilePath) > MaxTextBytes || game.Artwork.Length > MaxArtworkBytes ||
                    entries.Count >= MaxEntries) return false;
                if (path.Length > 0) paths.Add(path, entries.Count);
                entries.Add(new GameEntry
                {
                    MediaType = game.MediaType, Name = game.Title, FilePath = game.FilePath,
                    DatabaseId = Math.Max(0, game.DatabaseId), Artwork = game.Artwork
                });
                return true;
            }

            internal void Commit(GameLibrary library)
            {
                library.Games = entries.ToArray();
                library.dbHeader.EntryCount = (uint)library.Games.Length;
            }
        }

        // Re-importing a resolved file refreshes metadata without replacing play history or settings.
        public bool UpdateResolvedGame(GameInfo game)
        {
            // The server can resolve artwork by filename even when its catalog
            // lacks a matching game row (DatabaseId == 0). Let that cover refresh
            // an existing library entry without changing play history or settings.
            if (string.IsNullOrWhiteSpace(game.Title) || game.Artwork.Length > MaxArtworkBytes ||
                (game.DatabaseId <= 0 && game.Artwork.Length == 0))
                return false;

            string filePath = NormalizeFilePath(game.FilePath);
            if (filePath.Length == 0 || Games == null) return false;

            for (int i = 0; i < Games.Length; i++)
            {
                if (!string.Equals(filePath, NormalizeFilePath(Games[i].FilePath), StringComparison.OrdinalIgnoreCase))
                    continue;

                GameEntry entry = Games[i];
                entry.Name = game.Title;
                if (game.DatabaseId > 0) entry.DatabaseId = game.DatabaseId;
                if (game.Artwork.Length > 0)
                {
                    entry.Artwork = game.Artwork;
                }
                Games[i] = entry;
                return true;
            }

            return false;
        }

        public bool ContainsFilePath(string path)
        {
            string fullPath = NormalizeFilePath(path);
            if (fullPath.Length == 0 || Games == null) return false;

            foreach (GameEntry game in Games)
                if (string.Equals(fullPath, NormalizeFilePath(game.FilePath), StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        private static string NormalizeFilePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            try { return Path.GetFullPath(path.Trim()); }
            catch (ArgumentException) { return string.Empty; }
            catch (NotSupportedException) { return string.Empty; }
            catch (PathTooLongException) { return string.Empty; }
        }

        public void DeleteGame(int index)
        {
            if (Games == null || index < 0 || index >= Games.Length) return;

            for (int i = index; i < Games.Length - 1; i++)
                Games[i] = Games[i + 1];

            Array.Resize(ref Games, Games.Length - 1);
            dbHeader.EntryCount = (uint)Games.Length;
        }

        public bool Save(string path)
        {
            lock (SaveGate) return SaveCore(path);
        }

        private bool SaveCore(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            GameEntry[] entries = Games ?? [];
            if (entries.Length > MaxEntries) return false;

            // Validate the entries before replacing any existing database.
            foreach (GameEntry entry in entries)
            {
                if (entry.MediaType > 2) return false;
                if (string.IsNullOrWhiteSpace(entry.Name)) return false;
                if (Encoding.UTF8.GetByteCount(entry.Name) > MaxTextBytes) return false;
                if (Encoding.UTF8.GetByteCount(entry.FilePath ?? string.Empty) > MaxTextBytes) return false;
                if (entry.ArtworkLength > MaxArtworkBytes) return false;
                if (Encoding.UTF8.GetByteCount(entry.Settings.ExpansionPack ?? string.Empty) > MaxTextBytes) return false;
                if (Encoding.UTF8.GetByteCount(entry.Settings.Patches ?? string.Empty) > MaxTextBytes) return false;
            }

            string tempPath = path + ".tmp";
            long[] artworkOffsets = new long[entries.Length];
            Dictionary<ArtworkFile, FileStream> artworkReaders = new();
            byte[] copyBuffer = new byte[64 * 1024];

            try
            {
                string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                path = Path.GetFullPath(path);
                uint[] offsets;
                using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (BinaryWriter writer = new(stream, Encoding.UTF8))
                {
                    writer.Write(FileMagic);
                    writer.Write(GameFileType);
                    writer.Write(dbHeader.ConsoleType);
                    writer.Write((uint)entries.Length);

                    // Reserve absolute offsets for each variable-length game entry.
                    long offsetTablePosition = stream.Position;
                    for (int i = 0; i < entries.Length; i++)
                        writer.Write(0u);

                    offsets = new uint[entries.Length];
                    for (int i = 0; i < entries.Length; i++)
                    {
                        if (stream.Position > uint.MaxValue) return false;
                        offsets[i] = (uint)stream.Position;
                        WriteEntry(writer, entries[i], artworkReaders, copyBuffer, out artworkOffsets[i]);
                    }

                    if (stream.Position > uint.MaxValue) return false;

                    stream.Position = offsetTablePosition;
                    foreach (uint offset in offsets)
                        writer.Write(offset);
                }

                // Close old-file readers before replacing a Windows database.
                foreach (FileStream reader in artworkReaders.Values) reader.Dispose();
                artworkReaders.Clear();
                lock (ArtworkGate)
                {
                    // No reader can see new bytes with old offsets. The old
                    // generation stays valid if replacement fails.
                    ArtworkFiles.TryGetValue(path, out ArtworkFile? previous);
                    if (previous != null && !previous.Matches()) return false;
                    ArtworkFile destination = new(path, tempPath);
                    File.Move(tempPath, path, true);
                    if (previous != null) previous.Valid = false;
                    ArtworkFiles[path] = destination;
                    for (int i = 0; i < entries.Length; i++)
                        entries[i].Cover?.Rebind(destination, artworkOffsets[i]);
                }
                libraryPath = path;

                dbHeader.magic = FileMagic;
                dbHeader.FileType = GameFileType;
                dbHeader.EntryCount = (uint)(Games?.Length ?? 0);
                dbHeader.EntryList = offsets;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            finally
            {
                foreach (FileStream reader in artworkReaders.Values) reader.Dispose();
            }
        }

        // Game launch statistics occupy sixteen fixed bytes in each record.
        // In-place updates leave the Games.gdb artwork and its offsets intact.
        public bool SaveStatistics(string path)
        {
            lock (SaveGate)
            lock (ArtworkGate)
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    ArtworkFiles.TryGetValue(fullPath, out ArtworkFile? source);
                    if (source != null && !source.Matches()) return false;
                    bool saved = SaveStatisticsCore(fullPath);
                    // The writer has closed, so Windows has published the new
                    // write time. Artwork offsets did not change.
                    if (saved && source != null) source.UpdateStamp(fullPath);
                    return saved;
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
                catch (ArgumentException) { return false; }
            }
        }

        private bool SaveStatisticsCore(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || Games == null || Games.Length != 1 ||
                string.IsNullOrWhiteSpace(Games[0].FilePath)) return false;

            GameEntry game = Games[0];
            byte[] expectedPath = Encoding.UTF8.GetBytes(game.FilePath);
            if (expectedPath.Length > MaxTextBytes) return false;
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                using BinaryReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
                if (stream.Length < 11 || !reader.ReadBytes(5).AsSpan().SequenceEqual(FileMagic) ||
                    reader.ReadByte() != GameFileType) return false;
                byte consoleType = reader.ReadByte();
                if (expectedConsoleType.HasValue && consoleType != expectedConsoleType.Value) return false;
                uint count = reader.ReadUInt32();
                if (count > MaxEntries || count > (stream.Length - stream.Position) / 4) return false;

                long entriesBegin = stream.Position + count * 4L;
                uint[] offsets = new uint[(int)count];
                for (int i = 0; i < offsets.Length; i++)
                {
                    offsets[i] = reader.ReadUInt32();
                    if (offsets[i] < entriesBegin || offsets[i] >= stream.Length ||
                        (i > 0 && offsets[i] <= offsets[i - 1])) return false;
                }
                if ((count == 0 && stream.Position != stream.Length) ||
                    (count > 0 && offsets[0] != entriesBegin)) return false;

                // Examine only the fixed-size header and filename of each
                // entry. Never read or allocate its artwork to update stats.
                byte[] matchingPath = new byte[expectedPath.Length];
                for (int i = 0; i < offsets.Length; i++)
                {
                    long entryEnd = i + 1 < offsets.Length ? offsets[i + 1] : stream.Length;
                    stream.Position = offsets[i];
                    if (entryEnd - stream.Position < 9 || reader.ReadByte() > 2) return false;
                    uint nameLength = reader.ReadUInt32();
                    if (nameLength > MaxTextBytes || nameLength > entryEnd - stream.Position - 4) return false;
                    stream.Position += nameLength;
                    uint pathLength = reader.ReadUInt32();
                    if (pathLength > MaxTextBytes || pathLength > entryEnd - stream.Position - 16) return false;
                    if (pathLength != expectedPath.Length)
                    {
                        stream.Position += pathLength;
                        continue;
                    }

                    stream.ReadExactly(matchingPath);
                    if (!matchingPath.AsSpan().SequenceEqual(expectedPath) &&
                        !string.Equals(Encoding.UTF8.GetString(matchingPath), game.FilePath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // All bounds are verified before the first byte is changed.
                    using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
                    writer.Write(game.TimesPlayed);
                    writer.Write(game.HoursPlayed);
                    writer.Flush();
                    stream.Flush();
                    return true;
                }
                return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
        }

        public int Load(string path)
        {
            lock (SaveGate) return LoadCore(path);
        }

        private int LoadCore(string path)
        {
            Games = [];
            libraryPath = string.Empty;
            dbHeader.EntryCount = 0;
            dbHeader.EntryList = [];

            // -1: missing/invalid database. Nonnegative: number of loaded entries.
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return -1;

            try
            {
                path = Path.GetFullPath(path);
                ArtworkFile source;
                lock (ArtworkGate)
                {
                    if (ArtworkFiles.TryGetValue(path, out ArtworkFile? existing) && existing.Matches())
                        source = existing;
                    else source = new ArtworkFile(path);
                }
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using BinaryReader reader = new(stream, Encoding.UTF8);

                // Header: magic (5), type (1), console type (1), count (4), offsets.
                if (stream.Length < 11 || !reader.ReadBytes(5).AsSpan().SequenceEqual(FileMagic)) return -1;
                if (stream.Length > uint.MaxValue) return -1;
                if (reader.ReadByte() != GameFileType) return -1;

                byte consoleType = reader.ReadByte();
                if (expectedConsoleType.HasValue && consoleType != expectedConsoleType.Value) return -1;

                uint count = reader.ReadUInt32();
                if (count > MaxEntries || count > (stream.Length - stream.Position) / 4) return -1;

                long entriesBegin = stream.Position + count * 4L;
                uint[] offsets = new uint[(int)count];

                for (int i = 0; i < offsets.Length; i++)
                {
                    offsets[i] = reader.ReadUInt32();
                    if (offsets[i] < entriesBegin || offsets[i] >= stream.Length) return -1;
                    if (i > 0 && offsets[i] <= offsets[i - 1]) return -1;
                }

                if (offsets.Length == 0 && stream.Position != stream.Length) return -1;
                if (offsets.Length > 0 && offsets[0] != entriesBegin) return -1;

                GameEntry[] loaded = new GameEntry[(int)count];

                for (int i = 0; i < loaded.Length; i++)
                {
                    long entryEnd = i + 1 < loaded.Length ? offsets[i + 1] : stream.Length;
                    stream.Position = offsets[i];

                    if (!TryReadEntry(reader, entryEnd, source, out loaded[i])) return -1;
                    if (stream.Position != entryEnd) return -1;
                }

                // Only expose the entries once the entire database has loaded.
                lock (ArtworkGate)
                {
                    if (!source.Matches()) return -1;
                    if (ArtworkFiles.TryGetValue(path, out ArtworkFile? previous) && !ReferenceEquals(previous, source))
                        previous.Valid = false;
                    ArtworkFiles[path] = source;
                }
                Games = loaded;
                libraryPath = path;
                dbHeader.magic = FileMagic;
                dbHeader.FileType = GameFileType;
                dbHeader.ConsoleType = consoleType;
                dbHeader.EntryCount = count;
                dbHeader.EntryList = offsets;
                return loaded.Length;
            }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
            catch (ArgumentException) { return -1; }
        }

        private static void WriteEntry(BinaryWriter writer, GameEntry entry,
            Dictionary<ArtworkFile, FileStream> readers, byte[] buffer, out long artworkOffset)
        {
            writer.Write(entry.MediaType);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.Name ?? string.Empty));
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.FilePath ?? string.Empty));
            writer.Write(entry.TimesPlayed);
            writer.Write(entry.HoursPlayed);
            writer.Write((uint)entry.ArtworkLength);
            artworkOffset = writer.BaseStream.Position;
            entry.Cover?.WriteTo(writer, readers, buffer);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.Settings.ExpansionPack ?? string.Empty));
            writer.Write(entry.Settings.ExpansionEnabled);
            writer.Write(entry.Settings.PatchesEnabled);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.Settings.Patches ?? string.Empty));
            writer.Write(Math.Max(0L, entry.DatabaseId));
        }

        private static bool TryReadEntry(BinaryReader reader, long end, ArtworkFile source, out GameEntry entry)
        {
            // Old databases stored name and description, without a media type.
            // Accept those entries once and save them in the new format later.
            long start = reader.BaseStream.Position;
            if (TryReadMediaEntry(reader, end, source, out entry)) return true;

            reader.BaseStream.Position = start;
            return TryReadLegacyEntry(reader, end, source, out entry);
        }

        private static bool TryReadMediaEntry(BinaryReader reader, long end, ArtworkFile source, out GameEntry entry)
        {
            entry = default;

            if (end - reader.BaseStream.Position < 1) return false;
            byte mediaType = reader.ReadByte();
            if (mediaType > 2) return false;
            if (!TryReadBytes(reader, end, MaxTextBytes, out byte[] name)) return false;
            if (!TryReadBytes(reader, end, MaxTextBytes, out byte[] filePath)) return false;
            if (end - reader.BaseStream.Position < 16) return false;

            ulong timesPlayed = reader.ReadUInt64();
            ulong hoursPlayed = reader.ReadUInt64();

            if (!TryReadArtwork(reader, end, source, out ArtworkData? artwork)) return false;

            GameSettings settings = default;
            if (reader.BaseStream.Position < end)
            {
                // Older Games.gdb entries end immediately after artwork.
                if (!TryReadBytes(reader, end, MaxTextBytes, out byte[] expansion)) return false;
                if (end - reader.BaseStream.Position < 2) return false;
                byte expansionEnabled = reader.ReadByte();
                byte patchesEnabled = reader.ReadByte();
                if (expansionEnabled > 1 || patchesEnabled > 1) return false;
                if (!TryReadBytes(reader, end, MaxTextBytes, out byte[] patches)) return false;

                settings.ExpansionPack = Encoding.UTF8.GetString(expansion);
                settings.ExpansionEnabled = expansionEnabled != 0;
                settings.PatchesEnabled = patchesEnabled != 0;
                settings.Patches = Encoding.UTF8.GetString(patches);
            }

            long databaseId = 0;
            if (end - reader.BaseStream.Position == sizeof(long))
            {
                databaseId = reader.ReadInt64();
                if (databaseId < 0) return false;
            }
            else if (reader.BaseStream.Position != end)
                return false;

            entry = new GameEntry
            {
                MediaType = mediaType,
                DatabaseId = databaseId,
                Name = Encoding.UTF8.GetString(name),
                FilePath = Encoding.UTF8.GetString(filePath),
                TimesPlayed = timesPlayed,
                HoursPlayed = hoursPlayed,
                Cover = artwork,
                Settings = settings
            };

            return !string.IsNullOrWhiteSpace(entry.Name) && reader.BaseStream.Position == end;
        }

        private static bool TryReadLegacyEntry(BinaryReader reader, long end, ArtworkFile source, out GameEntry entry)
        {
            entry = default;

            if (!TryReadBytes(reader, end, MaxTextBytes, out byte[] name)) return false;
            if (!TryReadBytes(reader, end, MaxTextBytes, out _)) return false;
            if (end - reader.BaseStream.Position < 16) return false;

            ulong timesPlayed = reader.ReadUInt64();
            ulong hoursPlayed = reader.ReadUInt64();

            if (!TryReadArtwork(reader, end, source, out ArtworkData? artwork)) return false;

            entry = new GameEntry
            {
                MediaType = 0,
                Name = Encoding.UTF8.GetString(name),
                FilePath = string.Empty,
                TimesPlayed = timesPlayed,
                HoursPlayed = hoursPlayed,
                Cover = artwork
            };

            return !string.IsNullOrWhiteSpace(entry.Name) && reader.BaseStream.Position == end;
        }

        // Explicit encoded artwork access for non-rendering callers.
        public static bool ReadArtwork(GameEntry game, byte[] destination, out int length, FileStream? reader = null)
        {
            length = 0;
            if (game.ArtworkLength == 0 || game.ArtworkLength > destination.Length) return false;
            byte[] artwork = game.Artwork;
            if (artwork.Length == 0 || artwork.Length > destination.Length) return false;
            artwork.CopyTo(destination, 0);
            length = artwork.Length;
            return true;
        }

        private static bool TryReadArtwork(BinaryReader reader, long end, ArtworkFile source, out ArtworkData? artwork)
        {
            artwork = null;
            if (end - reader.BaseStream.Position < 4) return false;
            uint size = reader.ReadUInt32();
            if (size > MaxArtworkBytes || size > end - reader.BaseStream.Position) return false;
            if (size > 0) artwork = new ArtworkData(source, reader.BaseStream.Position, (int)size);
            reader.BaseStream.Position += size;
            return true;
        }

        private static void WriteBytes(BinaryWriter writer, byte[] bytes)
        {
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }

        private static bool TryReadBytes(BinaryReader reader, long end, int maximum, out byte[] bytes)
        {
            bytes = [];
            if (end - reader.BaseStream.Position < 4) return false;

            uint length = reader.ReadUInt32();
            if (length > maximum || length > end - reader.BaseStream.Position) return false;

            bytes = reader.ReadBytes((int)length);
            return bytes.Length == length;
        }

    }
}
