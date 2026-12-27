using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PX86
{
    // Stable console identifiers stored by ConsoleLibrary in Consoles.gdb.
    public enum Consoles : byte
    {
        PS1 = 0,
        PS2 = 1,
        Xbox = 2,
        GameCube = 3,
        GameBoy = 4,
        GBA = 5,
        SNES = 6,
        NES = 7,
        Sega = 8,
        Dreamcast = 9,
        N64 = 10,
        GameBoyColor = 11,
        NDS = 12,
        Saturn = 13
    }

    public class ConsoleLibrary
    {
        private const byte ConsoleFileType = 0x10;
        private const int MaxEntries = 100_000;
        private const int MaxTextBytes = 1024 * 1024;
        private const int MaxArtworkBytes = 32 * 1024 * 1024;

        private static readonly byte[] FileMagic = Encoding.ASCII.GetBytes(".px86");
        private static readonly string DatabasePath = Path.Combine(AppContext.BaseDirectory, "Devices", "System", "Consoles.gdb");

        // Registrations come directly from the console projects in startup order.
        // The enum IDs remain stable even when the carousel order changes.
        private struct ConsoleRegistration
        {
            public byte Type;
            public string Name;
            public byte[] Artwork;
            public byte[] DefaultGameArtwork;
            public bool Enabled;
        }

        private static readonly List<ConsoleRegistration> registrations = new();
        private static ConsoleEntry[] unregisteredEntries = [];

        public static void Register(PX86.Consoles type, string name, string iconResource, string gameResource = "", bool enabled = true)
        {
            byte id = (byte)type;
            if (registrations.Exists(entry => entry.Type == id)) return;

            registrations.Add(new ConsoleRegistration
            {
                Type = id,
                Name = name,
                Artwork = LoadConsoleIcon(iconResource),
                DefaultGameArtwork = LoadConsoleIcon(gameResource),
                Enabled = enabled
            });
        }

        public static string GetRegisteredName(Consoles type)
        {
            for (int i = 0; i < registrations.Count; i++)
                if (registrations[i].Type == (byte)type) return registrations[i].Name;
            return string.Empty;
        }

        internal static byte[] GetRegisteredArtwork(Consoles type)
        {
            for (int i = 0; i < registrations.Count; i++)
                if (registrations[i].Type == (byte)type) return registrations[i].Artwork;
            return [];
        }

        public static byte[] GetRegisteredGameArtwork(byte type)
        {
            for (int i = 0; i < registrations.Count; i++)
                if (registrations[i].Type == type) return registrations[i].DefaultGameArtwork;
            return [];
        }

        private struct LibraryHeader
        {
            // .px86
            public byte[] magic;

            // File Type:
            //      10 = Console Library
            public byte FileType;

            public uint EntryCount;
            public uint[] EntryList;
        }

        public struct ConsoleEntry
        {
            // Console Type:
            //      00 = Playstation 1
            //      01 = Playstation 2
            //      02 = XBox
            //      03 = GameCube
            //      04 = GameBoy
            //      05 = GameBoy Advance
            //      06 = Super Nintendo
            //      07 = Nintendo
            //      08 = SEGA
            //      09 = Dreamcast
            //      0B = Game Boy Color
            public byte ConsoleType;
            public bool Enabled;

            public string Name;
            // 0x00RRGGBB. The menu uses this color to tint its moving fog.
            public uint BackColor;

            public ulong TimesPlayed;
            public ulong HoursPlayed;

            public byte[] Artwork;
            // Semicolon-separated extensions registered for the Add file picker.
            public string FileExtensions;
        }

        private LibraryHeader dbHeader;
        public ConsoleEntry[] Consoles = [];

        public void AddConsole(byte type, bool enabled, string name, byte[] artwork)
        {
            AddConsole(type, enabled, name, GetDefaultBackColor(type), artwork);
        }

        public void AddConsole(byte type, bool enabled, string name, uint backColor, byte[] artwork)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (Encoding.UTF8.GetByteCount(name) > MaxTextBytes || (artwork?.Length ?? 0) > MaxArtworkBytes) return;

            Consoles ??= [];
            if (Consoles.Length >= MaxEntries) return;

            Array.Resize(ref Consoles, Consoles.Length + 1);
            Consoles[^1] = new ConsoleEntry
            {
                ConsoleType = type,
                Enabled = enabled,
                Name = name,
                BackColor = backColor,
                Artwork = artwork ?? [],
                FileExtensions = GetDefaultFileExtensions(type),
                TimesPlayed = 0,
                HoursPlayed = 0
            };

            dbHeader.EntryCount = (uint)Consoles.Length;
        }

        public void DeleteConsole()
        {
            // The template does not identify which console should be deleted.
            // Do not remove an arbitrary entry until that argument is defined.
        }

        public void Save()
        {
            // Preserve old, currently unregistered console records for a future
            // installation. They are not displayed, and none of their fields are reset.
            ConsoleEntry[] visible = Consoles ?? [];
            ConsoleEntry[] entries = new ConsoleEntry[visible.Length + unregisteredEntries.Length];
            Array.Copy(visible, entries, visible.Length);
            Array.Copy(unregisteredEntries, 0, entries, visible.Length, unregisteredEntries.Length);
            if (entries.Length > MaxEntries) return;

            // Keep a bad entry from producing a file that Load() would reject.
            foreach (ConsoleEntry entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Name)) return;
                if (Encoding.UTF8.GetByteCount(entry.Name) > MaxTextBytes) return;
                if ((entry.Artwork?.Length ?? 0) > MaxArtworkBytes) return;
                if (Encoding.UTF8.GetByteCount(entry.FileExtensions ?? string.Empty) > 4096) return;
            }

            string tempPath = DatabasePath + ".tmp";

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);

                uint[] offsets;
                using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (BinaryWriter writer = new(stream, Encoding.UTF8))
                {
                    writer.Write(FileMagic);
                    writer.Write(ConsoleFileType);
                    writer.Write((uint)entries.Length);

                    // Reserve absolute file offsets, then write the variable-length entries.
                    long offsetTablePosition = stream.Position;
                    for (int i = 0; i < entries.Length; i++)
                        writer.Write(0u);

                    offsets = new uint[entries.Length];
                    for (int i = 0; i < entries.Length; i++)
                    {
                        if (stream.Position > uint.MaxValue) return;
                        offsets[i] = (uint)stream.Position;
                        WriteEntry(writer, entries[i]);
                    }

                    if (stream.Position > uint.MaxValue) return;

                    stream.Position = offsetTablePosition;
                    foreach (uint offset in offsets)
                        writer.Write(offset);
                }

                // Replace the old file only after writing the complete replacement.
                File.Move(tempPath, DatabasePath, true);

                dbHeader.magic = FileMagic;
                dbHeader.FileType = ConsoleFileType;
                dbHeader.EntryCount = (uint)entries.Length;
                dbHeader.EntryList = offsets;
            }
            catch (IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to save console database: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to save console database: " + ex.Message); }
        }

        public void Load()
        {
            bool databaseExists = File.Exists(DatabasePath);
            bool loaded = TryLoad();
            ConsoleEntry[] previous = loaded ? Consoles : [];
            if (databaseExists && !loaded)
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to read Consoles.gdb; existing database will not be overwritten.");
            if (!loaded) dbHeader = default;

            // The selected console was persisted as an index. Rebind that index
            // to the same stable console ID before applying the new registration order.
            string? savedSelection = Settings.GetString("last_selected_console");
            int previousSelection = int.TryParse(savedSelection, out int index) && index >= 0 && index < previous.Length ? index : -1;
            byte selectedType = previousSelection >= 0 ? previous[previousSelection].ConsoleType : byte.MaxValue;

            List<ConsoleEntry> updated = new(registrations.Count);
            bool changed = !loaded;

            for (int i = 0; i < registrations.Count; i++)
            {
                ConsoleRegistration registration = registrations[i];
                int previousIndex = Array.FindIndex(previous, entry => entry.ConsoleType == registration.Type);
                if (previousIndex >= 0)
                {
                    ConsoleEntry existing = previous[previousIndex];
                    if (registration.Artwork.Length > 0 &&
                        !(existing.Artwork ?? []).AsSpan().SequenceEqual(registration.Artwork))
                    {
                        existing.Artwork = registration.Artwork;
                        changed = true;
                    }
                    // A registered emulator is available according to its registration.
                    // An older disabled placeholder must not disable a newly implemented backend.
                    // Preserve all other saved fields, including play statistics and artwork.
                    if (existing.Enabled != registration.Enabled)
                    {
                        existing.Enabled = registration.Enabled;
                        changed = true;
                    }
                    if (string.IsNullOrEmpty(existing.FileExtensions) &&
                        (registration.Type == (byte)PX86.Consoles.Saturn || registration.Type == (byte)PX86.Consoles.Dreamcast))
                    {
                        existing.FileExtensions = GetDefaultFileExtensions(registration.Type);
                        changed = true;
                    }
                    updated.Add(existing);
                }
                else
                {
                    updated.Add(new ConsoleEntry
                    {
                        ConsoleType = registration.Type,
                        Enabled = registration.Enabled,
                        Name = registration.Name,
                        BackColor = GetDefaultBackColor(registration.Type),
                        TimesPlayed = 0,
                        HoursPlayed = 0,
                        Artwork = registration.Artwork,
                        FileExtensions = GetDefaultFileExtensions(registration.Type)
                    });
                    changed = true;
                }
            }

            List<ConsoleEntry> inactive = new();
            foreach (ConsoleEntry entry in previous)
            {
                if (!registrations.Exists(registration => registration.Type == entry.ConsoleType))
                    inactive.Add(entry);
            }
            unregisteredEntries = inactive.ToArray();

            if (!changed && previous.Length != updated.Count + unregisteredEntries.Length)
                changed = true;
            if (!changed)
            {
                for (int i = 0; i < updated.Count; i++)
                    if (previous[i].ConsoleType != updated[i].ConsoleType) { changed = true; break; }
            }

            Consoles = updated.ToArray();
            dbHeader.EntryCount = (uint)(Consoles.Length + unregisteredEntries.Length);

            if (selectedType != byte.MaxValue)
            {
                int newSelection = Array.FindIndex(Consoles, entry => entry.ConsoleType == selectedType);
                if (newSelection >= 0 && newSelection != previousSelection)
                    Settings.SetValue("last_selected_console", (uint)newSelection);
            }

            if (changed && registrations.Count > 0 && (!databaseExists || loaded)) Save();
        }

        private static byte[] LoadConsoleIcon(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return [];
            using Stream? image = typeof(ConsoleLibrary).Assembly.GetManifestResourceStream("PX86.Resources.Consoles." + name);
            if (image == null) return [];
            using MemoryStream data = new();
            image.CopyTo(data);
            return data.ToArray();
        }

        private bool TryLoad()
        {
            if (!File.Exists(DatabasePath)) return false;

            try
            {
                using FileStream stream = new(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using BinaryReader reader = new(stream, Encoding.UTF8);

                // Header: magic (5), type (1), entry count (4), then count uint offsets.
                if (stream.Length < 10 || !reader.ReadBytes(5).AsSpan().SequenceEqual(FileMagic)) return false;
                if (stream.Length > uint.MaxValue) return false;
                if (reader.ReadByte() != ConsoleFileType) return false;

                uint count = reader.ReadUInt32();
                if (count > MaxEntries || count > (stream.Length - stream.Position) / 4) return false;

                long entriesBegin = stream.Position + count * 4L;
                uint[] offsets = new uint[(int)count];

                for (int i = 0; i < offsets.Length; i++)
                {
                    offsets[i] = reader.ReadUInt32();
                    if (offsets[i] < entriesBegin || offsets[i] >= stream.Length) return false;
                    if (i > 0 && offsets[i] <= offsets[i - 1]) return false;
                }

                if (offsets.Length == 0 && stream.Position != stream.Length) return false;
                if (offsets.Length > 0 && offsets[0] != entriesBegin) return false;

                ConsoleEntry[] loaded = new ConsoleEntry[(int)count];

                for (int i = 0; i < loaded.Length; i++)
                {
                    long entryEnd = i + 1 < loaded.Length ? offsets[i + 1] : stream.Length;
                    stream.Position = offsets[i];

                    if (!TryReadEntry(reader, entryEnd, out loaded[i])) return false;
                    if (stream.Position != entryEnd) return false;
                }

                // Publish the list only after every entry has been validated.
                Consoles = loaded;
                dbHeader.magic = FileMagic;
                dbHeader.FileType = ConsoleFileType;
                dbHeader.EntryCount = count;
                dbHeader.EntryList = offsets;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void WriteEntry(BinaryWriter writer, ConsoleEntry entry)
        {
            // Entry: console type, enabled, name, background RGB, play counts, artwork.
            writer.Write(entry.ConsoleType);
            writer.Write(entry.Enabled);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.Name ?? string.Empty));
            writer.Write(entry.BackColor);
            writer.Write(entry.TimesPlayed);
            writer.Write(entry.HoursPlayed);
            WriteBytes(writer, entry.Artwork ?? []);
            WriteBytes(writer, Encoding.UTF8.GetBytes(entry.FileExtensions ?? GetDefaultFileExtensions(entry.ConsoleType)));
        }

        private static bool TryReadEntry(BinaryReader reader, long end, out ConsoleEntry entry)
        {
            // Consoles.gdb predates BackColor. Accept either entry layout so
            // upgrading PX86 doesn't discard the user's existing console list.
            long start = reader.BaseStream.Position;
            if (TryReadEntryLayout(reader, end, true, out entry)) return true;

            reader.BaseStream.Position = start;
            return TryReadEntryLayout(reader, end, false, out entry);
        }

        private static bool TryReadEntryLayout(BinaryReader reader, long end, bool hasBackColor, out ConsoleEntry entry)
        {
            entry = default;
            if (end - reader.BaseStream.Position < 2) return false;

            byte type = reader.ReadByte();
            byte enabled = reader.ReadByte();
            if (enabled > 1) return false;

            if (!TryReadBytes(reader, end, MaxTextBytes, out byte[] name)) return false;
            if (end - reader.BaseStream.Position < (hasBackColor ? 20 : 16)) return false;

            uint backColor = hasBackColor ? reader.ReadUInt32() : GetDefaultBackColor(type);
            ulong timesPlayed = reader.ReadUInt64();
            ulong hoursPlayed = reader.ReadUInt64();

            if (!TryReadBytes(reader, end, MaxArtworkBytes, out byte[] artwork)) return false;
            string extensions = GetDefaultFileExtensions(type);
            // Existing Consoles.gdb records end immediately after the artwork.
            // Newly saved entries also carry their console-specific file filters.
            if (reader.BaseStream.Position < end)
            {
                if (!TryReadBytes(reader, end, 4096, out byte[] extensionBytes)) return false;
                extensions = Encoding.UTF8.GetString(extensionBytes);
            }
            if (reader.BaseStream.Position != end) return false;
            if (type == (byte)PX86.Consoles.PS1 || type == (byte)PX86.Consoles.PS2)
            {
                if (string.IsNullOrWhiteSpace(extensions)) extensions = GetDefaultFileExtensions(type);
                var filters = new List<string>(extensions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                filters.RemoveAll(e => e.Equals(".bin", StringComparison.OrdinalIgnoreCase));
                if (!filters.Exists(e => e.Equals(".cue", StringComparison.OrdinalIgnoreCase))) filters.Add(".cue");
                extensions = string.Join(";", filters);
            }

            if (type == (byte)PX86.Consoles.PS1 || type == (byte)PX86.Consoles.Saturn || type == (byte)PX86.Consoles.Dreamcast)
            {
                if (string.IsNullOrWhiteSpace(extensions)) extensions = GetDefaultFileExtensions(type);
                var filters = new List<string>(extensions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (!filters.Exists(e => e.Equals(".chd", StringComparison.OrdinalIgnoreCase))) filters.Add(".chd");
                extensions = string.Join(";", filters);
            }

            if (type == (byte)PX86.Consoles.GameCube)
            {
                if (string.IsNullOrWhiteSpace(extensions)) extensions = GetDefaultFileExtensions(type);
                else if (!extensions.Split(';', StringSplitOptions.TrimEntries).Contains(".rvz", StringComparer.OrdinalIgnoreCase)) extensions += ";.rvz";
            }

            entry = new ConsoleEntry
            {
                ConsoleType = type,
                Enabled = enabled == 1,
                Name = Encoding.UTF8.GetString(name),
                BackColor = backColor,
                TimesPlayed = timesPlayed,
                HoursPlayed = hoursPlayed,
                Artwork = artwork,
                FileExtensions = extensions
            };

            return !string.IsNullOrWhiteSpace(entry.Name);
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

        public static string GetDefaultFileExtensions(byte consoleType)
        {
            return (PX86.Consoles)consoleType switch
            {
                PX86.Consoles.PS1 => ".iso;.cue;.img;.exe;.chd",
                PX86.Consoles.PS2 => ".iso;.cue;.img;.elf",
                PX86.Consoles.Xbox => ".iso;.xiso;.xbe",
                PX86.Consoles.GameCube => ".iso;.gcm;.rvz;.dol",
                PX86.Consoles.GameBoy => ".gb;.sgb",
                PX86.Consoles.GameBoyColor => ".gbc;.gb",
                PX86.Consoles.GBA => ".gba;.agb;.mb",
                PX86.Consoles.SNES => ".sfc;.smc;.fig;.swc",
                PX86.Consoles.NES => ".nes",
                PX86.Consoles.N64 => ".n64;.z64;.v64",
                PX86.Consoles.NDS => ".nds",
                PX86.Consoles.Sega => ".md;.gen;.bin",
                PX86.Consoles.Saturn => ".cue;.iso;.chd",
                PX86.Consoles.Dreamcast => ".gdi;.cue;.iso;.chd;.elf",
                _ => string.Empty
            };
        }

        public static uint GetDefaultBackColor(byte consoleType)
        {
            // Console themes are defined here, not in the menu presenter.
            // RGB format: 0x00RRGGBB; unknown systems use neutral silver.
            return consoleType switch
            {
                0x00 => 0x003C65C4u, // PlayStation 1 - blue
                0x01 => 0x002E6AD3u, // PlayStation 2 - electric blue
                0x02 => 0x002EAD51u, // Xbox - green
                0x03 => 0x00774CCBu, // GameCube - purple
                0x04 => 0x0092A07Bu, // GameBoy - sage green
                0x0C => 0x00617DBBu, // Nintendo DS - cobalt blue
                0x0B => 0x007493ACu, // GameBoy Color - blue teal
                0x05 => 0x006B75C6u, // GameBoy Advance - indigo
                0x06 => 0x008C73B6u, // Super Nintendo - lilac
                0x07 => 0x00C25752u, // Nintendo - red
                0x08 => 0x003E78C7u, // SEGA - blue
                0x09 => 0x00D7833Au, // Dreamcast - orange
                0x0D => 0x004C69B7u, // Saturn - blue
                _ => 0x00B8C4D0u  // Default - silver
            };
        }


    }
}
