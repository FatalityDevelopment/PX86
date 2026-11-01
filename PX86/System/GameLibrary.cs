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

            // The complete encoded artwork is loaded once with its game entry.
            // UI rendering never reads Games.gdb or depends on saved offsets.
            public byte[] Artwork;
            public string ArtworkSourcePath;
            public long ArtworkOffset;
            public int ArtworkLength;
            public GameSettings Settings;
        }

        public struct GameSettings
        {
            public string ExpansionPack;
            public bool ExpansionEnabled;
            public bool PatchesEnabled;
            public string Patches;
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
            switch (mode)
            {
                case 0:
                    Array.Sort(Games, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                    break;

                case 1:
                    Array.Sort(Games, (a, b) => a.TimesPlayed.CompareTo(b.TimesPlayed));
                    break;

                case 2:
                    Array.Sort(Games, (a, b) => a.HoursPlayed.CompareTo(b.HoursPlayed));
                    break;

                default:
                    return;
            }

            if (!ascending) Array.Reverse(Games);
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
                Artwork = artwork ?? [],
                ArtworkLength = artwork?.Length ?? 0
            };

            dbHeader.EntryCount = (uint)Games.Length;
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
                    entry.ArtworkLength = game.Artwork.Length;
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
                if ((entry.Artwork?.Length ?? 0) > MaxArtworkBytes || entry.ArtworkLength > MaxArtworkBytes) return false;
                if (Encoding.UTF8.GetByteCount(entry.Settings.ExpansionPack ?? string.Empty) > MaxTextBytes) return false;
                if (Encoding.UTF8.GetByteCount(entry.Settings.Patches ?? string.Empty) > MaxTextBytes) return false;
            }

            // Every entry owns its artwork bytes. Never copy from an old database
            // through file offsets when rewriting, since those offsets may be stale.
            foreach (GameEntry entry in entries)
                if ((entry.Artwork?.Length ?? 0) == 0 && entry.ArtworkLength > 0)
                    return false;

            string tempPath = path + ".tmp";
            long[] artworkOffsets = new long[entries.Length];
            int[] artworkLengths = new int[entries.Length];

            try
            {
                string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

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
                        WriteEntry(writer, entries[i], out artworkOffsets[i], out artworkLengths[i]);
                    }

                    if (stream.Position > uint.MaxValue) return false;

                    stream.Position = offsetTablePosition;
                    foreach (uint offset in offsets)
                        writer.Write(offset);
                }

                // A failed write must not destroy the last good Games.gdb.
                File.Move(tempPath, path, true);
                libraryPath = path;
                for (int i = 0; i < entries.Length; i++)
                {
                    GameEntry entry = entries[i];
                    entry.ArtworkSourcePath = path;
                    entry.ArtworkOffset = artworkOffsets[i];
                    entry.ArtworkLength = artworkLengths[i];
                    entries[i] = entry;
                }

                dbHeader.magic = FileMagic;
                dbHeader.FileType = GameFileType;
                dbHeader.EntryCount = (uint)(Games?.Length ?? 0);
                dbHeader.EntryList = offsets;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
        }

        // Game launch statistics occupy sixteen fixed bytes in each record.
        // In-place updates leave the Games.gdb artwork and its offsets intact.
        public bool SaveStatistics(string path)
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
            Games = [];
            libraryPath = string.Empty;
            dbHeader.EntryCount = 0;
            dbHeader.EntryList = [];

            // -1: missing/invalid database. Nonnegative: number of loaded entries.
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return -1;

            try
            {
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

                    if (!TryReadEntry(reader, entryEnd, path, out loaded[i])) return -1;
                    if (stream.Position != entryEnd) return -1;
                }

                // Only expose the entries once the entire database has loaded.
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

        private static void WriteEntry(BinaryWriter writer, GameEntry entry, out long artworkOffset, out int artworkLength)
        {
            // Write the resident artwork directly. No database reads, offset
            // remapping, temporary cover buffers or whole-file artwork copies.
            writer.Write(entry.MediaType);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.Name ?? string.Empty));
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.FilePath ?? string.Empty));
            writer.Write(entry.TimesPlayed);
            writer.Write(entry.HoursPlayed);
            byte[] artwork = entry.Artwork ?? [];
            artworkLength = artwork.Length;
            writer.Write((uint)artworkLength);
            artworkOffset = writer.BaseStream.Position;
            writer.Write(artwork);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.Settings.ExpansionPack ?? string.Empty));
            writer.Write(entry.Settings.ExpansionEnabled);
            writer.Write(entry.Settings.PatchesEnabled);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.Settings.Patches ?? string.Empty));
            writer.Write(Math.Max(0L, entry.DatabaseId));
        }

        private static bool TryReadEntry(BinaryReader reader, long end, string sourcePath, out GameEntry entry)
        {
            // Old databases stored name and description, without a media type.
            // Accept those entries once and save them in the new format later.
            long start = reader.BaseStream.Position;
            if (TryReadMediaEntry(reader, end, sourcePath, out entry)) return true;

            reader.BaseStream.Position = start;
            return TryReadLegacyEntry(reader, end, sourcePath, out entry);
        }

        private static bool TryReadMediaEntry(BinaryReader reader, long end, string sourcePath, out GameEntry entry)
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

            if (!TryReadArtworkBytes(reader, end, out byte[] artwork, out long artworkOffset)) return false;
            int artworkLength = artwork.Length;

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
                Artwork = artwork,
                ArtworkSourcePath = sourcePath,
                ArtworkOffset = artworkOffset,
                ArtworkLength = artworkLength,
                Settings = settings
            };

            return !string.IsNullOrWhiteSpace(entry.Name) && reader.BaseStream.Position == end;
        }

        private static bool TryReadLegacyEntry(BinaryReader reader, long end, string sourcePath, out GameEntry entry)
        {
            entry = default;

            if (!TryReadBytes(reader, end, MaxTextBytes, out byte[] name)) return false;
            if (!TryReadBytes(reader, end, MaxTextBytes, out _)) return false;
            if (end - reader.BaseStream.Position < 16) return false;

            ulong timesPlayed = reader.ReadUInt64();
            ulong hoursPlayed = reader.ReadUInt64();

            if (!TryReadArtworkBytes(reader, end, out byte[] artwork, out long artworkOffset)) return false;
            int artworkLength = artwork.Length;

            entry = new GameEntry
            {
                MediaType = 0,
                Name = Encoding.UTF8.GetString(name),
                FilePath = string.Empty,
                TimesPlayed = timesPlayed,
                HoursPlayed = hoursPlayed,
                Artwork = artwork,
                ArtworkSourcePath = sourcePath,
                ArtworkOffset = artworkOffset,
                ArtworkLength = artworkLength
            };

            return !string.IsNullOrWhiteSpace(entry.Name) && reader.BaseStream.Position == end;
        }

        // Retained for callers using a shared destination. Normal UI painting
        // consumes GameEntry.Artwork directly without reopening the database.
        public static bool ReadArtwork(GameEntry game, byte[] destination, out int length, FileStream? reader = null)
        {
            length = 0;
            byte[] artwork = game.Artwork ?? [];
            if (artwork.Length == 0 || artwork.Length > destination.Length) return false;
            artwork.CopyTo(destination, 0);
            length = artwork.Length;
            return true;
        }

        private static bool TryReadArtworkBytes(BinaryReader reader, long end, out byte[] artwork, out long offset)
        {
            artwork = [];
            offset = 0;
            if (end - reader.BaseStream.Position < 4) return false;
            uint size = reader.ReadUInt32();
            if (size > MaxArtworkBytes || size > end - reader.BaseStream.Position) return false;
            offset = reader.BaseStream.Position;
            artwork = reader.ReadBytes((int)size);
            return artwork.Length == size;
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
