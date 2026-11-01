using PX86;
using System;
using System.Collections.Generic;
using System.IO;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        // Transactions use card[] directly; this tracks export candidates only.
        private readonly bool[] directoryDirtyPages = new bool[SectorCount];
        private readonly Dictionary<int, byte[]> directoryWrites = new();
        private readonly HashSet<int> filesystemPages = new();
        private readonly byte[] directoryReadPage = new byte[PageSizeWithEcc];
        private int directoryReadPageNumber = -1;
        private int mountedAllocOffset = 41;
        private HashSet<int>? collectingFilesystemPages;
        // Ignore legacy sidecars; the filesystem is rebuilt from host entries.
        private static bool IsCardInternalPath(string path) =>
            Path.GetFileName(path).Equals(".px86-mc-metadata.json", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).StartsWith(".px86-mc-write-", StringComparison.OrdinalIgnoreCase);

        private void MarkDirectoryPagesDirty(int offset, int length)
        {
            if (length == 0) return;
            int last = (offset + length - 1) / PageSizeWithEcc;
            for (int page = offset / PageSizeWithEcc; page <= last; page++)
                directoryDirtyPages[page] = true;
        }

        private byte[] GetDirectoryPage(int page)
        {
            if (directoryWrites.TryGetValue(page, out var pending)) return pending;
            if (directoryReadPageNumber == page) return directoryReadPage;
            if (filesystemPages.Contains(page))
                card.AsSpan(page * PageSizeWithEcc, PageSizeWithEcc).CopyTo(directoryReadPage);
            else if (directoryClusters.TryGetValue(page / 2 - mountedAllocOffset, out var cluster))
            {
                byte[] source = EnsureDirectoryFileLoaded(cluster.File);
                int offset = cluster.FileOffset + (page & 1) * PageDataSize;
                Array.Clear(directoryReadPage);
                int bytes = Math.Min(PageDataSize, Math.Max(0, source.Length - offset));
                if (bytes != 0) source.AsSpan(offset, bytes).CopyTo(directoryReadPage);
                RecomputePageEcc(directoryReadPage, 0);
            }
            else Array.Fill(directoryReadPage, (byte)0xFF);
            directoryReadPageNumber = page;
            return directoryReadPage;
        }

        private bool ReadCardBytes(int offset, Span<byte> destination)
        {
            if (!backingIsDirectory || directoryUsesFullImage)
            {
                card.AsSpan(offset, destination.Length).CopyTo(destination);
                return true;
            }
            try
            {
                while (!destination.IsEmpty)
                {
                    int inPage = offset % PageSizeWithEcc;
                    int bytes = Math.Min(destination.Length, PageSizeWithEcc - inPage);
                    GetDirectoryPage(offset / PageSizeWithEcc).AsSpan(inPage, bytes).CopyTo(destination);
                    destination = destination.Slice(bytes);
                    offset += bytes;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { directoryTraversalValid = false; return false; }
        }

        private bool WriteCardBytes(int offset, ReadOnlySpan<byte> source)
        {
            if (!backingIsDirectory || directoryUsesFullImage)
            {
                source.CopyTo(card.AsSpan(offset));
                if (backingIsDirectory) MarkDirectoryPagesDirty(offset, source.Length);
                return true;
            }
            try
            {
                while (!source.IsEmpty)
                {
                    int page = offset / PageSizeWithEcc, inPage = offset % PageSizeWithEcc;
                    int bytes = Math.Min(source.Length, PageSizeWithEcc - inPage);
                    if (!directoryWrites.TryGetValue(page, out var target))
                        directoryWrites[page] = target = (byte[])GetDirectoryPage(page).Clone();
                    source.Slice(0, bytes).CopyTo(target.AsSpan(inPage));
                    directoryDirtyPages[page] = true;
                    source = source.Slice(bytes);
                    offset += bytes;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { return false; }
        }

        private uint FsRead32(int offset) => backingIsDirectory && !directoryUsesFullImage
            ? ReadU32(GetDirectoryPage(offset / PageSizeWithEcc), offset % PageSizeWithEcc)
            : ReadU32(card, offset);
        private int AllocationOffset => (int)FsRead32(0x34);
        private int AllocationCount => (int)FsRead32(0x38);
        private int RootCluster => (int)FsRead32(0x3C);

        private bool ValidGeometry() => FsRead32(0x28) == 0x00020200 && FsRead32(0x30) <= 8192 &&
            AllocationOffset > 0 && AllocationCount > 0 && AllocationOffset <= 8192 - AllocationCount &&
            RootCluster >= 0 && RootCluster < AllocationCount;

        private void ClearDirectoryCluster(int cluster)
        {
            ClearClusterData(card, cluster);
            filesystemPages.Add(cluster * 2);
            filesystemPages.Add(cluster * 2 + 1);
        }

        private HashSet<int>? CollectSystemPages()
        {
            var pages = new HashSet<int>();
            for (int page = 0; page < PagesPerBlock; page++) pages.Add(page);
            for (int i = 0; i < 2; i++)
            {
                uint block = FsRead32(0x40 + i * 4);
                if (block >= RawCardSize / BlockSize) return null;
                for (int page = (int)block * PagesPerBlock; page < ((int)block + 1) * PagesPerBlock; page++) pages.Add(page);
            }
            int count = ((int)FsRead32(0x30) + 255) / 256;
            for (int i = 0; i < count; i++)
            {
                uint indirect = FsRead32(0x50 + (i / 256) * 4);
                if (indirect >= 8192) return null;
                pages.Add((int)indirect * 2); pages.Add((int)indirect * 2 + 1);
                uint fat = FsRead32(ClusterLogicalDataOffset((int)indirect, (i % 256) * 4));
                if (fat >= 8192) return null;
                pages.Add((int)fat * 2); pages.Add((int)fat * 2 + 1);
            }
            return pages;
        }
    }
}
