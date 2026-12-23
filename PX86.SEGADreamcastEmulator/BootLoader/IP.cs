using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.BootLoader
{
    // The boot ROM's disc boot, performed directly: IP.BIN (16 sectors at the start
    // of the boot track) to 0x8C008000 and the file it names to 0x8C010000. The boot
    // track is the first high-density data track of a GD-ROM, or the last data track
    // (second session) of a CD-ROM, whose boot file is stored scrambled.
    internal static unsafe class IP
    {
        private const int SectorSize = 2048;
        internal const uint LoadAddress = 0x8C008000;
        internal const uint FirstRead = 0x8C010000;
        // State at the boot file's entry (0xAC010000) after the boot ROM and IP.BIN's
        // bootstrap: privileged, register bank 1, blocked, every other register clear.
        internal const uint Entry = 0xAC010000;
        internal const uint EntrySR = 0x700000F0, EntryFPSCR = 0x00040001;
        internal const uint EntryGBR = 0x8C000000, EntryVBR = 0x8C00F400, EntryStack = 0x8C00F400;

        // A Windows CE disc's boot file starts with a header sector, which goes here instead.
        internal const uint HeaderAddress = 0x8CE01000;

        private static uint Little32(ReadOnlySpan<byte> data, int p) =>
            (uint)data[p] | (uint)data[p + 1] << 8 | (uint)data[p + 2] << 16 | (uint)data[p + 3] << 24;

        internal static int Load(DiscImage disc, out string error)
        {
            int result = ReadBootstrap(disc, out DiscImage.Track? track, out bool gd, out byte[] ip, out error);
            if (result < 0) return result;
            ip.CopyTo(RAM.Bytes(RAM.MAIN_RAM)[(int)(LoadAddress & 0x00FFFFFF)..]);
            result = ReadBootFile(disc, track!, gd, ip, out _, out byte[] file, out error);
            if (result < 0) return result;
            // Bit 0 of the peripheral field (0x38): a Windows CE program.
            if (uint.TryParse(System.Text.Encoding.ASCII.GetString(ip, 0x38, 7), System.Globalization.NumberStyles.HexNumber, null, out uint peripherals) &&
                (peripherals & 1u) != 0 && file.Length > SectorSize)
            {
                file.AsSpan(0, SectorSize).CopyTo(RAM.Bytes(RAM.MAIN_RAM)[(int)(HeaderAddress & 0x00FFFFFF)..]);
                file = file[SectorSize..];
            }
            file.CopyTo(RAM.Bytes(RAM.MAIN_RAM)[(int)(FirstRead & 0x00FFFFFF)..]);
            return 0;
        }

        // The region the disc may run in (the area field at 0x30): 1 USA before 2 Europe before
        // 0 Japan. Without a readable disc, USA.
        internal static int Region(DiscImage disc)
        {
            if (disc.Tracks.Count == 0 || ReadBootstrap(disc, out _, out _, out byte[] ip, out _) < 0) return 1;
            string areas = System.Text.Encoding.ASCII.GetString(ip, 0x30, 8);
            return areas.Contains('U') ? 1 : areas.Contains('E') ? 2 : areas.Contains('J') ? 0 : 1;
        }

        // The boot track and its first 16 sectors (IP.BIN).
        internal static int ReadBootstrap(DiscImage disc, out DiscImage.Track? track, out bool gd, out byte[] ip, out string error)
        {
            error = string.Empty;
            track = null;
            ip = new byte[16 * SectorSize];
            gd = disc.Tracks.Count >= 3 && disc.Tracks[2].Start >= 45000;
            foreach (DiscImage.Track t in disc.Tracks)
            {
                if (t.Audio) continue;
                if (gd ? t.Start >= 45000 : true)
                {
                    track = t;
                    if (gd) break;
                }
            }
            if (track == null)
            {
                error = "the disc has no boot data track.";
                return -2;
            }
            for (int i = 0; i < 16; i++)
            {
                if (disc.ReadSector(track.Start + i, ip.AsSpan(i * SectorSize, SectorSize)) < 0)
                {
                    error = "IP.BIN read failed.";
                    return -2;
                }
            }
            if (!ip.AsSpan(0, 16).SequenceEqual("SEGA SEGAKATANA "u8))
            {
                error = "the disc has no Dreamcast boot header.";
                return -2;
            }
            return 0;
        }

        // The file IP.BIN names, as it lies in memory.
        internal static int ReadBootFile(DiscImage disc, DiscImage.Track track, bool gd, byte[] ip, out string bootName, out byte[] image, out string error)
        {
            error = string.Empty;
            image = [];
            bootName = System.Text.Encoding.ASCII.GetString(ip, 0x60, 16).Trim().TrimEnd('\0');

            // ISO 9660: the primary volume descriptor sits 16 sectors into the track. Its
            // extents are absolute on some discs and track-relative on others; the root
            // directory's own "." record tells which.
            byte[] sector = new byte[SectorSize];
            if (disc.ReadSector(track.Start + 16, sector) < 0 || sector[0] != 1 || !sector.AsSpan(1, 5).SequenceEqual("CD001"u8))
            {
                error = "the boot track has no ISO 9660 volume.";
                return -2;
            }
            int rootExtent = (int)Little32(sector, 156 + 2);
            int rootSize = (int)Little32(sector, 156 + 10);
            int bias = int.MinValue;
            foreach (int candidate in new[] { 0, -150, track.Start })
            {
                if (disc.ReadSector(rootExtent + candidate, sector) < 0) continue;
                if (sector[0] >= 34 && (int)Little32(sector, 2) == rootExtent) { bias = candidate; break; }
            }
            if (bias == int.MinValue)
            {
                error = "the ISO 9660 root directory was not found.";
                return -2;
            }
            int fileExtent = -1, fileSize = 0;
            for (int lba = rootExtent + bias, remaining = rootSize; remaining > 0 && fileExtent < 0; lba++, remaining -= SectorSize)
            {
                if (disc.ReadSector(lba, sector) < 0)
                {
                    error = "root directory read failed.";
                    return -2;
                }
                for (int p = 0; p < SectorSize && sector[p] != 0; p += sector[p])
                {
                    int nameLength = sector[p + 32];
                    string name = System.Text.Encoding.ASCII.GetString(sector, p + 33, nameLength);
                    int version = name.IndexOf(';');
                    if (version >= 0) name = name[..version];
                    if (!name.Equals(bootName, StringComparison.OrdinalIgnoreCase)) continue;
                    fileExtent = (int)Little32(sector, p + 2) + bias;
                    fileSize = (int)Little32(sector, p + 10);
                    break;
                }
            }
            if (fileExtent < 0)
            {
                error = $"boot file {bootName} not found.";
                return -2;
            }
            if (fileSize <= 0 || FirstRead + (uint)fileSize > 0x8D000000u)
            {
                error = $"boot file {bootName} has an invalid size ({fileSize}).";
                return -2;
            }
            byte[] file = new byte[(fileSize + SectorSize - 1) / SectorSize * SectorSize];
            for (int i = 0; i < file.Length / SectorSize; i++)
            {
                if (disc.ReadSector(fileExtent + i, file.AsSpan(i * SectorSize, SectorSize)) < 0)
                {
                    error = $"boot file {bootName} read failed.";
                    return -2;
                }
            }
            image = new byte[fileSize];
            if (gd)
                file.AsSpan(0, fileSize).CopyTo(image);
            else
                Descramble(file.AsSpan(0, fileSize), image);
            return 0;
        }

        // CD-ROM boot files are stored as 32-byte slices shuffled by a size-seeded
        // generator: 2 MiB windows first, then halving windows, then the tail as is.
        private static void Descramble(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            uint seed = (uint)source.Length & 0xFFFF;
            int remaining = source.Length, offset = 0;
            int[] index = new int[0x200000 / 32];
            for (int chunk = 0x200000; chunk >= 32; chunk >>= 1)
            {
                while (remaining >= chunk)
                {
                    int slices = chunk >> 5;
                    for (int i = 0; i < slices; i++) index[i] = i;
                    int from = offset;
                    for (int i = slices - 1; i >= 0; i--)
                    {
                        seed = (seed * 2109 + 9273) & 0x7FFF;
                        int x = (int)(((seed + 0xC000) & 0xFFFF) * (uint)i >> 16);
                        (index[i], index[x]) = (index[x], index[i]);
                        source.Slice(from, 32).CopyTo(destination.Slice(offset + 32 * index[i], 32));
                        from += 32;
                    }
                    remaining -= chunk;
                    offset += chunk;
                }
            }
            if (remaining > 0) source.Slice(offset, remaining).CopyTo(destination.Slice(offset, remaining));
        }

        // A standalone executable: an SH ELF (PT_LOAD segments into system memory) or
        // a raw binary at 0x8C010000. Returns the entry point.
        internal static int LoadExecutable(string path, out uint entry, out string error)
        {
            entry = 0;
            error = string.Empty;
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = e.Message;
                return -2;
            }
            if (data.Length >= 0x34 && data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F')
            {
                if (data[4] != 1 || data[5] != 1 || BitConverter.ToUInt16(data, 18) != 42)
                {
                    error = "the ELF is not a 32-bit little-endian SuperH executable.";
                    return -2;
                }
                entry = BitConverter.ToUInt32(data, 24);
                uint phoff = BitConverter.ToUInt32(data, 28);
                int phentsize = BitConverter.ToUInt16(data, 42), phnum = BitConverter.ToUInt16(data, 44);
                for (int n = 0; n < phnum; n++)
                {
                    int ph = (int)phoff + n * phentsize;
                    if (ph + 32 > data.Length || BitConverter.ToUInt32(data, ph) != 1) continue;   // PT_LOAD
                    uint offset = BitConverter.ToUInt32(data, ph + 4), paddr = BitConverter.ToUInt32(data, ph + 8);
                    uint fileSize = BitConverter.ToUInt32(data, ph + 16), memSize = BitConverter.ToUInt32(data, ph + 20);
                    uint physical = paddr & 0x1FFFFFFFu;
                    if ((physical & 0x1C000000u) != 0x0C000000u || (physical & 0x00FFFFFFu) + memSize > RAM.SIZE_MAIN_RAM ||
                        offset + fileSize > data.Length)
                    {
                        error = $"ELF segment at {paddr:X8} is outside system memory.";
                        return -2;
                    }
                    int at = (int)(physical & 0x00FFFFFFu);
                    RAM.Bytes(RAM.MAIN_RAM).Slice(at, (int)memSize).Clear();
                    data.AsSpan((int)offset, (int)fileSize).CopyTo(RAM.Bytes(RAM.MAIN_RAM)[at..]);
                }
                return 0;
            }
            if (data.Length == 0 || (FirstRead & 0x00FFFFFFu) + data.Length > RAM.SIZE_MAIN_RAM)
            {
                error = "the binary does not fit system memory at 8C010000.";
                return -2;
            }
            data.CopyTo(RAM.Bytes(RAM.MAIN_RAM)[(int)(FirstRead & 0x00FFFFFFu)..]);
            entry = FirstRead;
            return 0;
        }
    }
}
