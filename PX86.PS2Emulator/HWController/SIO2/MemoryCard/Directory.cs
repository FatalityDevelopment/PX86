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
        private void SaveDirectoryBackedCard()
        {
            if (string.IsNullOrWhiteSpace(backingDirectoryPath))
                return;

            try
            {
                if (!ValidGeometry()) return;
                uint backup = FsRead32(0x44);
                if (backup >= RawCardSize / BlockSize || FsRead32((int)backup * BlockSize) != uint.MaxValue) return;

                var currentSnapshot = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                var writes = new List<(string Path, byte[] Data)>();
                var directories = new List<string>();
                var visited = new HashSet<int>();
                directoryTraversalValid = true;
                if (!directoryUsesFullImage)
                {
                    collectingFilesystemPages = CollectSystemPages();
                    if (collectingFilesystemPages == null) return;
                }
                if (!PlanExport(RootCluster, backingDirectoryPath, 0) || !directoryTraversalValid)
                    return;

                // Validate and stage changed files from the resident image before export.
                foreach (string path in directories) Directory.CreateDirectory(path);
                foreach (var write in writes) if (!WriteFileIfChanged(write.Path, write.Data)) return;
                if (!ApplyVirtualDirectoryDeletes(directorySnapshot, currentSnapshot)) return;

                directorySnapshot = currentSnapshot;
                if (!directoryUsesFullImage)
                {
                    foreach (int page in collectingFilesystemPages!)
                        GetDirectoryPage(page).AsSpan().CopyTo(card.AsSpan(page * PageSizeWithEcc));
                    filesystemPages.Clear();
                    filesystemPages.UnionWith(collectingFilesystemPages!);
                    collectingFilesystemPages = null;
                    directoryWrites.Clear();
                    directoryReadPageNumber = -1;
                    mountedAllocOffset = AllocationOffset;
                }
                RebuildDirectoryBackingMapFromVirtualFs();
                Array.Clear(directoryDirtyPages);
                dirty = false;
                if (Diagnostics.MemoryCardDebugMode) Diagnostics.MemoryCardFsSnapshot(backingDirectoryPath, card, cardIndex); // DIAG

                bool PlanExport(int cluster, string folder, int depth, uint? entryCount = null)
                {
                    if (depth > 64 || !visited.Add(cluster)) return false;
                    foreach (var entry in EnumerateDirectoryEntries(cluster, entryCount))
                    {
                        if (entry.Name == "." || entry.Name == "..") continue;
                        if (!IsSafeHostEntryName(entry.Name) || IsCardInternalPath(entry.Name)) return false;
                        string path = Path.Combine(folder, entry.Name);
                        string relative = Path.GetRelativePath(backingDirectoryPath, path);
                        if (!currentSnapshot.TryAdd(relative, entry.IsDirectory)) return false;
                        if (entry.IsDirectory)
                        {
                            if (File.Exists(path)) return false;
                            directories.Add(path);
                            if (!PlanExport(entry.Cluster, path, depth + 1, entry.Length)) return false;
                        }
                        else
                        {
                            if (Directory.Exists(path) || entry.Length > (uint)AllocationCount * 1024) return false;
                            if (!FileNeedsExport(entry, path)) continue;
                            byte[] data = ReadClusterChain(entry.Cluster, (int)entry.Length);
                            if (!directoryTraversalValid) return false;
                            writes.Add((path, data));
                        }
                    }
                    return directoryTraversalValid;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] directory export failed for \"{backingDirectoryPath}\": {ex.Message}");
            }
            finally { collectingFilesystemPages = null; }
        }

        private bool directoryTraversalValid = true;

        private bool FileNeedsExport(DirectoryEntryInfo entry, string path)
        {
            int rel = entry.Cluster, offset = 0;
            var seen = new HashSet<int>();
            bool changed = false;
            if (entry.Length == 0) return !File.Exists(path) || new FileInfo(path).Length != 0;
            while (offset < entry.Length)
            {
                if (rel < 0 || rel >= AllocationCount || !seen.Add(rel)) { directoryTraversalValid = false; return true; }
                int count = Math.Min(1024, (int)entry.Length - offset);
                if (!directoryClusters.TryGetValue(rel, out var old) || old.FileOffset != offset ||
                    !string.Equals(old.File.HostPath, path, StringComparison.OrdinalIgnoreCase) || old.File.HostLength != entry.Length)
                    changed = true;
                else
                {
                    for (int half = 0; half < 2 && half * 512 < count; half++)
                    {
                        int page = (AllocationOffset + rel) * 2 + half;
                        if (directoryDirtyPages[page]) changed = true;
                    }
                }
                offset += count;
                if (offset < entry.Length) rel = (int)(ReadFatEntry(card, rel) & 0x7FFFFFFF);
            }
            return changed;
        }


        private bool ExportDirectoryCluster(string hostPath, int directoryRelativeCluster, uint? entryCount = null)
        {
            Directory.CreateDirectory(hostPath);
            bool ok = true;

            foreach (DirectoryEntryInfo entry in EnumerateDirectoryEntries(directoryRelativeCluster, entryCount))
            {
                if (entry.Name == "." || entry.Name == ".." || !IsSafeHostEntryName(entry.Name))
                    continue;

                string outPath = Path.Combine(hostPath, entry.Name);

                if (entry.IsDirectory)
                {
                    if (File.Exists(outPath))
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] refusing to replace host file with directory card={cardIndex} path=\"{outPath}\"");
                        ok = false;
                        continue;
                    }

                    Directory.CreateDirectory(outPath);
                    ok &= ExportDirectoryCluster(outPath, entry.Cluster, entry.Length);
                    continue;
                }

                if (Directory.Exists(outPath))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] refusing to replace host directory with file card={cardIndex} path=\"{outPath}\"");
                    ok = false;
                    continue;
                }

                int fileLength = (int)Math.Min(entry.Length, (uint)RawCardSize);
                byte[] data = ReadClusterChain(entry.Cluster, fileLength);
                if (!WriteFileIfChanged(outPath, data))
                    ok = false;
            }

            return ok;
        }

        private static bool FileContentEquals(string path, byte[] data)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                if (!info.Exists || info.Length != data.Length)
                    return false;

                using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

                byte[] buffer = new byte[Math.Min(8192, Math.Max(1, data.Length))];
                int offset = 0;
                while (offset < data.Length)
                {
                    int want = Math.Min(buffer.Length, data.Length - offset);
                    int got = stream.Read(buffer, 0, want);
                    if (got != want)
                        return false;

                    for (int i = 0; i < got; i++)
                    {
                        if (buffer[i] != data[offset + i])
                            return false;
                    }

                    offset += got;
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                return false;
            }
        }

        private bool WriteFileIfChanged(string path, byte[] data)
        {
            if (FileContentEquals(path, data))
                return true;

            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            string tempPath = Path.Combine(directory ?? ".", $".px86-mc-write-{Guid.NewGuid():N}.tmp");

            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { stream.Write(data, 0, data.Length); stream.Flush(); }
                File.Move(tempPath, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] file export failed card={cardIndex} path=\"{path}\": {ex.Message}");
                return false;
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static bool HasPs2MemoryCardSignature(byte[] image)
        {
            const string signature = "Sony PS2 Memory Card Format ";
            if (image.Length < signature.Length)
                return false;

            for (int i = 0; i < signature.Length; i++)
            {
                if (image[i] != (byte)signature[i])
                    return false;
            }

            return true;
        }

        private static bool IsSafeHostEntryName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." || Path.GetFileName(name) != name)
            {
                return false;
            }

            return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        private List<DirectoryEntryInfo> EnumerateDirectoryEntries(int directoryRelativeCluster, uint? entryCount = null)
        {
            List<DirectoryEntryInfo> entries = new List<DirectoryEntryInfo>();
            int rel = directoryRelativeCluster;
            var seen = new HashSet<int>();
            if (!ValidGeometry() || rel < 0 || rel >= AllocationCount) { directoryTraversalValid = false; return entries; }
            // Only root owns its count in ".". A subdirectory's live count is
            // stored in its parent's entry; its own "." length may be zero.
            if (!entryCount.HasValue && rel != RootCluster) { directoryTraversalValid = false; return entries; }
            uint remaining = entryCount ?? FsRead32(ClusterLogicalDataOffset(AllocationOffset + rel, 4));
            if (remaining < 2 || remaining > (uint)AllocationCount * 2) { directoryTraversalValid = false; return entries; }
            int order = 0;
            while (remaining != 0)
            {
                if (rel < 0 || rel >= AllocationCount || !seen.Add(rel)) { directoryTraversalValid = false; break; }
                int actualCluster = AllocationOffset + rel;
                collectingFilesystemPages?.Add(actualCluster * 2);
                collectingFilesystemPages?.Add(actualCluster * 2 + 1);

                for (int slot = 0; slot < 2 && remaining != 0; slot++, remaining--, order++)
                {
                    int off = ClusterLogicalDataOffset(actualCluster, slot * 512);
                    byte[] raw = new byte[512];
                    if (!ReadCardBytes(off, raw)) { directoryTraversalValid = false; return entries; }
                    ushort mode = ReadU16(raw, 0);

                    if (mode == 0x0000 || mode == 0xFFFF || (mode & 0x8000) == 0)
                        continue;

                    string name = ReadAscii(raw, 0x40, 32);
                    if (string.IsNullOrEmpty(name))
                        continue;

                    DirectoryEntryInfo entry = new DirectoryEntryInfo();
                    entry.Mode = mode;
                    entry.Length = ReadU32(raw, 0x04);
                    entry.Cluster = (int)ReadU32(raw, 0x10);
                    entry.Raw = raw;
                    entry.Order = order;
                    entry.Name = name;
                    entry.IsDirectory = (mode & 0x0020) != 0;
                    entries.Add(entry);
                }

                uint next = ReadFatEntry(card, rel);
                if (remaining != 0 && (next == 0xFFFFFFFF || (next & 0x80000000u) == 0))
                { directoryTraversalValid = false; break; }

                rel = (int)(next & 0x7FFFFFFFu);
            }

            return entries;
        }

        private Dictionary<string, bool> BuildVirtualDirectorySnapshot()
        {
            Dictionary<string, bool> snapshot = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            BuildVirtualDirectorySnapshotRecursive(RootCluster, string.Empty, snapshot, 0);
            return snapshot;
        }

        private void BuildVirtualDirectorySnapshotRecursive(int directoryRelativeCluster, string parentRelativePath, Dictionary<string, bool> snapshot, int depth, uint? entryCount = null)
        {
            if (depth > 64) return;
            foreach (DirectoryEntryInfo entry in EnumerateDirectoryEntries(directoryRelativeCluster, entryCount))
            {
                if (entry.Name == "." || entry.Name == ".." || !IsSafeHostEntryName(entry.Name)) continue;
                string relativePath = string.IsNullOrEmpty(parentRelativePath) ? entry.Name : Path.Combine(parentRelativePath, entry.Name);
                snapshot[relativePath] = entry.IsDirectory;
                if (entry.IsDirectory) BuildVirtualDirectorySnapshotRecursive(entry.Cluster, relativePath, snapshot, depth + 1, entry.Length);
            }
        }

        private bool ApplyVirtualDirectoryDeletes(Dictionary<string, bool> previousSnapshot, Dictionary<string, bool> currentSnapshot)
        {
            if (previousSnapshot.Count == 0 || string.IsNullOrWhiteSpace(backingDirectoryPath)) return true;
            string root = Path.GetFullPath(backingDirectoryPath);
            string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            List<string> deletedFiles = new List<string>();
            List<string> deletedDirectories = new List<string>();

            foreach (KeyValuePair<string, bool> previous in previousSnapshot)
            {
                if (currentSnapshot.ContainsKey(previous.Key)) continue;
                if (previous.Value) deletedDirectories.Add(previous.Key); else deletedFiles.Add(previous.Key);
            }

            bool ok = true;
            foreach (string relativePath in deletedFiles)
            {
                string hostPath = Path.GetFullPath(Path.Combine(root, relativePath));
                if (!hostPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) { ok = false; continue; }
                try { if (File.Exists(hostPath)) File.Delete(hostPath); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] delete failed card={cardIndex} path=\"{hostPath}\": {ex.Message}"); ok = false; }
            }

            deletedDirectories.Sort((a, b) => b.Length.CompareTo(a.Length));
            foreach (string relativePath in deletedDirectories)
            {
                string hostPath = Path.GetFullPath(Path.Combine(root, relativePath));
                if (!hostPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) { ok = false; continue; }
                try { if (Directory.Exists(hostPath)) Directory.Delete(hostPath, false); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] rmdir failed card={cardIndex} path=\"{hostPath}\": {ex.Message}"); ok = false; }
            }

            return ok;
        }

        private byte[] ReadClusterChain(int firstRelativeCluster, int length)
        {
            byte[] data = new byte[Math.Max(0, length)];
            int written = 0;
            int rel = firstRelativeCluster;
            var seen = new HashSet<int>();

            while (written < data.Length)
            {
                if (rel < 0 || rel >= AllocationCount || !seen.Add(rel)) { directoryTraversalValid = false; break; }
                int bytes = Math.Min(1024, data.Length - written);
                int actualCluster = AllocationOffset + rel;
                for (int part = 0; part < bytes; part += 512)
                {
                    int count = Math.Min(512, bytes - part);
                    int address = ClusterLogicalDataOffset(actualCluster, part);
                    if (!ReadCardBytes(address, data.AsSpan(written + part, count))) { directoryTraversalValid = false; return data; }
                }

                written += bytes;
                uint next = ReadFatEntry(card, rel);
                if (written < data.Length && (next == 0xFFFFFFFF || (next & 0x80000000u) == 0)) { directoryTraversalValid = false; break; }
                rel = (int)(next & 0x7FFFFFFFu);
            }

            return data;
        }

        private void RebuildDirectoryBackingMapFromVirtualFs()
        {
            directoryClusters.Clear();
            if (!backingIsDirectory || string.IsNullOrWhiteSpace(backingDirectoryPath)) return;
            RebuildDirectoryBackingMapRecursive(RootCluster, backingDirectoryPath, 0);
        }

        private void RebuildDirectoryBackingMapRecursive(int directoryRelativeCluster, string hostDirectory, int depth, uint? entryCount = null)
        {
            if (depth > 64) return;
            foreach (DirectoryEntryInfo entry in EnumerateDirectoryEntries(directoryRelativeCluster, entryCount))
            {
                if (entry.Name == "." || entry.Name == ".." || !IsSafeHostEntryName(entry.Name)) continue;
                string hostPath = Path.Combine(hostDirectory, entry.Name);
                if (entry.IsDirectory) { RebuildDirectoryBackingMapRecursive(entry.Cluster, hostPath, depth + 1, entry.Length); continue; }
                DirectoryFileBacking file = new DirectoryFileBacking();
                file.HostPath = hostPath;
                FileInfo info = new FileInfo(hostPath);
                file.HostLength = info.Exists ? info.Length : 0;
                file.HostWriteTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
                int rel = entry.Cluster;
                int fileOffset = 0;
                int guard = 0;
                while (fileOffset < entry.Length && rel >= 0 && rel < AllocationCount && guard++ < AllocationCount)
                {
                    DirectoryClusterBacking cluster = new DirectoryClusterBacking();
                    cluster.File = file;
                    cluster.FileOffset = fileOffset;
                    directoryClusters[rel] = cluster;
                    fileOffset += 1024;
                    uint next = ReadFatEntry(card, rel);
                    if (next == 0xFFFFFFFF || next == 0x00000000 || (next & 0x80000000u) == 0) break;
                    rel = (int)(next & 0x7FFFFFFFu);
                }
            }
        }

        private uint ReadFatEntry(byte[] img, int relativeCluster)
        {
            int fatIndex = relativeCluster / 256;
            uint indirect = FsRead32(0x50 + (fatIndex / 256) * 4);
            if (indirect >= 8192) { directoryTraversalValid = false; return uint.MaxValue; }
            uint fatCluster = FsRead32(ClusterLogicalDataOffset((int)indirect, (fatIndex % 256) * 4));
            if (fatCluster >= 8192) { directoryTraversalValid = false; return uint.MaxValue; }
            int logicalOffset = (relativeCluster % 256) * 4;
            return FsRead32(ClusterLogicalDataOffset((int)fatCluster, logicalOffset));
        }

        private static ushort ReadU16(byte[] img, int off)
        {
            return (ushort)(img[off] | (img[off + 1] << 8));
        }

        private static uint ReadU32(byte[] img, int off)
        {
            return (uint)(img[off] |
                         (img[off + 1] << 8) |
                         (img[off + 2] << 16) |
                         (img[off + 3] << 24));
        }

        private static string ReadAscii(byte[] img, int off, int max)
        {
            int len = 0;
            while (len < max && off + len < img.Length && img[off + len] != 0)
                len++;

            return Encoding.Latin1.GetString(img, off, len);
        }

        private class DirectoryEntryInfo
        {
            public ushort Mode;
            public uint Length;
            public int Cluster;
            public bool IsDirectory;
            public string Name = string.Empty;
            public byte[] Raw = Array.Empty<byte>();
            public int Order;
        }

        private void AdvanceBy(int bytes)
        {
            sectorOffset += bytes;

            while (sectorOffset >= PageSizeWithEcc)
            {
                sectorOffset -= PageSizeWithEcc;
                currentSector++;
            }
        }

        private static void AppendZeros(Sio2ByteFifo output, int count)
        {
            for (int i = 0; i < count; i++)
                output.Enqueue(0x00);
        }

        private static void DrainInput(Queue<byte> input)
        {
            while (input.Count > 0)
                input.Dequeue();
        }

    }
}
