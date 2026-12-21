namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class CDBlock
    {
        private readonly record struct FileEntry(int Lba, int Size, byte Unit, byte Gap, byte Number, byte Attributes);
        private readonly List<FileEntry> directory = new();
        private readonly List<FileEntry> directoryScratch = new();
        private readonly byte[] directorySector = new byte[2048];
        private int fileFirst, fileCount, fileUnit, fileGap, fileUnitPosition;
        private int volumeStart;
        private FileEntry currentDirectory;

        private void ResetFileSystem()
        {
            directory.Clear(); directoryScratch.Clear(); currentDirectory = default;
            fileFirst = 2; fileCount = fileUnit = fileGap = fileUnitPosition = volumeStart = 0;
        }

        private static uint Little32(ReadOnlySpan<byte> data, int p) =>
            (uint)data[p] | (uint)data[p + 1] << 8 | (uint)data[p + 2] << 16 | (uint)data[p + 3] << 24;
        private static uint Big32(ReadOnlySpan<byte> data, int p) =>
            (uint)data[p] << 24 | (uint)data[p + 1] << 16 | (uint)data[p + 2] << 8 | data[p + 3];

        private bool DecodeDirectoryRecord(ReadOnlySpan<byte> record, out FileEntry entry)
        {
            entry = default;
            if (record.Length < 34 || record[0] != record.Length || record[32] == 0 || record[32] > record.Length - 33) return false;
            uint extent = Little32(record, 2), length = Little32(record, 10);
            if (extent != Big32(record, 6) || length != Big32(record, 14) || length > int.MaxValue || extent > 0x7FFFFF) return false;
            long lba = (long)extent + record[1] + volumeStart;
            if (lba >= disc.Tracks[^1].End || lba + (length + 2047L) / 2048 > disc.Tracks[^1].End) return false;
            int nameLength = record[32];
            int system = 33 + nameLength + ((nameLength & 1) == 0 ? 1 : 0);
            byte number = 0;
            // CD-ROM XA system-use extension: group/user IDs, attributes, XA signature, file number.
            if (system + 14 <= record.Length && record[system + 6] == 'X' && record[system + 7] == 'A')
                number = record[system + 8];
            entry = new FileEntry((int)lba, (int)length, record[26], record[27], number, record[25]);
            return true;
        }

        private bool ReadRoot(out FileEntry root)
        {
            root = default;
            foreach (var track in disc.Tracks)
            {
                if (track.Audio) continue;
                volumeStart = track.Start;
                int limit = Math.Min(track.End, track.Start + 256);
                for (int sector = track.Start + 16; sector < limit; sector++)
                {
                    if (disc.ReadSector(sector, directorySector) < 0) return false;
                    if (!directorySector.AsSpan(1, 5).SequenceEqual("CD001"u8) || directorySector[6] != 1) return false;
                    if (directorySector[0] == 255) break;
                    if (directorySector[0] != 1) continue;
                    if (directorySector[128] != 0 || directorySector[129] != 8) return false;
                    int length = directorySector[156];
                    return length >= 34 && DecodeDirectoryRecord(directorySector.AsSpan(156, length), out root);
                }
                break;
            }
            return false;
        }

        private bool ReadDirectory(FileEntry entry)
        {
            if ((entry.Attributes & 2) == 0 || entry.Size <= 0) return false;
            directoryScratch.Clear();
            int remaining = entry.Size, lba = entry.Lba;
            while (remaining > 0)
            {
                if (disc.ReadSector(lba++, directorySector) < 0) return false;
                int available = Math.Min(remaining, 2048);
                for (int offset = 0; offset < available;)
                {
                    int size = directorySector[offset];
                    if (size == 0) break;
                    if (size > available - offset || !DecodeDirectoryRecord(directorySector.AsSpan(offset, size), out FileEntry file)) return false;
                    directoryScratch.Add(file);
                    offset += size;
                }
                remaining -= available;
            }
            if (directoryScratch.Count < 2) return false;
            directory.Clear(); directory.AddRange(directoryScratch); currentDirectory = entry;
            fileFirst = 2; fileCount = Math.Min(254, directory.Count - 2);
            return true;
        }

        private void ConfigureFileSelector(int part, int firstFad, int lastFad, bool matchFile, byte fileNumber)
        {
            ClearPartition(part, 0, counts[part]);
            ResetFilter(part);
            connection = part;
            yes[part] = (byte)part;
            no[part] = 255;
            rangeStart[part] = firstFad;
            rangeLength[part] = lastFad - firstFad;
            mode[part] = (byte)(matchFile ? 0x41 : 0x40);
            filterFile[part] = fileNumber;
        }

        private bool RetainedFile(int id) => id >= 0 && id < directory.Count && (id < 2 || (id >= fileFirst && id - fileFirst < fileCount));

        private void WriteFileInfo(int offset, FileEntry entry)
        {
            uint start = (uint)(entry.Lba + 150), size = (uint)entry.Size;
            for (int i = 0; i < 4; i++)
            {
                metadata[offset + i] = (byte)(start >> (24 - i * 8));
                metadata[offset + 4 + i] = (byte)(size >> (24 - i * 8));
            }
            metadata[offset + 8] = entry.Unit; metadata[offset + 9] = entry.Gap;
            metadata[offset + 10] = entry.Number; metadata[offset + 11] = entry.Attributes;
        }

        private void StartMetadata(int bytes)
        {
            transferMetadata = true; transferPut = transferTOC = transferDelete = false;
            transferOffset = 0; transferLength = bytes;
            cr[0] = (ushort)((status << 8) | (bytes != 0 ? 0x4000 : 0));
            cr[1] = (ushort)(bytes / 2); cr[2] = cr[3] = 0;
        }

        private bool FileCommand(int opcode, int parameter, int part, int start, int count, ref ushort flags)
        {
            int id = ((command[2] & 255) << 16) | count;
            switch (opcode)
            {
                case 0x70:
                    if (part >= SelectorCount || transferLength != 0 || (free == 0 && counts[part] == 0)) return false;
                    FileEntry entry;
                    if (id == 0xFFFFFF)
                    {
                        if (!ReadRoot(out entry)) return false;
                    }
                    else
                    {
                        if (!RetainedFile(id)) return false;
                        entry = directory[id];
                    }
                    if (!ReadDirectory(entry)) return false;
                    playing = fileReading = false; scanDirection = 0; ResetCDDA();
                    position = entry.Lba + 150; status = 1;
                    ConfigureFileSelector(part, position, position + (int)((entry.Size + 2047L) / 2048), false, 0);
                    Status(); flags |= EFLS; return true;
                case 0x71:
                    if (part >= SelectorCount || directory.Count < 2 || transferLength != 0 || (free == 0 && counts[part] == 0)) return false;
                    int first = id == 0xFFFFFF ? 2 : Math.Max(2, id);
                    if (first > directory.Count) return false;
                    fileFirst = first; fileCount = Math.Min(254, directory.Count - first);
                    playing = fileReading = false; scanDirection = 0; ResetCDDA();
                    position = currentDirectory.Lba + 150; status = 1;
                    ConfigureFileSelector(part, position, position + (int)((currentDirectory.Size + 2047L) / 2048), false, 0);
                    Status();
                    flags |= EFLS; return true;
                case 0x72:
                    cr[1] = (ushort)fileCount;
                    cr[2] = (ushort)((fileFirst + fileCount >= directory.Count ? 0x100 : 0) | (fileFirst >> 16));
                    cr[3] = (ushort)fileFirst; flags |= EFLS; return true;
                case 0x73:
                    if (transferLength != 0) return false;
                    if (id == 0xFFFFFF)
                    {
                        for (int i = 0; i < fileCount; i++) WriteFileInfo(i * 12, directory[fileFirst + i]);
                        StartMetadata(fileCount * 12);
                    }
                    else
                    {
                        if (!RetainedFile(id)) return false;
                        WriteFileInfo(0, directory[id]); StartMetadata(12);
                    }
                    flags |= DRDY; return true;
                case 0x74:
                    if (part >= SelectorCount || transferLength != 0 || !RetainedFile(id)) return false;
                    FileEntry file = directory[id];
                    if ((file.Attributes & 2) != 0) return false;
                    int offset = parameter << 16 | start;
                    int sectors = (int)((file.Size + 2047L) / 2048);
                    if (offset > sectors) return false;
                    fileUnit = file.Unit; fileGap = file.Gap;
                    fileUnitPosition = fileUnit == 0 ? 0 : offset % fileUnit;
                    long firstFad = (long)file.Lba + 150 + offset + (fileUnit == 0 ? 0 : (long)(offset / fileUnit) * fileGap);
                    long lastFad = (long)file.Lba + 150 + sectors + (fileUnit == 0 || sectors == 0 ? 0 : (long)((sectors - 1) / fileUnit) * fileGap);
                    if (offset == sectors) firstFad = lastFad;
                    if (firstFad > disc.Tracks[^1].End + 150L || lastFad > disc.Tracks[^1].End + 150L) return false;
                    ResetCDDA(); scanDirection = 0;
                    position = (int)firstFad; end = (int)lastFad;
                    ConfigureFileSelector(part, position, end, true, file.Number);
                    fileReading = playing = offset < sectors;
                    status = (byte)(playing ? 3 : 1); Status();
                    hirq &= unchecked((ushort)~EFLS);
                    if (!playing) flags |= EFLS;
                    return true;
                default: return false;
            }
        }
    }
}
