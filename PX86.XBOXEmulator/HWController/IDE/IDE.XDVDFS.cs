using System.Buffers.Binary;

namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class IDE
    {
        // Mount-time validation of the actual root executable. This is not a
        // second filesystem implementation: the guest kernel still owns all
        // filesystem access and XBE loading. The probe only gates logical ISO
        // compatibility, which must never apply to arbitrary DVD data.
        private static bool HasBootXbe(FileStream image, long partition) => FindBootXbe(image, partition, out _, out _);

        // Every file of the disc: its position in the image, and its size. Damaged entries are left out.
        private static List<(long Start, long Size)> DiscFiles(FileStream image, long partition)
        {
            const int sector = 2048;
            var files = new List<(long, long)>();
            var folders = new Stack<(long Start, uint Size)>();
            var known = new HashSet<long>();
            long position = image.Position, volumeSize = image.Length - partition;
            Span<byte> root = stackalloc byte[8];
            image.Position = partition + 32L * sector + 20;
            image.ReadExactly(root);
            folders.Push((BinaryPrimitives.ReadUInt32LittleEndian(root) * (long)sector, BinaryPrimitives.ReadUInt32LittleEndian(root[4..])));
            while (folders.TryPop(out var folder))
            {
                if (folder.Size is < 14 or > 0x40000 || folder.Start > volumeSize - folder.Size || !known.Add(folder.Start)) continue;
                byte[] table = new byte[folder.Size];
                image.Position = partition + folder.Start;
                image.ReadExactly(table);
                var pending = new Stack<int>();
                var visited = new HashSet<int>();
                pending.Push(0);
                while (pending.TryPop(out int index))
                {
                    if (index * 4 > table.Length - 14 || !visited.Add(index)) continue;
                    ReadOnlySpan<byte> entry = table.AsSpan(index * 4, 14);
                    int left = BinaryPrimitives.ReadUInt16LittleEndian(entry), right = BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]);
                    if (left == 0xFFFF) continue;
                    long start = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) * (long)sector;
                    uint size = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
                    if ((entry[12] & 0x10) != 0) folders.Push((start, size));
                    else if (size != 0 && start <= volumeSize - size) files.Add((partition + start, size));
                    if (left != 0) pending.Push(left);
                    if (right != 0) pending.Push(right);
                }
            }
            image.Position = position;
            return files;
        }

        private static bool FindBootXbe(FileStream image, long partition, out long executable, out long executableSize)
        {
            executable = executableSize = 0;
            const int sector = 2048;
            long volumeSize = image.Length - partition;
            if (volumeSize < 33L * sector) return false;
            Span<byte> descriptor = stackalloc byte[sector];
            image.Position = partition + 32L * sector;
            image.ReadExactly(descriptor);
            if (!descriptor[..20].SequenceEqual("MICROSOFT*XBOX*MEDIA"u8)) return false;
            long root = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[20..]) * (long)sector;
            long rootSize = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[24..]);
            if (rootSize < 14 || root < 33L * sector || root > volumeSize - rootSize) return false;

            Span<byte> entry = stackalloc byte[14];
            Span<byte> name = stackalloc byte[255];
            // A 16-bit child index addresses four-byte units. A bitset bounds
            // the walk to valid offsets and prevents cycles on corrupt images.
            Span<byte> visited = stackalloc byte[8192];
            visited.Clear();
            Stack<int> pending = new();
            pending.Push(0);
            while (pending.Count != 0)
            {
                int index = pending.Pop();
                if (index == 0xFFFF || (visited[index >> 3] & (1 << (index & 7))) != 0) continue;
                visited[index >> 3] |= (byte)(1 << (index & 7));
                int offset = index * 4;
                if (offset > rootSize - 14 || (offset & (sector - 1)) > sector - 14) return false;
                image.Position = partition + root + offset;
                image.ReadExactly(entry);
                int length = entry[13];
                if (length == 0 || offset + 14 + length > rootSize ||
                    (offset & (sector - 1)) + 14 + length > sector) return false;
                image.ReadExactly(name[..length]);
                int left = BinaryPrimitives.ReadUInt16LittleEndian(entry);
                int right = BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]);
                if (left != 0 && left != 0xFFFF) pending.Push(left);
                if (right != 0 && right != 0xFFFF) pending.Push(right);
                if ((entry[12] & 0x10) != 0 || length != 11) continue;
                ReadOnlySpan<byte> target = "default.xbe"u8;
                bool match = true;
                for (int i = 0; i < length; i++)
                {
                    byte c = name[i];
                    if (c >= (byte)'A' && c <= (byte)'Z') c += 32;
                    if (c != target[i]) { match = false; break; }
                }
                if (!match) continue;
                long start = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) * (long)sector;
                long size = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
                if (size < 0x178 || start < 33L * sector || start > volumeSize - size) return false;
                Span<byte> header = stackalloc byte[0x178];
                image.Position = partition + start;
                image.ReadExactly(header);
                if (!header[..4].SequenceEqual("XBEH"u8) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header[0x104..]) != 0x10000) return false;
                uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x108..]);
                uint imageSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x10C..]);
                uint certAddress = BinaryPrimitives.ReadUInt32LittleEndian(header[0x118..]);
                long cert = (long)certAddress - 0x10000;
                if (headerSize < 0x178 || headerSize > size || imageSize < headerSize ||
                    cert < 0x178 || cert > headerSize - 0xA4L) return false;
                Span<byte> certificate = stackalloc byte[0xA4];
                image.Position = partition + start + cert;
                image.ReadExactly(certificate);
                uint certSize = BinaryPrimitives.ReadUInt32LittleEndian(certificate);
                // The retail loader requires at least the original 0x1D0-byte
                // certificate. A title must explicitly allow Xbox DVD media.
                if (certSize < 0x1D0 || certSize > headerSize - cert ||
                    (BinaryPrimitives.ReadUInt32LittleEndian(certificate[0x9C..]) & 2) == 0) return false;
                executable = partition + start; executableSize = size;
                return true;
            }
            return false;
        }
    }
}
