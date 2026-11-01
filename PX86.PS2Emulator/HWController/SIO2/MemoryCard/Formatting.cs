using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        private static byte[] CreateBlankFormatted8MbCard() => CreateFormattedStorage(RawCardSize);

        private static byte[] CreateFormattedStorage(int storageSize)
        {
            byte[] img = new byte[storageSize];

            // Flash erased state is all 0xFF, not all zero.
            for (int i = 0; i < img.Length; i++)
                img[i] = 0xFF;

            Array.Clear(img, 0x000, 0x180);

            WriteAscii(img, 0x000000, "Sony PS2 Memory Card Format ");
            WriteAscii(img, 0x00001C, "1.2.0.0");
            WriteU16(img, 0x000028, 512);    // page_len
            WriteU16(img, 0x00002A, 2);      // pages_per_cluster
            WriteU16(img, 0x00002C, 16);     // pages_per_block
            WriteU16(img, 0x00002E, 0xFF00); // unused
            WriteU32(img, 0x000030, 8192);   // clusters_per_card
            WriteU32(img, 0x000034, 41);     // alloc_offset
            WriteU32(img, 0x000038, 8135);   // alloc_end
            WriteU32(img, 0x00003C, 0);      // rootdir_cluster (relative; must be 0)
            WriteU32(img, 0x000040, 1023);   // backup_block1
            WriteU32(img, 0x000044, 1022);   // backup_block2
            // 0x48-0x4F padding stays zero (from Array.Clear).
            WriteU32(img, 0x000050, 8);      // ifc_list[0] (rest of ifc_list = 0)

            // Bad block table: 32 entries of -1.
            for (int off = 0x0000D0; off < 0x000150; off += 4)
                WriteU32(img, off, 0xFFFFFFFF);

            img[0x000150] = 0x02;            // card_type = PS2
            img[0x000151] = 0x2B;            // card_flags: CF_USE_ECC | CF_BAD_BLOCK | ...
            // 0x152 unused (u16) stays 0.
            WriteU32(img, 0x000154, 1024);   // cluster_size (bytes)
            WriteU32(img, 0x000158, 256);    // FATentries_per_cluster
            WriteU32(img, 0x00015C, 8);      // clusters_per_block
            WriteU32(img, 0x000160, 0xFFFFFFFF); // cardform
            // 0x164-0x16F stay zero.
            WriteU32(img, 0x000170, 8001);   // max_allocatable_clusters
            // 0x174-0x17B stay zero.
            WriteU32(img, 0x00017C, 0xFFFFFFFF); // (trailing field, matches reference)

            InitializeFormattedFilesystem(img);

            // Every page's 16-byte spare area must carry valid ECC or the IOP
            // mcman driver rejects/corrupts the card on read. Game writes already
            // include mcman-computed ECC, but synthesized pages need it generated.
            RecomputeAllEcc(img);

            // This is enough for probing, formatted-card detection, root listing,
            // and superblock/FAT reads. Full save support still requires proper
            // FAT and directory entry mutation.
            return img;
        }

        private static void InitializeFormattedFilesystem(byte[] img)
        {
            const int indirectFatCluster = 8;
            const int firstFatCluster = 9;
            const int fatClusterCount = 32;
            const int rootDirectoryCluster = 41;

            int indirectOff = ClusterLogicalDataOffset(indirectFatCluster, 0);
            for (int i = 0; i < fatClusterCount; i++)
                WriteU32(img, indirectOff + (i * 4), (uint)(firstFatCluster + i));

            for (int cluster = firstFatCluster; cluster < firstFatCluster + fatClusterCount; cluster++)
                ClearClusterData(img, cluster);

            // FAT entry 0 is rootdir_cluster, relative to alloc_offset. Mark it
            // as allocated/end-of-chain and leave all other entries free.
            WriteU32(img, ClusterLogicalDataOffset(firstFatCluster, 0), 0xFFFFFFFF);

            ClearClusterData(img, rootDirectoryCluster);
            WriteDirectoryEntry(img, ClusterLogicalDataOffset(rootDirectoryCluster, 0), ".", length: 2, cluster: 0);
            WriteDirectoryEntry(img, ClusterLogicalDataOffset(rootDirectoryCluster, 512), "..", length: 0, cluster: 0);
        }

        private void ImportDirectoryTree(string rootPath)
        {
            const int allocOffset = 41;
            const int rootRelativeCluster = 0;

            int rootEntryCount = CountImportedEntries(rootPath);
            WriteU32(card, ClusterLogicalDataOffset(allocOffset + rootRelativeCluster, 0x04), (uint)(rootEntryCount + 2));

            if (rootEntryCount == 0)
                return;

            int nextRelativeCluster = 1;
            List<int> rootEntryClusters = new List<int>();
            int rootClustersNeeded = (rootEntryCount + 1) / 2;
            int previousRel = rootRelativeCluster;

            for (int i = 0; i < rootClustersNeeded; i++)
            {
                int rel = nextRelativeCluster++;
                ClearDirectoryCluster(allocOffset + rel);
                rootEntryClusters.Add(rel);
                WriteFatEntry(card, previousRel, (uint)rel);
                previousRel = rel;
            }

            WriteFatEntry(card, previousRel, 0xFFFFFFFF);

            int entryIndex = 0;
            foreach (FileSystemInfo info in importEntries[rootPath])
                WriteImportedEntry(info.FullName, rootEntryClusters, ref entryIndex, rootRelativeCluster, ref nextRelativeCluster);
        }

        private void WriteImportedEntry(string path, List<int> directoryClusters, ref int entryIndex, int parentRelativeCluster, ref int nextRelativeCluster)
        {
            bool isDirectory = Directory.Exists(path);
            string name = Path.GetFileName(path);

            if (string.IsNullOrEmpty(name))
                return;

            int entryCluster = directoryClusters[entryIndex / 2];
            int entryOffset = ClusterLogicalDataOffset(41 + entryCluster, (entryIndex % 2) * 512);
            // Linear index of THIS entry within its parent directory ("." and ".."
            // occupy slots 0 and 1, so the first real entry is index 2). mcman stores
            // this in a subdirectory's "." entry (dir_entry) and validates it on ChDir.
            int parentLinearIndex = entryIndex + 2;
            entryIndex++;

            if (isDirectory)
            {
                int dirRel = nextRelativeCluster++;
                ClearDirectoryCluster(41 + dirRel);
                WriteFatEntry(card, dirRel, 0xFFFFFFFF);
                uint directoryLength = (uint)(CountImportedEntries(path) + 2);
                // PS2 mc format: a subdir's "." entry links UP to its parent --
                // cluster = parent's first cluster (relative), dir_entry = this dir's
                // index in the parent. ".." is a placeholder with zeroed fields.
                // (Old code wrongly set "." cluster to the dir's OWN cluster and left
                // dir_entry = 0, so mcman's ChDir parent-link check failed -> NotEmpty.)
                WriteDirectoryEntry(card, ClusterLogicalDataOffset(41 + dirRel, 0), ".", length: directoryLength, cluster: (uint)parentRelativeCluster, isDirectory: true, dirEntry: (uint)parentLinearIndex);
                WriteDirectoryEntry(card, ClusterLogicalDataOffset(41 + dirRel, 512), "..", length: 0, cluster: 0, isDirectory: true);
                WriteDirectoryEntry(card, entryOffset, name, length: directoryLength, cluster: (uint)dirRel, isDirectory: true);
                ApplyImportedMetadata(path, entryOffset);
                card.AsSpan(entryOffset + 8, 8).CopyTo(card.AsSpan(ClusterLogicalDataOffset(41 + dirRel, 8)));
                card.AsSpan(entryOffset + 24, 12).CopyTo(card.AsSpan(ClusterLogicalDataOffset(41 + dirRel, 24)));
                ImportDirectoryChildren(path, dirRel, ref nextRelativeCluster);
                return;
            }

            FileInfo info = new FileInfo(path);
            int firstRel = AllocateImportedFileBacking(path, info.Length, ref nextRelativeCluster);
            WriteDirectoryEntry(card, entryOffset, name, length: (uint)Math.Min(info.Length, uint.MaxValue), cluster: (uint)firstRel, isDirectory: false);
            ApplyImportedMetadata(path, entryOffset);
        }

        private void ImportDirectoryChildren(string directoryPath, int directoryRelativeCluster, ref int nextRelativeCluster)
        {
            int childCount = CountImportedEntries(directoryPath);
            if (childCount == 0)
                return;

            List<int> childEntryClusters = new List<int>();
            int clustersNeeded = (childCount + 1) / 2;
            int previousRel = directoryRelativeCluster;

            for (int i = 0; i < clustersNeeded; i++)
            {
                int rel = nextRelativeCluster++;
                ClearDirectoryCluster(41 + rel);
                childEntryClusters.Add(rel);
                WriteFatEntry(card, previousRel, (uint)rel);
                previousRel = rel;
            }

            WriteFatEntry(card, previousRel, 0xFFFFFFFF);

            int entryIndex = 0;
            foreach (FileSystemInfo info in importEntries[directoryPath])
                WriteImportedEntry(info.FullName, childEntryClusters, ref entryIndex, directoryRelativeCluster, ref nextRelativeCluster);
        }

        private int AllocateImportedFileBacking(string hostPath, long length, ref int nextRelativeCluster)
        {
            int clustersNeeded = Math.Max(1, (int)Math.Min(8135, (Math.Max(0L, length) + 1023L) / 1024L));
            int firstRel = nextRelativeCluster;
            int previousRel = -1;
            DirectoryFileBacking file = new DirectoryFileBacking();
            file.HostPath = hostPath;
            FileInfo info = new FileInfo(hostPath);
            file.HostLength = info.Exists ? info.Length : 0;
            file.HostWriteTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;

            for (int i = 0; i < clustersNeeded; i++)
            {
                int rel = nextRelativeCluster++;
                if (previousRel >= 0) WriteFatEntry(card, previousRel, (uint)rel);
                previousRel = rel;
                DirectoryClusterBacking cluster = new DirectoryClusterBacking();
                cluster.File = file;
                cluster.FileOffset = i * 1024;
                directoryClusters[rel] = cluster;
            }

            WriteFatEntry(card, previousRel, 0xFFFFFFFF);
            return firstRel;
        }

        private int CountImportedEntries(string rootPath) => importEntries.TryGetValue(rootPath, out var entries) ? entries.Count : 0;

        private static void WriteFatEntry(byte[] img, int relativeCluster, uint value)
        {
            const int firstFatCluster = 9;
            int fatCluster = firstFatCluster + (relativeCluster / 256);
            int logicalOffset = (relativeCluster % 256) * 4;

            uint stored = value;
            if (value != 0x00000000u && value != 0xFFFFFFFFu)
                stored = 0x80000000u | (value & 0x7FFFFFFFu);

            WriteU32(img, ClusterLogicalDataOffset(fatCluster, logicalOffset), stored);
        }

        private static void ClearClusterData(byte[] img, int cluster)
        {
            for (int page = 0; page < 2; page++)
                Array.Clear(img, ((cluster * 2) + page) * PageSizeWithEcc, PageDataSize);
        }

        private static int ClusterLogicalDataOffset(int cluster, int logicalOffset)
        {
            int page = logicalOffset / PageDataSize;
            int inPage = logicalOffset % PageDataSize;
            return ((cluster * 2) + page) * PageSizeWithEcc + inPage;
        }

        private static void WriteDirectoryEntry(byte[] img, int off, string name, uint length, uint cluster, bool isDirectory = true, uint dirEntry = 0)
        {
            ushort mode = isDirectory
                ? (ushort)0x8427 // exists | directory | rwx | created
                : (ushort)0x8417; // exists | file | rwx | created

            WriteU16(img, off + 0x00, mode);
            WriteU32(img, off + 0x04, length);
            WriteU32(img, off + 0x10, cluster);
            WriteU32(img, off + 0x14, dirEntry); // only meaningful in "." entries
            Array.Clear(img, off + 0x40, 32);
            Encoding.Latin1.GetBytes(name.AsSpan(0, Math.Min(32, name.Length)), img.AsSpan(off + 0x40, 32));
        }

        private static void WriteAscii(byte[] img, int off, string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            NativeHelpers.CopyUnmanaged(b, 0u, img, (uint)off, (uint)Math.Min(b.Length, img.Length - off));
        }

        private static void WriteU16(byte[] img, int off, int v)
        {
            img[off + 0] = (byte)(v & 0xFF);
            img[off + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static void WriteU32(byte[] img, int off, uint v)
        {
            img[off + 0] = (byte)(v & 0xFF);
            img[off + 1] = (byte)((v >> 8) & 0xFF);
            img[off + 2] = (byte)((v >> 16) & 0xFF);
            img[off + 3] = (byte)((v >> 24) & 0xFF);
        }

    }
}
