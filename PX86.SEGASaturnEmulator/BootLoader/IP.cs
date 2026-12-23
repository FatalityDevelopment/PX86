using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.BootLoader
{
    internal static class IP
    {
        private const int SectorSize = 2048;
        // Work RAM-H layout used by the BIOS disc boot.
        internal const uint LoadAddress = 0x06002000;
        internal const uint SystemIDCopy = 0x06000C00;
        // The header's sizes, stacks (master, slave) and 1st read address, which the
        // kernel keeps: the slave starts on the stack found here.
        private const uint BootValuesCopy = 0x060002A0;
        // System ID (0x100) and security code (0xD00) precede the area codes
        // and the application initial program.
        internal const uint AreaCodeEntry = LoadAddress + 0xE00;
        private const uint MasterStack = LoadAddress;
        private const int MaximumSize = 0x8000;
        // CD block HIRQ: writing 0 to a bit acknowledges it.
        private const uint CDBlockHIRQ = 0x25890008;
        private const uint DiscChanged = 0x0020;

        private static uint Big32(ReadOnlySpan<byte> data, int p) =>
            (uint)data[p] << 24 | (uint)data[p + 1] << 16 | (uint)data[p + 2] << 8 | data[p + 3];
        private static uint Little32(ReadOnlySpan<byte> data, int p) =>
            (uint)data[p] | (uint)data[p + 1] << 8 | (uint)data[p + 2] << 16 | (uint)data[p + 3] << 24;

        // The kernel's disc boot: the system area to 0x06002000, its system ID to the
        // kernel copy, and the first root-directory file to the 1st read address.
        internal static int Load(DiscImage disc, TLB tlb, out uint firstRead, out uint stack, out string error)
        {
            stack = MasterStack;
            int result = ReadIP(disc, out _, out firstRead, out error);
            if (result < 0) return result;
            // All 16 sectors, whatever the header's size: discs keep code past it.
            byte[] ip = new byte[MaximumSize];
            for (int i = 0; i < MaximumSize / SectorSize; i++)
                if (disc.ReadSector(disc.Tracks[0].Start + i, ip.AsSpan(i * SectorSize, SectorSize)) < 0)
                {
                    error = "system area read failed.";
                    return -2;
                }
            if (Big32(ip, 0xE8) != 0) stack = Big32(ip, 0xE8);
            result = Write(tlb, LoadAddress, ip);
            if (result >= 0) result = Write(tlb, SystemIDCopy, ip.AsSpan(0, 0x100));
            if (result >= 0) result = Write(tlb, BootValuesCopy, ip.AsSpan(0xE0, 0x20));
            if (result < 0)
            {
                error = "IP bus write failed.";
                return result;
            }
            result = ReadFirstFile(disc, out _, out byte[] file, out error);
            if (result < 0) return result;
            result = Write(tlb, firstRead, file);
            if (result < 0)
            {
                error = $"1st read file does not fit at {firstRead:X8} ({file.Length:X} bytes).";
                return result;
            }
            // The BIOS acknowledges the power-on disc change once it has booted
            // the disc. Games treat a pending DCHG as a swapped disc.
            result = tlb.TLB_Write(CDBlockHIRQ, 16, ~DiscChanged & 0xFFFFu);
            if (result < 0) error = "CD block HIRQ write failed.";
            return result;
        }

        // The disc's initial program, with its header, and where the first file goes.
        internal static int ReadIP(DiscImage disc, out byte[] ip, out uint firstRead, out string error)
        {
            firstRead = 0;
            ip = [];
            error = string.Empty;
            if (disc.Tracks.Count == 0 || disc.Tracks[0].Audio || disc.Tracks[0].End <= disc.Tracks[0].Start)
            {
                error = "the disc has no data track.";
                return -2;
            }
            DiscImage.Track track = disc.Tracks[0];
            byte[] sector = new byte[SectorSize];
            if (disc.ReadSector(track.Start, sector) < 0 || !sector.AsSpan(0, 16).SequenceEqual("SEGA SEGASATURN "u8))
            {
                error = "the disc has no Saturn boot header.";
                return -2;
            }
            uint size = Big32(sector, 0xE0);
            firstRead = Big32(sector, 0xF0);
            if (size < 0xE00 || size > MaximumSize)
            {
                error = $"invalid IP size {size:X}.";
                return -2;
            }
            ip = new byte[(size + SectorSize - 1) / SectorSize * SectorSize];
            for (int i = 0; i < ip.Length / SectorSize; i++)
                if (disc.ReadSector(track.Start + i, ip.AsSpan(i * SectorSize, SectorSize)) < 0)
                {
                    error = "IP read failed.";
                    return -2;
                }
            Array.Resize(ref ip, (int)size);
            return 0;
        }

        // The first file of the root directory (after ReadIP accepted the disc).
        internal static int ReadFirstFile(DiscImage disc, out string name, out byte[] file, out string error)
        {
            name = error = string.Empty;
            file = [];
            DiscImage.Track track = disc.Tracks[0];
            byte[] sector = new byte[SectorSize];
            // ISO 9660 primary volume descriptor, root directory record at 156.
            if (disc.ReadSector(track.Start + 16, sector) < 0 || sector[0] != 1 ||
                !sector.AsSpan(1, 5).SequenceEqual("CD001"u8))
            {
                error = "the disc has no ISO 9660 volume.";
                return -2;
            }
            int rootLba = track.Start + (int)Little32(sector, 156 + 2);
            int rootSize = (int)Little32(sector, 156 + 10);
            int fileLba = -1, fileSize = 0;
            for (int lba = rootLba, remaining = rootSize; remaining > 0 && fileLba < 0; lba++, remaining -= SectorSize)
            {
                if (disc.ReadSector(lba, sector) < 0)
                {
                    error = "root directory read failed.";
                    return -2;
                }
                for (int offset = 0, records = 0; offset < Math.Min(remaining, SectorSize) && sector[offset] != 0; offset += sector[offset])
                {
                    // Skip "." and "..": the first sector starts with them.
                    bool self = lba == rootLba && records++ < 2;
                    if (self || (sector[offset + 25] & 2) != 0) continue;
                    fileLba = track.Start + (int)Little32(sector, offset + 2) + sector[offset + 1];
                    fileSize = (int)Little32(sector, offset + 10);
                    name = System.Text.Encoding.ASCII.GetString(sector, offset + 33, sector[offset + 32]).Split(';')[0];
                    break;
                }
            }
            if (fileLba < 0 || fileSize <= 0)
            {
                error = "the disc has no 1st read file.";
                return -2;
            }
            file = new byte[(fileSize + SectorSize - 1) / SectorSize * SectorSize];
            for (int i = 0; i < file.Length / SectorSize; i++)
                if (disc.ReadSector(fileLba + i, file.AsSpan(i * SectorSize, SectorSize)) < 0)
                {
                    error = "1st read file read failed.";
                    return -2;
                }
            Array.Resize(ref file, fileSize);
            return 0;
        }

        private static int Write(TLB tlb, uint address, ReadOnlySpan<byte> data)
        {
            int i = 0;
            for (; i + 4 <= data.Length && ((address + (uint)i) & 3) == 0; i += 4)
            {
                int result = tlb.TLB_Write(address + (uint)i, 32, Big32(data, i));
                if (result < 0) return result;
            }
            for (; i < data.Length; i++)
            {
                int result = tlb.TLB_Write(address + (uint)i, 8, data[i]);
                if (result < 0) return result;
            }
            return 0;
        }

        internal static int DetectExpansionRAM(DiscImage disc)
        {
            if (disc.Tracks.Count == 0) return 0;
            DiscImage.Track track = disc.Tracks[0];
            if (track.Number != 1 || track.Audio || track.End <= track.Start) return 0;
            Span<byte> sector = stackalloc byte[SectorSize];
            if (disc.ReadSector(track.Start, sector) < 0 ||
                !sector[..16].SequenceEqual("SEGA SEGASATURN "u8)) return 0;
            // W identifies expansion RAM support, not its exact capacity.
            return sector.Slice(0x50, 16).Contains((byte)'W') ? 4 : 0;
        }

        internal static byte DetectArea(DiscImage disc)
        {
            // The region field is in the first data sector of a Saturn boot disc.
            // This changes the SMPC hardware area, not the BIOS or disc contents.
            if (disc.Tracks.Count == 0) return 4;
            DiscImage.Track track = disc.Tracks[0];
            if (track.Number != 1 || track.Audio || track.End <= track.Start) return 4;
            Span<byte> sector = stackalloc byte[SectorSize];
            if (disc.ReadSector(track.Start, sector) < 0 ||
                !sector[..16].SequenceEqual("SEGA SEGASATURN "u8)) return 4;
            ReadOnlySpan<byte> areas = sector.Slice(0x40, 16);
            // For multi-region discs retain the existing NTSC-U preference where supported.
            if (areas.Contains((byte)'U')) return 4;
            foreach (byte symbol in areas)
            {
                switch (symbol)
                {
                    case (byte)'J': return 1;
                    case (byte)'T': return 2;
                    case (byte)'E': return 12;
                }
            }
            return 4;
        }
    }
}
