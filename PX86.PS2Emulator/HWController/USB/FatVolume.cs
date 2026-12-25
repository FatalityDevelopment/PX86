using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    // The shape of a FAT32 volume behind a partition table, and the form of its directories.
    internal sealed class FatVolume
    {
        internal const int SectorSize = StorageMedium.SectorSize, EntrySize = 32;
        internal const uint PartitionStart = 64, ReservedSectors = 32, HeadSectors = PartitionStart + ReservedSectors;
        internal const uint RootCluster = 2, EndOfChain = 0x0FFFFFFF, ClusterMask = 0x0FFFFFFF, FirstEndMark = 0x0FFFFFF8;
        internal const byte LongNameAttribute = 0x0F, LabelAttribute = 0x08, DirectoryAttribute = 0x10;
        // Below this many clusters a volume counts as FAT16.
        internal const uint MinimumClusters = 65536;

        internal readonly uint Clusters, SectorsPerCluster, FatSectors, DataStart;
        internal long Sectors => DataStart + (long)Clusters * SectorsPerCluster;
        internal uint SecondFat => HeadSectors + FatSectors;

        internal FatVolume(uint clusters, uint sectorsPerCluster)
        {
            Clusters = clusters;
            SectorsPerCluster = sectorsPerCluster;
            FatSectors = (uint)(((ulong)clusters + 2) * 4 + SectorSize - 1) / SectorSize;
            DataStart = HeadSectors + 2 * FatSectors;
        }

        // The largest volume that fits in this many sectors.
        internal static FatVolume Fit(long sectors)
        {
            uint perCluster = 1;
            while (perCluster < 64 && sectors / perCluster > 0x40000) perCluster *= 2;
            uint clusters = (uint)Math.Min((sectors - HeadSectors) / perCluster, 0x0FFFFFF0);
            FatVolume volume = new(clusters, perCluster);
            while (volume.Sectors > sectors) volume = new(clusters -= (uint)Math.Max(1, (volume.Sectors - sectors + perCluster - 1) / perCluster), perCluster);
            if (clusters < MinimumClusters) throw new IOException("Too small for a FAT32 volume");
            return volume;
        }

        // The sectors in front of the tables.
        internal byte[] Head(uint freeClusters, uint nextFree)
        {
            byte[] head = new byte[HeadSectors * SectorSize];
            uint sectors = (uint)(Sectors - PartitionStart);
            Span<byte> partition = head.AsSpan(446, 16);
            partition[1] = 1; partition[2] = 1; partition[4] = 0x0C;
            partition[5] = 0xFE; partition[6] = 0xFF; partition[7] = 0xFF;
            BinaryPrimitives.WriteUInt32LittleEndian(partition[8..], PartitionStart);
            BinaryPrimitives.WriteUInt32LittleEndian(partition[12..], sectors);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(440), 0x36385850);
            Mark(head.AsSpan(0, SectorSize));

            Span<byte> boot = head.AsSpan((int)PartitionStart * SectorSize, SectorSize);
            boot[0] = 0xEB; boot[1] = 0x58; boot[2] = 0x90;
            Encoding.ASCII.GetBytes("PX86    ", boot[3..]);
            BinaryPrimitives.WriteUInt16LittleEndian(boot[11..], SectorSize);
            boot[13] = (byte)SectorsPerCluster;
            BinaryPrimitives.WriteUInt16LittleEndian(boot[14..], (ushort)ReservedSectors);
            boot[16] = 2;
            boot[21] = 0xF8;
            BinaryPrimitives.WriteUInt16LittleEndian(boot[24..], 63);
            BinaryPrimitives.WriteUInt16LittleEndian(boot[26..], 255);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[28..], PartitionStart);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[32..], sectors);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[36..], FatSectors);
            BinaryPrimitives.WriteUInt32LittleEndian(boot[44..], RootCluster);
            BinaryPrimitives.WriteUInt16LittleEndian(boot[48..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(boot[50..], 6);
            boot[64] = 0x80;
            boot[66] = 0x29;
            BinaryPrimitives.WriteUInt32LittleEndian(boot[67..], 0x36385850);
            Encoding.ASCII.GetBytes("PX86 USB   FAT32   ", boot[71..]);
            Mark(boot);

            Span<byte> info = head.AsSpan((int)(PartitionStart + 1) * SectorSize, SectorSize);
            BinaryPrimitives.WriteUInt32LittleEndian(info, 0x41615252);
            BinaryPrimitives.WriteUInt32LittleEndian(info[484..], 0x61417272);
            BinaryPrimitives.WriteUInt32LittleEndian(info[488..], freeClusters);
            BinaryPrimitives.WriteUInt32LittleEndian(info[492..], nextFree);
            Mark(info);
            Mark(head.AsSpan((int)(PartitionStart + 2) * SectorSize, SectorSize));
            // The copy of the three.
            head.AsSpan((int)PartitionStart * SectorSize, 3 * SectorSize).CopyTo(head.AsSpan((int)(PartitionStart + 6) * SectorSize));
            return head;
        }

        private static void Mark(Span<byte> sector) { sector[510] = 0x55; sector[511] = 0xAA; }

        // An image file with an empty volume.
        internal static void CreateImage(string path, long size)
        {
            FatVolume volume = Fit(size / SectorSize);
            using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.SetLength(size);
            file.Write(volume.Head(volume.Clusters - 1, RootCluster + 1));
            byte[] table = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(table, 0x0FFFFFF8);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4), EndOfChain);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(8), EndOfChain);
            file.Position = (long)HeadSectors * SectorSize;
            file.Write(table);
            file.Position = (long)volume.SecondFat * SectorSize;
            file.Write(table);
            byte[] label = new byte[EntrySize];
            WriteEntry(label, "PX86 USB   "u8, LabelAttribute, 0, 0, DateTime.Now);
            file.Position = (long)volume.DataStart * SectorSize;
            file.Write(label);
            file.Flush(true);
        }

        // ---- Directory entries -------------------------------------------------------------------
        internal static void WriteEntry(Span<byte> entry, ReadOnlySpan<byte> name, byte attributes, uint first, uint size, DateTime time)
        {
            name.CopyTo(entry);
            entry[11] = attributes;
            (ushort date, ushort clock) = Pack(time);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[14..], clock);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[16..], date);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[18..], date);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[20..], (ushort)(first >> 16));
            BinaryPrimitives.WriteUInt16LittleEndian(entry[22..], clock);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[24..], date);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], (ushort)first);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[28..], size);
        }

        internal static (ushort Date, ushort Time) Pack(DateTime time)
        {
            if (time.Year < 1980) time = new DateTime(1980, 1, 1);
            if (time.Year > 2107) time = new DateTime(2107, 12, 31, 23, 59, 58);
            return ((ushort)(time.Year - 1980 << 9 | time.Month << 5 | time.Day),
                (ushort)(time.Hour << 11 | time.Minute << 5 | time.Second / 2));
        }

        internal static DateTime? Unpack(ushort date, ushort time)
        {
            try
            {
                return new DateTime((date >> 9) + 1980, date >> 5 & 15, date & 31, time >> 11, time >> 5 & 63, (time & 31) * 2, DateTimeKind.Local);
            }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        internal static byte Checksum(ReadOnlySpan<byte> name)
        {
            byte sum = 0;
            for (int i = 0; i < 11; i++) sum = (byte)((sum << 7 | sum >> 1) + name[i]);
            return sum;
        }

        // Where the 13 characters of a long name's entry are.
        internal static readonly byte[] LongNamePlaces = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];

        // The entries of a name: the long ones for all but plain short names, then the short one.
        internal static int EntriesOf(string name) => 1 + (IsShort(name) ? 0 : (name.Length + 12) / 13);

        internal static void WriteLongName(Span<byte> entries, string name, ReadOnlySpan<byte> shortName)
        {
            int count = (name.Length + 12) / 13;
            byte sum = Checksum(shortName);
            for (int i = 0; i < count; i++)
            {
                Span<byte> entry = entries.Slice((count - 1 - i) * EntrySize, EntrySize);
                entry[0] = (byte)(i + 1 | (i == count - 1 ? 0x40 : 0));
                entry[11] = LongNameAttribute;
                entry[13] = sum;
                for (int k = 0; k < 13; k++)
                {
                    int at = i * 13 + k;
                    BinaryPrimitives.WriteUInt16LittleEndian(entry[LongNamePlaces[k]..], at < name.Length ? name[at] : at == name.Length ? (ushort)0 : (ushort)0xFFFF);
                }
            }
        }

        private static bool ShortCharacter(char c) => c is >= 'A' and <= 'Z' or >= '0' and <= '9' || "!#$%&'()-@^_`{}~".Contains(c);

        // Whether a name needs no long form.
        internal static bool IsShort(string name)
        {
            int dot = name.IndexOf('.');
            string stem = dot < 0 ? name : name[..dot], extension = dot < 0 ? "" : name[(dot + 1)..];
            if (stem.Length is 0 or > 8 || extension.Length > 3 || dot >= 0 && extension.Length == 0) return false;
            foreach (char c in stem) if (!ShortCharacter(c)) return false;
            foreach (char c in extension) if (!ShortCharacter(c)) return false;
            return true;
        }

        // The short names of a directory, each different.
        internal static byte[][] ShortNames(IReadOnlyList<string> names)
        {
            byte[][] result = new byte[names.Count][];
            HashSet<string> taken = [];
            Dictionary<string, int> last = [];
            for (int i = 0; i < result.Length; i++)
                if (IsShort(names[i]))
                {
                    int dot = names[i].IndexOf('.');
                    string plain = dot < 0 ? names[i].PadRight(11) : names[i][..dot].PadRight(8) + names[i][(dot + 1)..].PadRight(3);
                    taken.Add(plain);
                    result[i] = Encoding.ASCII.GetBytes(plain);
                }
            for (int i = 0; i < result.Length; i++)
            {
                if (result[i] != null) continue;
                string name = names[i].TrimStart('.').ToUpperInvariant();
                int dot = name.LastIndexOf('.');
                string stem = Reduce(dot < 0 ? name : name[..dot]), extension = dot < 0 ? "" : Reduce(name[(dot + 1)..]);
                if (extension.Length > 3) extension = extension[..3];
                if (stem.Length == 0) stem = "_";
                string key = (stem.Length > 6 ? stem[..6] : stem) + "." + extension;
                last.TryGetValue(key, out int number);
                string text;
                do
                {
                    string tail = "~" + ++number;
                    text = stem[..Math.Min(stem.Length, 8 - tail.Length)] + tail;
                    text = text.PadRight(8) + extension.PadRight(3);
                }
                while (!taken.Add(text));
                last[key] = number;
                result[i] = Encoding.ASCII.GetBytes(text);
            }
            return result;
        }

        private static string Reduce(string text)
        {
            StringBuilder result = new();
            foreach (char c in text) if (c is not (' ' or '.')) result.Append(ShortCharacter(c) ? c : '_');
            return result.ToString();
        }

        private static readonly Encoding shortText = CodePagesEncodingProvider.Instance.GetEncoding(437)!;

        // A short name as text, with the case its entry gives it.
        internal static string ShortText(ReadOnlySpan<byte> entry)
        {
            Span<byte> name = stackalloc byte[11];
            entry[..11].CopyTo(name);
            if (name[0] == 5) name[0] = 0xE5;
            string stem = shortText.GetString(name[..8]).TrimEnd(' '), extension = shortText.GetString(name[8..]).TrimEnd(' ');
            if ((entry[12] & 0x08) != 0) stem = stem.ToLowerInvariant();
            if ((entry[12] & 0x10) != 0) extension = extension.ToLowerInvariant();
            return extension.Length == 0 ? stem : stem + "." + extension;
        }
    }
}
